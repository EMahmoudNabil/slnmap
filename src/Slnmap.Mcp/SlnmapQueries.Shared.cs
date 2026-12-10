using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// Shared rendering helpers for the relationship/impact tools added in v0.3.0. Grouping symbols by
/// their owning project (by file path) and emitting file:line is the house layout several tools reuse.
/// </summary>
public sealed partial class SlnmapQueries
{
    /// <summary>
    /// Appends symbols grouped by owning project, each as <c>[Kind] Fqn — file:line</c>, honestly
    /// capped: at most <paramref name="cap"/> lines, with a "N+ … refine" note when more exist. The
    /// caller writes the counts-first header; this renders the detail block beneath it.
    /// </summary>
    private async Task AppendProjectGroupedAsync(
        StringBuilder builder,
        IReadOnlyCollection<SymbolNode> nodes,
        int cap,
        CancellationToken cancellationToken)
    {
        var attributor = ProjectAttributor.From(
            await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        var resolver = new LineResolver();

        var ordered = nodes
            .OrderBy(n => attributor.ProjectOf(n.FilePath) ?? "~unknown", StringComparer.Ordinal)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .Take(cap)
            .ToList();

        foreach (var group in ordered.GroupBy(n => attributor.ProjectOf(n.FilePath) ?? "(unknown project)"))
        {
            builder.AppendLine($"{group.Key}:");
            foreach (var node in group)
            {
                builder.AppendLine($"  [{node.Kind}] {node.Fqn}{LocationSuffix(node, resolver)}");
            }
        }

        if (nodes.Count > cap)
        {
            builder.AppendLine($"  {cap}+ results, showing first {cap} — refine your query.");
        }
    }

    /// <summary>
    /// The paged form of <see cref="AppendProjectGroupedAsync"/>: the full list is ordered by
    /// project, then FQN, then id — a total order, so pages never overlap or skip — and the
    /// <paramref name="pageSize"/> lines from <paramref name="offset"/> are rendered grouped by
    /// project, followed by "...N more; pass offset=…" when more remain, or a past-the-end line
    /// naming the last page. The caller's header carries the exact total and <see cref="PageNote"/>.
    /// </summary>
    private async Task AppendProjectGroupedPageAsync(
        StringBuilder builder,
        IReadOnlyCollection<SymbolNode> nodes,
        int offset,
        int pageSize,
        string noun,
        CancellationToken cancellationToken)
    {
        var attributor = ProjectAttributor.From(
            await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        var resolver = new LineResolver();

        var page = nodes
            .OrderBy(n => attributor.ProjectOf(n.FilePath) ?? "~unknown", StringComparer.Ordinal)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .Skip(offset)
            .Take(pageSize)
            .ToList();

        if (page.Count == 0)
        {
            int lastPageStart = (nodes.Count - 1) / pageSize * pageSize;
            builder.AppendLine($"  offset {offset} is past the end: {nodes.Count} {noun} in total; the last page starts at offset {lastPageStart}.");
            return;
        }

        foreach (var group in page.GroupBy(n => attributor.ProjectOf(n.FilePath) ?? "(unknown project)"))
        {
            builder.AppendLine($"{group.Key}:");
            foreach (var node in group)
            {
                builder.AppendLine($"  [{node.Kind}] {node.Fqn}{LocationSuffix(node, resolver)}");
            }
        }

        int remaining = nodes.Count - offset - page.Count;
        if (remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page.");
        }
    }

    /// <summary>" (showing 101-200 of 727)" when the list spans more than one page; empty otherwise.</summary>
    private static string PageNote(int offset, int total, int pageSize)
    {
        if ((offset == 0 && total <= pageSize) || offset >= total)
        {
            return string.Empty;
        }

        return $" (showing {offset + 1}-{Math.Min(offset + pageSize, total)} of {total})";
    }

    private static string LocationSuffix(SymbolNode node, LineResolver resolver) =>
        node.FilePath is { } file
            ? $" — {file}:{resolver.LineOf(file, node.Span?.Start ?? 0)}"
            : " — (no source location)";
}
