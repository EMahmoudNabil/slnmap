using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int CrossStackListCap = 100;

    private static readonly (string Key, CallSiteLinkOutcome Outcome)[] OrphanCategories =
    [
        ("no-match", CallSiteLinkOutcome.NoSkeletonMatch),
        ("verb-mismatch", CallSiteLinkOutcome.VerbMismatch),
        ("verb-unknown", CallSiteLinkOutcome.UnknownVerb),
        ("ambiguous-host", CallSiteLinkOutcome.AmbiguousHost),
    ];

    /// <summary>
    /// Builds the minimal graph <see cref="CrossStackLinker"/> needs — just the Endpoint and
    /// FrontendCallSite nodes, no edges — without loading the full (potentially large) graph.
    /// Recomputed live on every call: deliberately NOT read from the stored CallsEndpoint edges
    /// `slnmap link` last wrote, so these two tools can never show a classification that has
    /// gone stale relative to the current node set (cross-stack-linker-implementation.md Part 3).
    /// Only `impact_analysis`/`find_usages` depend on the persisted edges, since those need a
    /// real row to walk via SQL; a flat classification listing has no such requirement.
    /// </summary>
    private async Task<IReadOnlyList<CallSiteLinkResult>> ComputeLiveLinkResultsAsync(
        CancellationToken cancellationToken,
        IEnumerable<SymbolNode>? onlyCallSites = null)
    {
        var graph = new CodeGraph();
        foreach (var node in await _store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false))
        {
            graph.AddNode(node);
        }

        // Each call site links independently of the others, so a caller that needs only a few
        // results (v0.14.2: the markers below) links only those.
        foreach (var node in onlyCallSites ?? await _store.GetNodesByKindAsync(NodeKind.FrontendCallSite, cancellationToken).ConfigureAwait(false))
        {
            graph.AddNode(node);
        }

        // Uses whatever base path the last `slnmap link --base-path` run was given, not always
        // the hardcoded default — otherwise this live recompute would silently disagree with the
        // persisted CallsEndpoint edges the moment someone configures a non-default prefix.
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        string basePathPrefix = meta.TryGetValue(MetaKeys.LinkerBasePathPrefix, out var stored)
            ? stored
            : CrossStackLinker.DefaultBasePathPrefix;

        var tokenTolerance = CrossStackLinker.BuildTokenTolerance(
            await _store.GetDisclosuresAsync(DisclosureKinds.RouteConvention, cancellationToken).ConfigureAwait(false),
            await _store.GetDisclosuresAsync(DisclosureKinds.TokenSegments, cancellationToken).ConfigureAwait(false));
        return CrossStackLinker.Link(graph, basePathPrefix, tokenTolerance, ProxyRoute.FromStored(meta.GetValueOrDefault(MetaKeys.LinkerProxyRoutes)));
    }

    /// <summary>
    /// For each frontend call site whose link is inferred rather than literal, the marker every
    /// listing of it must carry (v0.14.1, Gate 8 QA #9). Stored CallsEndpoint edges don't record
    /// how they were made, so this recomputes the links live (the same computation
    /// list_frontend_callsites shows) and keys the marker by call-site node id. Only
    /// <paramref name="callSites"/> are linked (v0.14.2: linking all of them on every
    /// impact_analysis/find_endpoint call was slow on large graphs).
    /// v0.20.0: also marks a call whose path has a runtime segment that several endpoints fit
    /// (`/export/{*}`): it reaches one of them, and each used to list it like a certain caller.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> InferredLinkMarkersAsync(
        IReadOnlyCollection<SymbolNode> callSites,
        CancellationToken cancellationToken)
    {
        var markers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (callSites.Count == 0)
        {
            return markers;
        }

        var links = await _store.GetEdgesAsync(
            callSites.Select(static c => c.Id).ToList(), EdgeDirection.Outgoing, RelationshipKind.CallsEndpoint, cancellationToken).ConfigureAwait(false);
        foreach (var site in links.GroupBy(static e => e.SourceId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            markers[site.Key] = $" (its path fits {site.Count()} endpoints)";
        }

        // Only an absolute-URL call site can link via a stripped prefix, only a dynamic-base one
        // via its remainder, only one that a proxy route serves through that route, and only a
        // registered token transformer enables the tolerant match: with none of these, every link
        // is literal and there is nothing to relink.
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        var proxies = ProxyRoute.FromStored(meta.GetValueOrDefault(MetaKeys.LinkerProxyRoutes));
        bool anyInferrable = callSites.Any(c =>
            RouteTemplate.TrySplitAbsoluteUrl(c.Name, out _, out _) == RouteTemplate.AbsoluteUrlSplitResult.Clean
            || CrossStackLinker.TrySplitDynamicBase(c.Name, out _)
            || proxies.Any(p => p.Apply(c.Name) is not null));
        if (!anyInferrable
            && CrossStackLinker.BuildTokenTolerance(
                await _store.GetDisclosuresAsync(DisclosureKinds.RouteConvention, cancellationToken).ConfigureAwait(false), []) is null)
        {
            return markers;
        }

        foreach (var result in await ComputeLiveLinkResultsAsync(cancellationToken, callSites).ConfigureAwait(false))
        {
            string marker = result.InferredMarker;
            if (marker.Length > 0)
            {
                markers[result.CallSite.Id] = marker + markers.GetValueOrDefault(result.CallSite.Id);
            }
        }

        return markers;
    }

    /// <summary>
    /// Appends the note when `slnmap link`'s last stored edges (the ones `impact_analysis`/
    /// `find_usages` actually walk) may be older than the current graph — the listing above this
    /// note is always fresh regardless (§ComputeLiveLinkResultsAsync), so this is about a
    /// DIFFERENT consumer's staleness, honestly scoped as such.
    /// </summary>
    /// <summary>
    /// The staleness note for tools that walk the STORED CallsEndpoint edges (impact_analysis,
    /// find_endpoint's frontend callers): when the graph changed after the last `slnmap link`,
    /// those edges — and the inferred-link markers recomputed live beside them — may disagree
    /// (QA review of v0.14.1).
    /// </summary>
    private async Task AppendStoredLinksStalenessNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (meta.TryGetValue(MetaKeys.LastAnalyzed, out var lastAnalyzedRaw)
            && DateTimeOffset.TryParse(lastAnalyzedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastAnalyzed)
            && meta.TryGetValue(MetaKeys.LinkerLastRun, out var linkerLastRunRaw)
            && DateTimeOffset.TryParse(linkerLastRunRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var linkerLastRun)
            && lastAnalyzed > linkerLastRun)
        {
            builder.AppendLine("note: the graph changed since the last 'slnmap link' run — the frontend links above may be out of date; re-run 'slnmap link'.");
        }
    }

    private async Task AppendLinkerStalenessNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (!meta.ContainsKey(MetaKeys.LinkerLastRun))
        {
            builder.AppendLine("note: 'slnmap link' has never run — impact_analysis/find_usages won't see CallsEndpoint edges yet (this listing is unaffected; it is computed live).");
        }
        else if (meta.TryGetValue(MetaKeys.LastAnalyzed, out var lastAnalyzedRaw)
            && DateTimeOffset.TryParse(lastAnalyzedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastAnalyzed)
            && meta.TryGetValue(MetaKeys.LinkerLastRun, out var linkerLastRunRaw)
            && DateTimeOffset.TryParse(linkerLastRunRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var linkerLastRun)
            && lastAnalyzed > linkerLastRun)
        {
            builder.AppendLine("note: the graph changed since the last 'slnmap link' run — impact_analysis/find_usages may be missing recent CallsEndpoint edges (this listing is unaffected; it is computed live).");
        }
    }

    /// <summary>
    /// Frontend call sites with no matching endpoint, grouped by the two-plus-one disclosed
    /// reasons (cross-stack-linker-investigation.md §Q1/§Q2.1): no skeleton match at any verb,
    /// a skeleton match under a different verb (named, with the conflicting endpoint), or an
    /// honestly-unknown verb. Never a guess.
    /// </summary>
    public async Task<string> FindOrphanCallsAsync(string? category, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        CallSiteLinkOutcome? outcomeFilter = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            var match = OrphanCategories.FirstOrDefault(c => c.Key.Equals(category, StringComparison.OrdinalIgnoreCase));
            if (match.Key is null)
            {
                return ToolFailure.InvalidParameter(
                    "category",
                    ToolParameters.Of(nameof(SlnmapTools.FindOrphanCalls)),
                    $"Unknown category '{category}'. Valid categories: {string.Join(", ", OrphanCategories.Select(c => c.Key))}.");
            }

            outcomeFilter = match.Outcome;
        }

        var results = await ComputeLiveLinkResultsAsync(cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return await NoResolvedCallSitesMessageAsync(cancellationToken).ConfigureAwait(false);
        }

        var disclosed = results
            .Where(r => r.Outcome is CallSiteLinkOutcome.NoSkeletonMatch or CallSiteLinkOutcome.VerbMismatch or CallSiteLinkOutcome.UnknownVerb or CallSiteLinkOutcome.AmbiguousHost)
            .Where(r => outcomeFilter is null || r.Outcome == outcomeFilter)
            .ToList();
        // A call that a factory makes is only there to be sent: without an endpoint it may be a member nobody uses.
        var unused = disclosed.Where(static r => CallSiteIdentity.IsFromFactory(r.CallSite)).ToList();
        disclosed = disclosed.Except(unused).ToList();

        var builder = new StringBuilder();
        if (disclosed.Count == 0)
        {
            builder.AppendLine(outcomeFilter is null
                ? $"0 orphaned call sites — all {results.Count - unused.Count} link to at least one endpoint."
                : $"0 call sites in category '{category}'.");
            AppendFactoryCallsWithoutEndpoint(builder, unused);
            await AppendLinkerStalenessNoteAsync(builder, cancellationToken).ConfigureAwait(false);
            await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
            await AppendUnresolvedPointerNoteAsync(builder, cancellationToken).ConfigureAwait(false);
            return builder.ToString().TrimEnd();
        }

        builder.AppendLine($"{disclosed.Count} orphaned call site(s){(outcomeFilter is null ? string.Empty : $" ({category})")}:");
        int hidden = 0;
        foreach (var group in disclosed.GroupBy(r => r.Outcome).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal))
        {
            string categoryKey = OrphanCategories.First(c => c.Outcome == group.Key).Key;
            builder.AppendLine($"  {categoryKey} ({group.Count()}):");
            hidden += Math.Max(0, group.Count() - CrossStackListCap);
            foreach (var result in group.OrderBy(r => r.CallSite.Fqn, StringComparer.Ordinal).Take(CrossStackListCap))
            {
                string conflict = result.ConflictingVerbEndpoints.Count > 0
                    ? $" — no {VerbOfCallSite(result.CallSite)} registered; " + string.Join(", ", result.ConflictingVerbEndpoints.Select(e => e.Fqn)) + " exists"
                    : result.AmbiguityReason is { } reason ? $" — {reason}" : string.Empty;
                builder.AppendLine($"    {CallSiteIdentity.PlaceOf(result.CallSite)} ({result.CallSite.Name}){conflict}");
                if (await ReachOfAsync(result.CallSite, cancellationToken).ConfigureAwait(false) is { } reach)
                {
                    builder.AppendLine($"      {reach}");
                }
            }
        }

        if (hidden > 0)
        {
            builder.AppendLine($"  ...and {hidden} more — at most {CrossStackListCap} are listed per category; list_frontend_callsites pages through every call site.");
        }

        AppendFactoryCallsWithoutEndpoint(builder, unused);
        await AppendUnresolvedRegistrationsAsync(builder, cancellationToken, "are not in the graph, so a call to one of them is in this list").ConfigureAwait(false);
        await AppendLinkerStalenessNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        await AppendUnresolvedPointerNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Lists frontend HTTP call sites (analyze-ts-verb-report.md §7's named UX gap), each with its
    /// live linking status, optionally filtered by verb and/or route prefix — the same filter
    /// shape as list_endpoints. With <paramref name="unresolved"/> (or a <paramref name="reason"/>)
    /// it lists the call sites the extractor could NOT resolve instead, grouped by reason
    /// (<see cref="ListUnresolvedCallSitesAsync"/>).
    /// </summary>
    /// <param name="offset">
    /// Where in the full, ordered list this page starts. A page is <see cref="CrossStackListCap"/>
    /// resolved call sites, or <see cref="UnresolvedPageSize"/> unresolved ones; the output names
    /// the next page's offset, as get_dependencies does.
    /// </param>
    public async Task<string> ListFrontendCallSitesAsync(
        string? verb,
        string? prefix,
        bool unresolved = false,
        string? reason = null,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        offset = Math.Max(offset, 0);
        if (unresolved || !string.IsNullOrWhiteSpace(reason))
        {
            return await ListUnresolvedCallSitesAsync(verb, prefix, reason, offset, cancellationToken).ConfigureAwait(false);
        }

        string? verbFilter = null;
        if (!string.IsNullOrWhiteSpace(verb))
        {
            verbFilter = verb.Trim().ToUpperInvariant();
        }

        var results = await ComputeLiveLinkResultsAsync(cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return await NoResolvedCallSitesMessageAsync(cancellationToken).ConfigureAwait(false);
        }

        var filtered = results
            .Where(r => verbFilter is null || VerbOfCallSite(r.CallSite).Equals(verbFilter, StringComparison.Ordinal))
            .Where(r => string.IsNullOrWhiteSpace(prefix)
                || RouteTemplate.Normalize(r.CallSite.Name).StartsWith(RouteTemplate.Normalize(prefix), StringComparison.Ordinal))
            .OrderBy(r => r.CallSite.Fqn, StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();
        if (filtered.Count == 0)
        {
            builder.AppendLine($"0 of {results.Count} call site(s) match. Call list_frontend_callsites without filters to see everything.");
            return builder.ToString().TrimEnd();
        }

        var page = filtered.Skip(offset).Take(CrossStackListCap).ToList();
        if (page.Count == 0)
        {
            int lastPageStart = (filtered.Count - 1) / CrossStackListCap * CrossStackListCap;
            builder.AppendLine($"offset {offset} is past the end: {filtered.Count} call site(s) in total; the last page starts at offset {lastPageStart}.");
            return builder.ToString().TrimEnd();
        }

        string pageNote = offset > 0 || filtered.Count > CrossStackListCap
            ? $" (showing {offset + 1}-{offset + page.Count} of {filtered.Count})"
            : string.Empty;
        builder.AppendLine($"{filtered.Count} call site(s){pageNote}:");
        foreach (var result in page)
        {
            string status = result.Outcome switch
            {
                CallSiteLinkOutcome.Unique or CallSiteLinkOutcome.PrecedenceResolved => $"-> {result.Endpoints[0].Fqn}",
                CallSiteLinkOutcome.SetEdge when result.AmbiguityReason is { } ambiguity =>
                    $"-> {result.Endpoints.Count} endpoints: " + string.Join(", ", result.Endpoints.Select(e => e.Fqn)) + $" ({ambiguity})",
                CallSiteLinkOutcome.SetEdge => $"-> {result.Endpoints.Count} endpoints: " + string.Join(", ", result.Endpoints.Select(e => e.Fqn)),
                CallSiteLinkOutcome.AmbiguousHost => $"[AmbiguousHost] {result.AmbiguityReason}",
                _ => $"[{result.Outcome}]",
            };
            // v0.13.0: "carry its host visibly" — an absolute-URL call site shows its host
            // regardless of link outcome, including a genuinely external API that still links
            // by path (CallSiteLinkResult.Host's own doc comment).
            string hostNote = result.Host is { } host ? $" [host: {host}]" : string.Empty;
            // v0.13.1: an inferred link must never look identical to a literal one
            // (CallSiteLinkResult.InferredMarker).
            builder.AppendLine($"  {CallSiteIdentity.PlaceOf(result.CallSite)} ({result.CallSite.Name}) {status}{result.InferredMarker}{hostNote}");
        }

        int remaining = filtered.Count - offset - page.Count;
        if (remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page, or filter by verb or prefix.");
        }

        await AppendLinkerStalenessNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        await AppendUnresolvedPointerNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        await AppendFrontendExclusionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Whether a page gets to an HTTP call: "in orderApi.cancel; used by OrderDialog; pages: src/app/orders/page.tsx" is a
    /// failure a user can see, "nothing uses orderApi.cancel" is dead code. Null when the graph does not say.
    /// </summary>
    private async Task<string?> ReachOfAsync(SymbolNode call, CancellationToken cancellationToken)
    {
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        if (isTest(call))
        {
            return "in a test";
        }

        var held = await _store.GetEdgesAsync(call.Id, EdgeDirection.Incoming, RelationshipKind.Uses, cancellationToken).ConfigureAwait(false);
        var holder = (await _store.GetNodesByIdsAsync(held.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false))
            .OrderBy(static n => n.Fqn, StringComparer.Ordinal).FirstOrDefault(static n => n.Kind != NodeKind.FrontendModule);
        if (holder is null)
        {
            return null;
        }

        if (RouteHandlerFile().IsMatch(holder.Fqn))
        {
            return $"in {ShortName(holder)}, a route handler: the framework calls it";
        }

        string way = await UsersAndPagesAsync(holder, isTest, cancellationToken).ConfigureAwait(false);
        return way.Length > 0 ? $"in {ShortName(holder)}{way}" : $"nothing uses {ShortName(holder)}";
    }

    /// <summary>"src/app/api/files/route.ts#GET": Next.js calls the function, so no code of the project does.</summary>
    [GeneratedRegex(@"(^|/)app/(.+/)?route.[jt]s#")]
    private static partial Regex RouteHandlerFile();

    private static void AppendFactoryCallsWithoutEndpoint(StringBuilder builder, List<CallSiteLinkResult> calls)
    {
        if (calls.Count == 0)
        {
            return;
        }

        builder.AppendLine($"note: {calls.Count} more call(s) without an endpoint are made by a factory. They fail only if a page uses them:");
        foreach (var call in calls.OrderBy(static r => r.CallSite.Fqn, StringComparer.Ordinal).Take(CrossStackListCap))
        {
            builder.AppendLine($"    {CallSiteIdentity.PlaceOf(call.CallSite)} ({call.CallSite.Name})");
        }

        if (calls.Count > CrossStackListCap)
        {
            builder.AppendLine($"    ...and {calls.Count - CrossStackListCap} more.");
        }
    }

    private static string VerbOfCallSite(SymbolNode callSite) =>
        callSite.Fqn[..callSite.Fqn.IndexOf(' ', StringComparison.Ordinal)];
}
