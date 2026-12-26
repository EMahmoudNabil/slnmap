using System.Text;
using System.Text.RegularExpressions;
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
    /// </summary>
    private async Task<ResolvedName> ResolveNameAsync(string fqn, CancellationToken cancellationToken)
    {
        var exact = await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (exact.Count > 0)
        {
            return new ResolvedName(exact, null);
        }

        var asked = WrittenName.Parse(fqn);
        var found = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (string name in asked.LookupNames())
        {
            foreach (var node in await _store.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false))
            {
                if (RankOf(node.Kind) < int.MaxValue && asked.Matches(node.Fqn))
                {
                    found[node.Id] = node;
                }
            }
        }

        if (found.Count == 0)
        {
            return new ResolvedName([], await NotFoundAsync(fqn, cancellationToken).ConfigureAwait(false));
        }

        // The whole name, short only of parameters, is a better match than a name it merely ends with.
        var best = found.Values.Where(n => asked.IsWholeName(n.Fqn)).ToList();
        if (best.Count == 0)
        {
            int rank = found.Values.Min(static n => RankOf(n.Kind));
            best = [.. found.Values.Where(n => RankOf(n.Kind) == rank)];
        }

        var names = best.Select(static n => n.Fqn).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (names.Count == 1)
        {
            return new ResolvedName(best, null);
        }

        var builder = new StringBuilder();
        builder.AppendLine($"'{fqn}' matches {names.Count} symbols - call again with one of these names:");
        foreach (var node in best.DistinctBy(static n => n.Fqn, StringComparer.Ordinal)
            .OrderBy(static n => n.Fqn.Length).ThenBy(static n => n.Fqn, StringComparer.Ordinal).Take(AmbiguousListCap))
        {
            builder.AppendLine($"  [{node.Kind}] {node.Fqn}");
        }

        if (names.Count > AmbiguousListCap)
        {
            builder.AppendLine($"  ...and {names.Count - AmbiguousListCap} more - put the type or namespace in front of the name to narrow it.");
        }

        bool overloadsOnly = names.All(static n => n.Contains('(', StringComparison.Ordinal))
            && names.Select(static n => n[..n.IndexOf('(', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).Count() == 1;
        return new ResolvedName([], builder.ToString().TrimEnd()) { Overloads = overloadsOnly ? names : [] };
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

    /// <summary>A name as someone types it, taken apart so it can be compared with an FQN.</summary>
    private sealed partial class WrittenName
    {
        private readonly string _text;
        private readonly string[] _segments;
        private readonly string? _parameters;

        private WrittenName(string text, string[] segments, string? parameters)
        {
            _text = text;
            _segments = segments;
            _parameters = parameters;
        }

        public static WrittenName Parse(string text)
        {
            string trimmed = text.Trim();
            var (segments, parameters) = Split(trimmed);
            return new WrittenName(trimmed, segments, parameters);
        }

        /// <summary>The simple names the wanted node can have in the graph.</summary>
        public IEnumerable<string> LookupNames()
        {
            var names = new List<string> { _text };
            int hash = _text.LastIndexOf('#');
            int slash = _text.LastIndexOf('/');
            if (hash >= 0 || slash >= 0)
            {
                string last = _text[(Math.Max(hash, slash) + 1)..];
                names.Add(last);
                if (hash > slash)
                {
                    names.Add(last[(last.LastIndexOf('.') + 1)..]); // "service.ts#orderService.save"
                }
            }
            else if (_segments.Length > 0)
            {
                string last = WithoutTypeArguments(_segments[^1]);
                names.Add(last);
                if (_segments.Length > 1 && string.Equals(WithoutTypeArguments(_segments[^2]), last, StringComparison.Ordinal))
                {
                    names.Add(".ctor");
                }
            }

            return names.Where(static n => n.Length > 0).Distinct(StringComparer.Ordinal);
        }

        public bool Matches(string fqn)
        {
            if (fqn.Contains('/', StringComparison.Ordinal) || fqn.Contains('#', StringComparison.Ordinal))
            {
                // A frontend symbol: "src/path/File.tsx#Name", or the path of a module.
                // A method of a class or an object also answers to its own name: "#orderService.save".
                return fqn.EndsWith("/" + _text, StringComparison.Ordinal) || fqn.EndsWith("#" + _text, StringComparison.Ordinal)
                    || (fqn.LastIndexOf('#') is > 0 and var hash && fqn.AsSpan(hash).EndsWith("." + _text, StringComparison.Ordinal));
            }

            var (segments, parameters) = Split(fqn);
            if (_segments.Length == 0 || _segments.Length > segments.Length
                || (_parameters is not null && !string.Equals(_parameters, parameters, StringComparison.Ordinal)))
            {
                return false;
            }

            for (int i = 1; i <= _segments.Length; i++)
            {
                string own = _segments[^i];
                string other = segments[^i];
                if (!string.Equals(own, other, StringComparison.Ordinal)
                    && !string.Equals(own, WithoutTypeArguments(other), StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Whether nothing is missing in front of the name (its parameter list may be).</summary>
        public bool IsWholeName(string fqn) => _segments.Length > 1 && Split(fqn).Segments.Length == _segments.Length;

        /// <summary>"Ns.Repo&lt;T&gt;.Get(Ns.Order, int)" → [Ns, Repo&lt;T&gt;, Get] and "Order,int".</summary>
        private static (string[] Segments, string? Parameters) Split(string text)
        {
            string head = text;
            string? parameters = null;
            int paren = text.IndexOf('(', StringComparison.Ordinal);
            if (paren > 0)
            {
                head = text[..paren];
                parameters = Simplify(text[paren..].Trim('(', ')', ' '));
            }

            var segments = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i < head.Length; i++)
            {
                if (head[i] == '<')
                {
                    depth++;
                }
                else if (head[i] == '>')
                {
                    depth--;
                }
                else if (head[i] == '.' && depth == 0)
                {
                    segments.Add(Simplify(head[start..i]));
                    start = i + 1;
                }
            }

            segments.Add(Simplify(head[start..]));
            return ([.. segments.Where(static s => s.Length > 0)], parameters);
        }

        private static string Simplify(string text) =>
            Qualifier().Replace(text, string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);

        private static string WithoutTypeArguments(string segment)
        {
            int open = segment.IndexOf('<', StringComparison.Ordinal);
            return open > 0 ? segment[..open] : segment;
        }

        /// <summary>The namespaces (and outer types) in front of a type name.</summary>
        [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])")]
        private static partial Regex Qualifier();
    }
}
