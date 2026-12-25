using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int ImplementationsCap = 100;

    public Task<string> FindImplementationsAsync(string fqn, CancellationToken cancellationToken = default) =>
        FindImplementationsAsync(fqn, offset: 0, cancellationToken);

    /// <summary>
    /// Lists the concrete types that implement an interface / derive from a base type, or the members
    /// that implement/override a given interface or virtual member. Transitive over Implements+Inherits.
    /// </summary>
    /// <param name="offset">
    /// Where in the full list this page starts — <see cref="ImplementationsCap"/> per call, ordered
    /// by project, then FQN, then id; the header carries the exact total and the output names the
    /// offset of the next page, so implementer 101 onwards is reachable instead of "100+ … refine".
    /// </param>
    public async Task<string> FindImplementationsAsync(string fqn, int offset, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        offset = Math.Max(offset, 0);

        var matches = await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            // Not a symbol of the solution: it may be a package or framework type that source
            // types name in their base list (schema v3).
            var externalUses = string.IsNullOrWhiteSpace(fqn)
                ? []
                : await _store.FindExternalBaseUsesAsync(fqn, cancellationToken).ConfigureAwait(false);
            if (externalUses.Count > 0)
            {
                return await ExternalImplementationsAsync(fqn, externalUses, offset, cancellationToken).ConfigureAwait(false);
            }

            (matches, string? notFound) = await ResolveNameAsync(fqn, cancellationToken).ConfigureAwait(false);
            if (notFound is not null)
            {
                return notFound;
            }
        }

        var results = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        bool targetIsType = false;
        foreach (var target in matches)
        {
            if (target.Kind is NodeKind.Interface or NodeKind.Class or NodeKind.Struct or NodeKind.Record)
            {
                targetIsType = true;
                foreach (var implementer in await ClosureAsync(
                    target.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
                {
                    results[implementer.Id] = implementer;
                }
            }
            else if (target.Kind is NodeKind.Method or NodeKind.Property or NodeKind.Event)
            {
                await CollectMemberImplementationsAsync(target, results, cancellationToken).ConfigureAwait(false);
            }
        }

        string label = matches.Count == 1 ? $"{matches[0].Kind} {matches[0].Fqn}" : $"symbols named {fqn}";
        if (results.Count == 0)
        {
            string reason = targetIsType
                ? "no types in the solution implement or derive from it"
                : "no implementing/overriding members found (is it declared on an interface, or virtual/abstract?)";
            return $"0 implementations of {label}: {reason}.";
        }

        var builder = new StringBuilder();
        builder.AppendLine($"{results.Count} implementation(s) of {label} (direct + derived){PageNote(offset, results.Count, ImplementationsCap)}:");
        await AppendProjectGroupedPageAsync(builder, results.Values, offset, ImplementationsCap, "implementation(s)", cancellationToken).ConfigureAwait(false);

        if (matches.Count > 1)
        {
            builder.AppendLine($"note: {matches.Count} symbols share this FQN ({string.Join(", ", matches.Select(m => m.Kind))}); results cover all.");
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// The types that name an external type in their base list (<paramref name="uses"/>), plus —
    /// transitively — the source types deriving from those, rendered like a first-party answer. The
    /// external type is never a node, so only its direct users are recorded: a type that reaches it
    /// through ANOTHER external type (a framework base class implementing it) is out of sight. The
    /// header names the definition (<c>IComparable&lt;T&gt;</c>), or the constructed form when that
    /// is what <paramref name="fqn"/> asked for (<c>IComparable&lt;Order&gt;</c>).
    /// </summary>
    private async Task<string> ExternalImplementationsAsync(string fqn, IReadOnlyList<ExternalBase> uses, int offset, CancellationToken cancellationToken)
    {
        string asked = fqn.Replace(" ", string.Empty, StringComparison.Ordinal);
        var results = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (var direct in await _store.GetNodesByIdsAsync(uses.Select(static u => u.TypeId), cancellationToken).ConfigureAwait(false))
        {
            results[direct.Id] = direct;
            foreach (var derived in await ClosureAsync(
                direct.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
            {
                results[derived.Id] = derived;
            }
        }

        var names = uses
            .Select(u => u.ConstructedFqn is { } constructed
                && string.Equals(constructed.Replace(" ", string.Empty, StringComparison.Ordinal), asked, StringComparison.Ordinal)
                    ? constructed
                    : u.BaseFqn)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToList();
        string label = names.Count == 1 ? names[0] : $"{names.Count} external types ({string.Join(", ", names)})";
        var builder = new StringBuilder();
        builder.AppendLine($"{results.Count} implementation(s) of [external] {label} (direct + derived){PageNote(offset, results.Count, ImplementationsCap)}:");
        builder.AppendLine("[external] = declared outside the solution; listed are the source types that name it in their base list, and the types deriving from those.");
        await AppendProjectGroupedPageAsync(builder, results.Values, offset, ImplementationsCap, "implementation(s)", cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// For a member declared on an interface or a virtual/abstract member on a base type, finds the
    /// matching member on every implementing/derived type by FQN suffix (the technique impact analysis
    /// uses). Explicit interface implementations collapse to the Type.Member form and are covered too.
    /// </summary>
    private async Task CollectMemberImplementationsAsync(
        SymbolNode member,
        Dictionary<string, SymbolNode> results,
        CancellationToken cancellationToken)
    {
        var containerEdges = await _store.GetEdgesAsync(member.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
        var containers = await _store.GetNodesByIdsAsync(containerEdges.Select(e => e.SourceId), cancellationToken).ConfigureAwait(false);
        var containerType = containers.FirstOrDefault(c => c.Kind is NodeKind.Interface or NodeKind.Class);
        if (containerType is null || !member.Fqn.StartsWith(containerType.Fqn, StringComparison.Ordinal))
        {
            return;
        }

        string memberSuffix = member.Fqn[containerType.Fqn.Length..]; // e.g. ".Area()"
        foreach (var implementerType in await ClosureAsync(
            containerType.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
        {
            var candidates = await _store.GetNodesByFqnAsync(implementerType.Fqn + memberSuffix, cancellationToken).ConfigureAwait(false);
            foreach (var candidate in candidates.Where(c => c.Kind == member.Kind))
            {
                results[candidate.Id] = candidate;
            }
        }
    }
}
