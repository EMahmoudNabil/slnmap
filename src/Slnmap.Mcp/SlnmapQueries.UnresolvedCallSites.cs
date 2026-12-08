using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    /// <summary>
    /// Unresolved call sites per page. Smaller than <see cref="CrossStackListCap"/> because each
    /// line carries the extractor's full reason text, so a page stays inside the output budget
    /// the other tools keep (McpToolBudgetTests).
    /// </summary>
    private const int UnresolvedPageSize = 50;

    /// <summary>
    /// The closed set of reasons slnmap-ts files an unresolved call site under (its
    /// <c>UnresolvedCategory</c>, src/slnmap-ts/src/types.ts). Used to validate the
    /// <c>reason</c> filter; a reason that is in the graph but not here (a newer extractor) is
    /// accepted too, so this list can never make real data unlistable.
    /// </summary>
    private static readonly string[] KnownUnresolvedReasons =
    [
        "dynamic-base-url",
        "runtime-computed-segment",
        "non-constant-identifier",
        "unrecognized-callee",
        "dynamic-import-or-indirection",
        "resolution-depth-exceeded",
        "string-concatenation",
    ];

    private static readonly string[] FrontendCallSiteParameters = ["verb", "prefix", "unresolved", "reason", "offset"];

    /// <summary>One UnresolvedCallSite node, read back from the identity TsArtifactFacts.BuildNodes
    /// gave it: fqn <c>"{VERB} {reason} {file}:{line}:{column}"</c>, name <c>"{reason}: {detail}"</c>.</summary>
    private readonly record struct UnresolvedSite(string Verb, string Reason, string Location, string File, int Line, int Column, string Detail);

    private static UnresolvedSite ParseUnresolvedSite(SymbolNode node)
    {
        string fqn = node.Fqn;
        int firstSpace = fqn.IndexOf(' ', StringComparison.Ordinal);
        int secondSpace = firstSpace < 0 ? -1 : fqn.IndexOf(' ', firstSpace + 1);
        if (secondSpace < 0)
        {
            // Not the shape BuildNodes writes; list it rather than drop it.
            return new UnresolvedSite("UNKNOWN", "unknown", fqn, fqn, 0, 0, node.Name);
        }

        string verb = fqn[..firstSpace];
        string reason = fqn[(firstSpace + 1)..secondSpace];
        string location = fqn[(secondSpace + 1)..];

        string file = location;
        int line = 0;
        int column = 0;
        int lastColon = location.LastIndexOf(':');
        int lineColon = lastColon > 0 ? location.LastIndexOf(':', lastColon - 1) : -1;
        if (lineColon > 0
            && int.TryParse(location[(lineColon + 1)..lastColon], NumberStyles.None, CultureInfo.InvariantCulture, out line)
            && int.TryParse(location[(lastColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out column))
        {
            file = location[..lineColon];
        }

        string prefix = reason + ": ";
        string detail = node.Name.StartsWith(prefix, StringComparison.Ordinal) ? node.Name[prefix.Length..] : node.Name;
        return new UnresolvedSite(verb, reason, location, file, line, column, detail);
    }

    /// <summary>
    /// The call sites `analyze-ts` found but could not resolve to a URL (S-014: every one is
    /// stored with its exact reason, but no tool listed them). The header always carries the
    /// count per reason across ALL of them, so a filtered page still shows the whole picture;
    /// the list is grouped by reason (largest first), ordered by file and position within a
    /// group, and paged.
    /// </summary>
    private async Task<string> ListUnresolvedCallSitesAsync(
        string? verb,
        string? prefix,
        string? reason,
        int offset,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            return ToolFailure.InvalidParameter(
                "prefix",
                FrontendCallSiteParameters,
                "prefix filters by a call site's resolved route, and an unresolved call site has none — drop prefix, or narrow with reason or verb.");
        }

        var sites = (await _store.GetNodesByKindAsync(NodeKind.UnresolvedCallSite, cancellationToken).ConfigureAwait(false))
            .Select(ParseUnresolvedSite)
            .ToList();

        string? reasonFilter = null;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            string wanted = reason.Trim();
            reasonFilter = KnownUnresolvedReasons.Concat(sites.Select(s => s.Reason))
                .FirstOrDefault(r => r.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (reasonFilter is null)
            {
                return ToolFailure.InvalidParameter(
                    "reason",
                    FrontendCallSiteParameters,
                    $"Unknown reason '{reason}'. Valid reasons: {string.Join(", ", KnownUnresolvedReasons)}.");
            }
        }

        if (sites.Count == 0)
        {
            var resolved = await _store.GetNodesByKindAsync(NodeKind.FrontendCallSite, cancellationToken).ConfigureAwait(false);
            if (resolved.Count == 0)
            {
                return "The graph contains no frontend call sites. Run 'slnmap analyze-ts <frontend-root>' first.";
            }

            var none = new StringBuilder();
            none.AppendLine($"0 unresolved call sites — all {resolved.Count} frontend call site(s) analyze-ts found resolved to a URL.");
            await AppendFrontendExclusionNoteAsync(none, cancellationToken).ConfigureAwait(false);
            return none.ToString().TrimEnd();
        }

        string? verbFilter = string.IsNullOrWhiteSpace(verb) ? null : verb.Trim().ToUpperInvariant();

        // Groups largest-first (the reason worth looking at first), then by name for a stable
        // order between equal counts; within a group by file and position. Pages are only
        // meaningful over a stable order.
        var countsByReason = sites
            .GroupBy(s => s.Reason, StringComparer.Ordinal)
            .Select(g => (Reason: g.Key, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Reason, StringComparer.Ordinal)
            .ToList();
        var groupOrder = countsByReason
            .Select((g, index) => (g.Reason, index))
            .ToDictionary(g => g.Reason, g => g.index, StringComparer.Ordinal);

        var filtered = sites
            .Where(s => reasonFilter is null || s.Reason.Equals(reasonFilter, StringComparison.Ordinal))
            .Where(s => verbFilter is null || s.Verb.Equals(verbFilter, StringComparison.Ordinal))
            .OrderBy(s => groupOrder[s.Reason])
            .ThenBy(s => s.File, StringComparer.Ordinal)
            .ThenBy(s => s.Line)
            .ThenBy(s => s.Column)
            .ToList();
        var groupSizes = filtered
            .GroupBy(s => s.Reason, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        string breakdown = string.Join(", ", countsByReason.Select(g => $"{g.Reason} {g.Count}"));
        string summary = $"{sites.Count} unresolved call site(s) — analyze-ts found the call but could not work out its URL statically. By reason: {breakdown}.";

        var filters = new List<string>();
        if (reasonFilter is not null)
        {
            filters.Add($"reason '{reasonFilter}'");
        }

        if (verbFilter is not null)
        {
            filters.Add($"verb {verbFilter}");
        }

        var builder = new StringBuilder();
        builder.AppendLine(summary);
        if (filtered.Count == 0)
        {
            builder.AppendLine($"0 with {string.Join(" and ", filters)}.");
            await AppendFrontendExclusionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
            return builder.ToString().TrimEnd();
        }

        var page = filtered.Skip(offset).Take(UnresolvedPageSize).ToList();
        if (page.Count == 0)
        {
            int lastPageStart = (filtered.Count - 1) / UnresolvedPageSize * UnresolvedPageSize;
            builder.AppendLine($"offset {offset} is past the end: {filtered.Count} call site(s) in total; the last page starts at offset {lastPageStart}.");
            return builder.ToString().TrimEnd();
        }

        string pageNote = offset > 0 || filtered.Count > UnresolvedPageSize
            ? $" (showing {offset + 1}-{offset + page.Count} of {filtered.Count})"
            : string.Empty;
        builder.AppendLine(filters.Count == 0
            ? $"All {filtered.Count}{pageNote}:"
            : $"{filtered.Count} with {string.Join(" and ", filters)}{pageNote}:");

        string? currentReason = null;
        foreach (var site in page)
        {
            if (!string.Equals(site.Reason, currentReason, StringComparison.Ordinal))
            {
                // A page that starts mid-group still names the group's full size.
                builder.AppendLine($"  {site.Reason} ({groupSizes[site.Reason]}):");
                currentReason = site.Reason;
            }

            builder.AppendLine($"    {site.Verb} {site.Location} — {site.Detail}");
        }

        int remaining = filtered.Count - offset - page.Count;
        if (remaining > 0)
        {
            string narrow = reasonFilter is null ? ", or narrow with reason" : string.Empty;
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page{narrow}.");
        }

        await AppendFrontendExclusionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// What the frontend tools say when the graph has no RESOLVED call site to list: the old
    /// "run analyze-ts first" is only true when there are no unresolved ones either.
    /// </summary>
    private async Task<string> NoResolvedCallSitesMessageAsync(CancellationToken cancellationToken)
    {
        int unresolvedCount = (await _store.GetNodesByKindAsync(NodeKind.UnresolvedCallSite, cancellationToken).ConfigureAwait(false)).Count;
        return unresolvedCount == 0
            ? "The graph contains no FrontendCallSite nodes. Run 'slnmap analyze-ts <frontend-root>' first."
            : $"The graph has no resolved frontend call sites: analyze-ts found {unresolvedCount}, but could not work out any of their URLs statically. " +
              "list_frontend_callsites {\"unresolved\": true} lists them by reason.";
    }

    /// <summary>
    /// Points from the resolved-call-site listings to the unresolved ones, which they never show:
    /// without it an agent reading "0 orphaned call sites" could not know that some calls were
    /// never checked at all.
    /// </summary>
    private async Task AppendUnresolvedPointerNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        int unresolvedCount = (await _store.GetNodesByKindAsync(NodeKind.UnresolvedCallSite, cancellationToken).ConfigureAwait(false)).Count;
        if (unresolvedCount > 0)
        {
            builder.AppendLine(
                $"note: {unresolvedCount} more frontend call site(s) could not be resolved statically and are not listed here — " +
                "list_frontend_callsites {\"unresolved\": true} lists them by reason.");
        }
    }

    /// <summary>
    /// Says when the last `analyze-ts` run left files out of the walk (<c>--exclude</c>,
    /// <c>--exclude-tests</c>), so a listing is never read as covering code it never saw.
    /// </summary>
    private async Task AppendFrontendExclusionNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (!meta.TryGetValue(MetaKeys.FrontendExcludePatterns, out var patternsRaw) || string.IsNullOrWhiteSpace(patternsRaw))
        {
            return;
        }

        string patterns = string.Join(", ", patternsRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        string files = meta.TryGetValue(MetaKeys.FrontendExcludedFiles, out var countRaw) ? $"{countRaw} file(s)" : "the files";
        builder.AppendLine($"note: the last analyze-ts run left {files} matching --exclude out of the walk ({patterns}) — call sites in them are not in the graph.");
    }
}
