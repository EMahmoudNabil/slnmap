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
        CancellationToken cancellationToken,
        Func<SymbolNode, bool>? first = null)
    {
        var attributor = ProjectAttributor.From(
            await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        var resolver = new LineResolver();

        var page = nodes
            .OrderByDescending(n => first?.Invoke(n) ?? true)
            .ThenBy(n => attributor.ProjectOf(n.FilePath) ?? "~unknown", StringComparer.Ordinal)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .Skip(offset)
            .Take(pageSize)
            .ToList();

        if (page.Count == 0)
        {
            builder.AppendLine(PastTheEnd(offset, nodes.Count, pageSize, noun));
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

        AppendNextPage(builder, offset, page.Count, nodes.Count);
    }

    private static string PastTheEnd(int offset, int total, int pageSize, string noun) =>
        $"  offset {offset} is past the end: {total} {noun} in total; the last page starts at offset {(total - 1) / pageSize * pageSize}.";

    private static void AppendNextPage(StringBuilder builder, int offset, int shown, int total)
    {
        if (total - offset - shown > 0)
        {
            builder.AppendLine($"  ...{total - offset - shown} more; pass offset={offset + shown} for the next page.");
        }
    }

    /// <summary>
    /// How many references run from project to project, endpoints attributed by file path. A symbol
    /// several projects each declare (generated code, see
    /// <see cref="DisclosureKinds.DeclaredInSeveralProjects"/>) is left out and counted in
    /// <c>LeftOut</c>: its one node carries one project's path, so every other project would seem to
    /// depend on that one - and cycles would be reported where there are none.
    /// </summary>
    private async Task<(IReadOnlyDictionary<(string From, string To), int> Counts, int LeftOut)> CountProjectDependenciesAsync(CancellationToken cancellationToken)
    {
        var attributor = ProjectAttributor.From(
            await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        var shared = (await _store.GetDisclosuresAsync(DisclosureKinds.DeclaredInSeveralProjects, cancellationToken).ConfigureAwait(false))
            .Select(static d => d.Detail)
            .ToHashSet(StringComparer.Ordinal);
        var projectOfFile = new Dictionary<string, string?>(StringComparer.Ordinal);
        var counts = await _store.CountEdgesBetweenAsync(
            node =>
            {
                if (node.FilePath is not { } file || shared.Contains(node.Id))
                {
                    return null;
                }

                if (!projectOfFile.TryGetValue(file, out string? project))
                {
                    project = attributor.ProjectOf(file);
                    projectOfFile.Add(file, project);
                }

                return project;
            },
            cancellationToken).ConfigureAwait(false);
        return (counts, shared.Count);
    }

    private static string LeftOutNote(int leftOut) =>
        $"note: {leftOut} symbol(s) that several projects each declare (source-generated code) are not counted.";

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
            ? node.Span == LiveGraphStore.Gone ? $" — no longer written in {file}" : $" — {file}:{resolver.LineOf(file, node.Span?.Start ?? 0)}"
            : " — (no source location)";
}
