using System.Text;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int AmbiguousListCap = 10;
    private const int OverloadAnswerCap = 4;

    /// <summary>What a name written by a caller stands for: its nodes, or the text to answer instead.</summary>
    private readonly record struct ResolvedName(IReadOnlyList<SymbolNode> Nodes, string? Failure)
    {
        /// <summary>The full names of the overloads when the name fits nothing but the overloads of one member.</summary>
        public IReadOnlyList<string> Overloads { get; init; } = [];
    }

    /// <summary>
    /// The answer for each overload under one another, when a name without parameters means the overloads
    /// of one member; null otherwise. Kept apart, because who calls which overload is what matters when one
    /// of them changes. Scripts still get the list of candidates.
    /// </summary>
    private async Task<string?> PerOverloadAsync(ResolvedName resolved, int offset, Func<string, Task<string>> answer)
    {
        if (!_style.ShowCode || offset > 0 || resolved.Overloads.Count is 0 or > OverloadAnswerCap)
        {
            return null;
        }

        var answers = new List<string>();
        foreach (string overload in resolved.Overloads)
        {
            answers.Add(await answer(overload).ConfigureAwait(false));
        }

        return $"{answers.Count} overloads, each on its own:\n" + string.Join("\n\n", answers);
    }

    /// <summary>
    /// Finds the symbol a caller means. The exact FQN comes first and is never second-guessed. A name
    /// that is not one is accepted when it can only mean one symbol: without its parameter list
    /// (<c>Ns.Repo.Get</c>), without its namespace (<c>Repo.Get</c>, <c>Repo</c>), or with short
    /// parameter types (<c>Repo.Get(CancellationToken)</c>, the form tool output uses). A type wins
    /// over members of the same name. When several symbols fit, they are listed and none is picked:
    /// an answer about the wrong overload reads exactly like a right one.
    /// A place in a file (<c>src/Repo.cs:42</c>) is the symbol there, and only when nothing has the name
    /// as it is written does the case of its letters stop to count.
    /// </summary>
    private async Task<ResolvedName> ResolveNameAsync(string fqn, CancellationToken cancellationToken)
    {
        var exact = await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (exact.Count > 0)
        {
            return new ResolvedName(exact, null);
        }

        var asked = WrittenName.Parse(fqn);
        var found = await NodesNamedAsync(asked, StringComparison.Ordinal, cancellationToken).ConfigureAwait(false);
        if (found.Count == 0 && await AtPlaceAsync(fqn, cancellationToken).ConfigureAwait(false) is { } place)
        {
            return place;
        }

        if (found.Count == 0)
        {
            found = await NodesNamedAsync(asked, StringComparison.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);
        }

        if (found.Count == 0)
        {
            return new ResolvedName([], await NotFoundAsync(fqn, cancellationToken).ConfigureAwait(false));
        }

        // The whole name, short only of parameters, is a better match than a name it merely ends with.
        var best = found.Where(n => asked.IsWholeName(n.Fqn)).ToList();
        if (best.Count == 0)
        {
            int rank = found.Min(static n => RankOf(n.Kind));
            best = [.. found.Where(n => RankOf(n.Kind) == rank)];
        }

        var names = best.Select(static n => n.Fqn).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (names.Count == 1)
        {
            return new ResolvedName(best, null);
        }

        string candidates = Candidates(
            $"'{fqn}' matches {names.Count} symbols - call again with one of these names:", best, "put the type or namespace in front of the name to narrow it");
        bool overloadsOnly = names.All(static n => n.Contains('(', StringComparison.Ordinal))
            && names.Select(static n => n[..n.IndexOf('(', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).Count() == 1;
        return new ResolvedName([], candidates) { Overloads = overloadsOnly ? names : [] };
    }

    private static string Candidates(string headline, IEnumerable<SymbolNode> nodes, string narrow)
    {
        var distinct = nodes.DistinctBy(static n => n.Fqn, StringComparer.Ordinal)
            .OrderBy(static n => n.Fqn.Length).ThenBy(static n => n.Fqn, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        builder.AppendLine(headline);
        foreach (var node in distinct.Take(AmbiguousListCap))
        {
            builder.AppendLine($"  [{node.Kind}] {node.Fqn}");
        }

        if (distinct.Count > AmbiguousListCap)
        {
            builder.AppendLine($"  ...and {distinct.Count - AmbiguousListCap} more - {narrow}.");
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// The symbols a name fits. Its parameters are compared as they are written first: what a signature in the
    /// code has besides the types (names, defaults, <c>?</c>) is only left out when no overload fits with it.
    /// </summary>
    private async Task<IReadOnlyList<SymbolNode>> NodesNamedAsync(WrittenName asked, StringComparison comparison, CancellationToken cancellationToken)
    {
        var named = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (string name in asked.LookupNames())
        {
            var nodes = comparison == StringComparison.Ordinal
                ? await _store.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false)
                : await _store.GetNodesByNameInAnyCaseAsync(name, cancellationToken).ConfigureAwait(false);
            foreach (var node in nodes)
            {
                if (RankOf(node.Kind) < int.MaxValue && asked.Matches(node.Fqn, comparison))
                {
                    named[node.Id] = node;
                }
            }
        }

        foreach (var leniency in Enum.GetValues<WrittenName.Leniency>())
        {
            var fitting = named.Values.Where(n => asked.HasParametersOf(n.Fqn, comparison, leniency)).ToList();
            if (fitting.Count > 0)
            {
                return fitting;
            }
        }

        return [];
    }

    /// <summary>A type before a member before a namespace; kinds nobody asks for by a short name are left out.</summary>
    private static int RankOf(NodeKind kind) => kind switch
    {
        NodeKind.Class or NodeKind.Interface or NodeKind.Struct or NodeKind.Record or NodeKind.Enum or NodeKind.Delegate
            or NodeKind.FrontendComponent or NodeKind.FrontendHook => 0,
        NodeKind.Method or NodeKind.Property or NodeKind.Field or NodeKind.Event or NodeKind.EnumMember or NodeKind.Constructor => 1,
        NodeKind.Namespace or NodeKind.Project or NodeKind.FrontendModule => 2,

        // Last, so that a frontend type named like the C# entity it mirrors does not take its name.
        NodeKind.FrontendFunction or NodeKind.FrontendType or NodeKind.FrontendValue => 3,
        _ => int.MaxValue,
    };
}
