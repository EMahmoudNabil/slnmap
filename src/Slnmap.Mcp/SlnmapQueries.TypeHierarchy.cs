using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int HierarchyNodeCap = 200;
    private static readonly RelationshipKind[] HierarchyKinds = [RelationshipKind.Inherits, RelationshipKind.Implements];

    /// <summary>
    /// Renders the base and/or derived type tree for a type as an indented text tree (no box chars),
    /// transitive over Inherits+Implements, depth-capped. direction: up = base types, down = derived
    /// types/implementers, both = both.
    /// </summary>
    public async Task<string> GetTypeHierarchyAsync(string fqn, string direction, int depth, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        string dir = (direction ?? "both").Trim().ToLowerInvariant();
        if (dir is not ("up" or "down" or "both"))
        {
            return ToolFailure.InvalidParameter(
                "direction",
                ToolParameters.Of(nameof(SlnmapTools.GetTypeHierarchy)),
                "direction must be 'up' (base types), 'down' (derived types), or 'both'.");
        }

        int maxDepth = Math.Clamp(depth, 1, 10);
        var matches = await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            return await NotFoundAsync(fqn, cancellationToken).ConfigureAwait(false);
        }

        var node = matches[0];
        var builder = new StringBuilder();
        builder.AppendLine($"Type hierarchy: {node.Kind} {node.Fqn} ({dir}, depth<={maxDepth})");

        int emitted = 0;
        var legend = new ExternalLegend();
        if (dir is "up" or "both")
        {
            if (dir == "both")
            {
                builder.AppendLine("Base types (up):");
            }

            builder.AppendLine(node.Name);
            emitted += await AppendSubtreeAsync(builder, node.Id, EdgeDirection.Outgoing, 1, maxDepth, new HashSet<string>(StringComparer.Ordinal) { node.Id }, emitted, legend, cancellationToken).ConfigureAwait(false);
            if (emitted == 0 && dir == "up")
            {
                // member_flags="external-base" (set at analysis time, see SymbolFacts.MemberFlagsOf)
                // means this type DOES derive from or implement something — just not a first-party
                // type the graph has a node for. Since schema v3 those are listed as [external]
                // lines; a graph built before v3 has the flag but not the list, and an empty
                // hierarchy must still not read as "no base type at all" there.
                builder.AppendLine(node.MemberFlags is "external-base"
                    ? "  (no first-party base types or interfaces — this type derives from or implements at least one external/framework type not modeled in the graph; check the source)"
                    : "  (no base types or interfaces)");
            }
        }

        if (dir is "down" or "both")
        {
            if (dir == "both")
            {
                builder.AppendLine("Derived types (down):");
            }

            int before = emitted;
            builder.AppendLine(node.Name);
            emitted += await AppendSubtreeAsync(builder, node.Id, EdgeDirection.Incoming, 1, maxDepth, new HashSet<string>(StringComparer.Ordinal) { node.Id }, emitted, legend, cancellationToken).ConfigureAwait(false);
            if (emitted == before && dir == "down")
            {
                builder.AppendLine("  (no derived types or implementers)");
            }
        }

        if (emitted >= HierarchyNodeCap)
        {
            builder.AppendLine($"  ...capped at {HierarchyNodeCap} nodes — narrow the depth or direction.");
        }

        if (legend.External)
        {
            builder.AppendLine("[external] = declared outside the solution (a package or the framework); only that it is a direct base is known, not its own bases.");
        }

        if (legend.Unresolved)
        {
            builder.AppendLine("[unresolved] = a base-list entry that does not bind, so whether it is a class or an interface is unknown (is the project restored?).");
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>Which marker lines a hierarchy printed, so the legend explains only those.</summary>
    private sealed class ExternalLegend
    {
        public bool External { get; set; }

        public bool Unresolved { get; set; }
    }

    /// <summary>
    /// Appends the external base class and interfaces <paramref name="nodeId"/>'s base list names
    /// (schema v3) as leaf lines at <paramref name="indent"/>: base class first, then interfaces,
    /// each as the type uses it (<c>IComparable&lt;Order&gt;</c>, not the definition
    /// <c>IComparable&lt;T&gt;</c>). A partial type naming the same base in two parts shows it
    /// once; two constructions of one generic are two lines.
    /// </summary>
    private async Task<int> AppendExternalBasesAsync(
        StringBuilder builder,
        string nodeId,
        string indent,
        int emitted,
        ExternalLegend legend,
        CancellationToken cancellationToken)
    {
        var externals = (await _store.GetExternalBasesAsync(nodeId, cancellationToken).ConfigureAwait(false))
            .DistinctBy(static b => b.DisplayFqn, StringComparer.Ordinal)
            .OrderBy(static b => b.Kind == ExternalBaseKinds.BaseClass ? 0 : 1)
            .ThenBy(static b => b.DisplayFqn, StringComparer.Ordinal);
        foreach (var external in externals)
        {
            if (emitted >= HierarchyNodeCap)
            {
                break;
            }

            if (external.Kind == ExternalBaseKinds.Unresolved)
            {
                legend.Unresolved = true;
                builder.AppendLine($"{indent}[unresolved] {external.BaseFqn[ExternalBaseKinds.UnresolvedPrefix.Length..]}");
            }
            else
            {
                legend.External = true;
                string from = external.BaseAssembly is { } assembly ? $" — from {assembly}" : string.Empty;
                builder.AppendLine($"{indent}[external] {external.DisplayFqn}{from}");
            }

            emitted++;
        }

        return emitted;
    }

    private async Task<int> AppendSubtreeAsync(
        StringBuilder builder,
        string nodeId,
        EdgeDirection direction,
        int depth,
        int maxDepth,
        HashSet<string> visited,
        int emitted,
        ExternalLegend legend,
        CancellationToken cancellationToken)
    {
        if (depth > maxDepth || emitted >= HierarchyNodeCap)
        {
            return emitted;
        }

        var neighborIds = new List<string>();
        foreach (var kind in HierarchyKinds)
        {
            foreach (var edge in await _store.GetEdgesAsync(nodeId, direction, kind, cancellationToken).ConfigureAwait(false))
            {
                neighborIds.Add(direction == EdgeDirection.Outgoing ? edge.TargetId : edge.SourceId);
            }
        }

        var neighbors = (await _store.GetNodesByIdsAsync(neighborIds.Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false))
            .OrderBy(n => n.Fqn, StringComparer.Ordinal);

        string indent = new string(' ', depth * 2);
        foreach (var neighbor in neighbors)
        {
            if (emitted >= HierarchyNodeCap)
            {
                break;
            }

            bool alreadySeen = !visited.Add(neighbor.Id);
            string file = neighbor.FilePath is { } f ? $" — {f}" : string.Empty;
            builder.AppendLine($"{indent}{neighbor.Name}{(alreadySeen ? " (already shown)" : file)}");
            emitted++;

            if (!alreadySeen)
            {
                emitted = await AppendSubtreeAsync(builder, neighbor.Id, direction, depth + 1, maxDepth, visited, emitted, legend, cancellationToken).ConfigureAwait(false);
            }
        }

        // Up only: an external base is a leaf (nothing in the graph derives from it "down").
        if (direction == EdgeDirection.Outgoing)
        {
            emitted = await AppendExternalBasesAsync(builder, nodeId, indent, emitted, legend, cancellationToken).ConfigureAwait(false);
        }

        return emitted;
    }
}
