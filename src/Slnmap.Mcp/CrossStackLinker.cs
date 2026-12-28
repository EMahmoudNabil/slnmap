using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

/// <summary>
/// The disclosure taxonomy every <see cref="NodeKind.FrontendCallSite"/> lands in exactly one
/// of, per cross-stack-linker-investigation.md §Q2 (the six named outcomes). Not persisted —
/// this is <see cref="CrossStackLinker"/>'s own computation result, consumed by the `slnmap
/// link` verb's summary and the MCP tools, never written to the graph itself.
/// </summary>
public enum CallSiteLinkOutcome
{
    /// <summary>Exactly one same-verb endpoint skeleton-matches — one edge, no ambiguity.</summary>
    Unique,

    /// <summary>
    /// Several same-verb endpoints skeleton-matched, but the call site's own differing segment
    /// is a concrete literal, so route precedence (literal beats parameter) resolves it to
    /// exactly one edge (§Q2.2, the "row 4" gap, scoped).
    /// </summary>
    PrecedenceResolved,

    /// <summary>
    /// Several same-verb endpoints skeleton-match and precedence cannot disambiguate — either
    /// because the call site's own differing segment is itself a hole (no known runtime value
    /// to apply precedence to), or because two candidates are equally specific. A truthful set
    /// edge to every match, never a guessed single edge (§Q1/§Q2.2) — the same outcome covers
    /// genuine runtime fan-out and irreducible ambiguity; the linker does not distinguish them.
    /// </summary>
    SetEdge,

    /// <summary>No endpoint shares this skeleton at any verb — nothing on the backend resembles this path.</summary>
    NoSkeletonMatch,

    /// <summary>An endpoint shares this exact skeleton, but under a different HTTP verb.</summary>
    VerbMismatch,

    /// <summary>
    /// The call site's own verb is the extractor's honest "can't tell" sentinel (a bare
    /// `fetch(url, { method: computeMethod() })` with a non-literal method — walk.ts's
    /// `resolveFetchVerb`). Never guessed as GET or as whatever verb happens to skeleton-match.
    /// </summary>
    UnknownVerb,

    /// <summary>
    /// v0.13.0: the call site's own template starts with a <c>scheme://</c> prefix (an absolute
    /// URL — the real-world <c>API_ROOT = 'https://host/api'</c> shape) but <see
    /// cref="RouteTemplate.TrySplitAbsoluteUrl"/> could not cleanly isolate its host (e.g. an
    /// empty host, <c>https:///foo</c>). Never guessed at either way — not matched against any
    /// endpoint, disclosed via <see cref="CallSiteLinkResult.AmbiguityReason"/> instead.
    /// </summary>
    AmbiguousHost,

    /// <summary>
    /// No endpoint, and none is missing: the frontend answers the call itself, with a route handler or a file
    /// (<see cref="CallSiteLinkResult.ServedBy"/>).
    /// </summary>
    ServedByFrontend,
}

/// <summary>
/// One call site's linking outcome and, when linked, the endpoint(s) it hits.
/// <paramref name="ConflictingVerbEndpoints"/> is populated only for
/// <see cref="CallSiteLinkOutcome.VerbMismatch"/> — the endpoint(s) that share this exact
/// skeleton under a different verb, so a disclosure message can name them ("no POST registered;
/// GET /api/Customers exists") instead of just saying "no match" — empty otherwise.
/// <paramref name="AmbiguityReason"/> is populated only for the base-path double-match case of
/// <see cref="CallSiteLinkOutcome.SetEdge"/> (v0.12.3) — distinguishes "this call site's raw
/// path AND its base-path-prefixed path both independently matched a real endpoint" from
/// genuine runtime fan-out/irreducible ambiguity, which leaves this null. Null for every other
/// outcome, including the ordinary SetEdge case.
/// <paramref name="Host"/> is populated (v0.13.0) whenever the call site's own template was a
/// well-formed absolute URL — regardless of match outcome, and regardless of whether that host
/// has anything to do with the analyzed backend. A call site to a genuinely different, external
/// API still links purely by path when its path skeleton-matches; the host is carried here so a
/// human can see it was external, not silently hidden. Null for every ordinary relative-path call
/// site (the overwhelming majority).
/// <paramref name="ViaPrefixStripped"/> is true (v0.13.1) only when an absolute-URL call site
/// linked via the base-path-STRIPPED fallback candidate (§LinkOne) rather than its own literal
/// path as-is — an INFERRED link, not a literal one, and must never render identically to a
/// literal match (reports/v0130-regression-investigation-0of22-realworld.md, fix A). False for
/// every other outcome, including a literal absolute-URL match and every relative-path outcome.
/// <paramref name="ViaTokenTransformerTolerance"/> is true (v0.14.0) only when the link was made
/// by the last-resort token-transformer-tolerant fallback (<see cref="RouteTemplate.MatchesWithTokenTolerance"/>)
/// — an inferred link, never rendered like a literal one.
/// <paramref name="ViaDynamicBase"/> is true (v0.15.0) only when the call site's template starts
/// with an unresolved hole (<c>{*}/api/SellerPortal</c>, from <c>`${apiUrl}/api/SellerPortal`</c>
/// where <c>apiUrl</c> is computed at runtime) and the remainder linked as if it were the whole
/// path — the base may have been a host, a base path, or both, so this is an inferred link.
/// <paramref name="ViaProxy"/> is the route of the frontend the call was looked up through
/// (<see cref="ProxyRoute.From"/>): the user said where it leads, the code of the call does not.
/// <paramref name="ServedBy"/> is what of the frontend answers the call, for
/// <see cref="CallSiteLinkOutcome.ServedByFrontend"/> only.
/// </summary>
public sealed record CallSiteLinkResult(
    SymbolNode CallSite,
    CallSiteLinkOutcome Outcome,
    IReadOnlyList<SymbolNode> Endpoints,
    IReadOnlyList<SymbolNode> ConflictingVerbEndpoints,
    string? AmbiguityReason = null,
    string? Host = null,
    bool ViaPrefixStripped = false,
    bool ViaTokenTransformerTolerance = false,
    bool ViaDynamicBase = false,
    string? ViaProxy = null,
    string? ServedBy = null)
{
    /// <summary>
    /// The text every listing appends to a link that was inferred rather than literal — one
    /// marker per fallback, in the order the fallbacks were introduced; empty for a literal link.
    /// </summary>
    public string InferredMarker =>
        (ViaPrefixStripped ? " via prefix-stripped path" : string.Empty)
        + (ViaTokenTransformerTolerance ? " via token-transformer-tolerant match" : string.Empty)
        + (ViaDynamicBase ? " via dynamic-base path" : string.Empty)
        + (ViaProxy is not null ? $" via proxy route {ViaProxy}" : string.Empty);
}

/// <summary>
/// Phase 3: joins <see cref="NodeKind.FrontendCallSite"/> nodes to <see cref="NodeKind.Endpoint"/>
/// nodes already in the graph, per cross-stack-linker-investigation.md — a fully reviewed design,
/// executed here without re-deciding. Pure and stateless: given a graph, produces the linking
/// outcome for every call site; callers (the `slnmap link` verb, the MCP query tools) decide what
/// to do with the result (write <see cref="RelationshipKind.CallsEndpoint"/> edges, print a
/// summary, render a listing). No I/O here.
///
/// Lives alongside <see cref="RouteTemplate"/> rather than in Slnmap.Analysis (where
/// EndpointFacts/TsArtifactFacts live) specifically to avoid a circular project reference: this
/// class calls RouteTemplate directly (same assembly, no InternalsVisibleTo needed), and the new
/// MCP query tools that consume its results already live in this project too — Slnmap.Mcp only
/// references Slnmap.Core, so keeping both linker-adjacent pieces here needs zero new
/// ProjectReferences in either direction.
/// </summary>
public static class CrossStackLinker
{
    /// <summary>
    /// The extractor's honest "the real verb is genuinely unknown" sentinel
    /// (`slnmap-ts/src/walk.ts` `resolveFetchVerb`) — never guessed at, never linked.
    /// </summary>
    private const string UnknownVerb = "UNKNOWN";

    /// <summary>
    /// The linker's default base-path prefix (investigation §Q4 of
    /// ts-extractor-investigation.md): <see cref="NodeKind.FrontendCallSite"/>.Name stores the
    /// call site's literal/resolved path with no invented prefix; prepended before calling the
    /// shipped, unmodified <see cref="RouteTemplate"/>. Configurable per <see cref="Link"/>'s
    /// <c>basePathPrefix</c> parameter (`slnmap link --base-path`, v0.12.3) — this is only the
    /// back-compat default when the caller doesn't override it.
    /// </summary>
    public const string DefaultBasePathPrefix = "/api";

    /// <summary>
    /// Links every <see cref="NodeKind.FrontendCallSite"/> node in <paramref name="graph"/>
    /// against every <see cref="NodeKind.Endpoint"/> node in it. Order is undefined only in the
    /// sense that ties are broken deterministically by node id (SymbolNode's own ordinal-stable
    /// identity), never by insertion order — a `link` run on the same graph is idempotent by
    /// construction (§Q3/§Q6).
    /// </summary>
    public static IReadOnlyList<CallSiteLinkResult> Link(
        CodeGraph graph,
        string basePathPrefix = DefaultBasePathPrefix,
        IReadOnlyDictionary<string, IReadOnlySet<int>>? tokenTolerance = null,
        IReadOnlyList<ProxyRoute>? proxies = null,
        FrontendServed? served = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(basePathPrefix);

        var callSites = graph.Nodes
            .Where(n => n.Kind == NodeKind.FrontendCallSite)
            .OrderBy(n => n.Id, StringComparer.Ordinal)
            .ToList();
        if (callSites.Count == 0)
        {
            return [];
        }

        // v0.14.2: each endpoint's verb and normalized template are computed once here, not once
        // per call site per candidate skeleton (a regex Normalize for every call-site/endpoint pair).
        // So are its inline route constraints: a call site's literal segment never links
        // to a parameter whose constraint rejects it ('status-options' never binds {orderId:int}).
        var endpoints = graph.Nodes
            .Where(n => n.Kind == NodeKind.Endpoint)
            .Select(n => new PreparedEndpoint(n, VerbOf(n.Fqn), RouteTemplate.Normalize(n.Name), RouteConstraints.Parse(n.Name)))
            .ToList();
        var longestFirst = (proxies ?? []).OrderByDescending(static p => p.From.Length).ToList();
        return callSites
            .Select(callSite => LinkOne(callSite, endpoints, basePathPrefix, tokenTolerance, longestFirst))
            .Select(result => AnsweredByFrontend(result, served ?? FrontendServed.Nothing))
            .ToList();
    }

    /// <summary>
    /// A call without an endpoint may be one the frontend answers. The path is taken as it is written: with the base
    /// path that a client adds to it, it goes to the backend.
    /// </summary>
    private static CallSiteLinkResult AnsweredByFrontend(CallSiteLinkResult result, FrontendServed served)
    {
        if (result.Outcome is not (CallSiteLinkOutcome.NoSkeletonMatch or CallSiteLinkOutcome.VerbMismatch) || result.Host is not null)
        {
            return result;
        }

        bool dynamicBase = TrySplitDynamicBase(result.CallSite.Name, out string path);
        return served.AnswerTo(result.CallSite, VerbOf(result.CallSite.Fqn), path) is { } answer
            ? new CallSiteLinkResult(result.CallSite, CallSiteLinkOutcome.ServedByFrontend, [], [], ViaDynamicBase: dynamicBase, ServedBy: answer)
            : result;
    }

    /// <summary>One way to read a call's path: its skeleton, and what its own holes accept (null: anything).</summary>
    private sealed record Candidate(string Skeleton, RouteConstraints? Holes)
    {
        public static Candidate Of(string path) => new(RouteTemplate.Normalize(path), RouteConstraints.Parse(path));
    }

    /// <summary>The path the backend gets, and the route of the frontend that hands it on, when there is one.</summary>
    private static (string Path, string? Via) Through(IReadOnlyList<ProxyRoute> proxies, string path)
    {
        foreach (var proxy in proxies)
        {
            if (proxy.Apply(path) is { } handedOn)
            {
                return (handedOn, proxy.From);
            }
        }

        return (path, null);
    }

    /// <summary>An endpoint with its verb, normalized route template and inline route constraints (null: none) precomputed.</summary>
    private sealed record PreparedEndpoint(SymbolNode Node, string Verb, string Template, RouteConstraints? Constraints);

    /// <summary>The framework convention whose registration turns token tolerance on.</summary>
    public const string RouteTokenTransformerConvention = "Microsoft.AspNetCore.Mvc.ApplicationModels.RouteTokenTransformerConvention";

    /// <summary>
    /// v0.14.0 (B4): the per-endpoint token-segment sets the tolerant fallback needs, keyed by
    /// endpoint id — or null (tolerance off) unless a <c>RouteTokenTransformerConvention</c> is
    /// registered. Built from the graph's disclosures; endpoints without token segments are absent.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<int>>? BuildTokenTolerance(
        IEnumerable<Disclosure> routeConventions, IEnumerable<Disclosure> tokenSegments)
    {
        if (!routeConventions.Any(d => d.Kind == DisclosureKinds.RouteConvention
            && d.Detail.StartsWith(RouteTokenTransformerConvention, StringComparison.Ordinal)))
        {
            return null;
        }

        var tolerance = new Dictionary<string, IReadOnlySet<int>>(StringComparer.Ordinal);
        foreach (var disclosure in tokenSegments.Where(d => d.Kind == DisclosureKinds.TokenSegments))
        {
            if (DisclosureKinds.TryParseTokenSegmentsDetail(disclosure.Detail, out string fqn, out var indexes))
            {
                tolerance[SymbolNode.CreateId(NodeKind.Endpoint, fqn)] = indexes;
            }
        }

        return tolerance;
    }

    /// <summary>Flattens link results into the edges a `link` run should write.</summary>
    public static IReadOnlyList<RelationshipEdge> ToEdges(IEnumerable<CallSiteLinkResult> results) =>
        results
            .SelectMany(r => r.Endpoints.Select(e => new RelationshipEdge(r.CallSite.Id, e.Id, RelationshipKind.CallsEndpoint)))
            .ToList();

    /// <summary>
    /// v0.12.3 fix (reports/link-noskeletonmatch-investigation-report.md): the linker used to
    /// unconditionally match against <c>basePathPrefix + callSite.Name</c> alone. A call site
    /// whose OWN literal already includes the prefix (e.g. a bare `fetch('/api/orders')`, with
    /// no axios `baseURL` absorbing it) got double-prefixed to `/api/api/orders`, which can
    /// never skeleton-match the real `/api/orders` endpoint — <see cref="RouteTemplate.Matches"/>
    /// rejects on segment count before any string comparison. Fixed by trying BOTH the raw path
    /// and the prefixed path as independent candidate skeletons: if exactly one yields same-verb
    /// matches, resolve normally against that one (this is what makes the common convention —
    /// axios `baseURL` absorbs the prefix, call sites never carry it literally — keep working
    /// unchanged); if BOTH independently match, that is a genuine new ambiguity (not the same
    /// shape as ordinary fan-out, so disclosed with its own <see cref="CallSiteLinkResult.AmbiguityReason"/>
    /// rather than silently preferring one); if NEITHER matches, <see cref="CallSiteLinkOutcome.NoSkeletonMatch"/>
    /// as before. When <paramref name="basePathPrefix"/> is empty (`--base-path ""`) the two
    /// candidates are identical by construction — collapses to the single-candidate path with no
    /// possibility of a spurious ambiguity verdict.
    /// </summary>
    private static CallSiteLinkResult LinkOne(
        SymbolNode callSite,
        IReadOnlyList<PreparedEndpoint> endpoints,
        string basePathPrefix,
        IReadOnlyDictionary<string, IReadOnlySet<int>>? tokenTolerance,
        IReadOnlyList<ProxyRoute> proxies)
    {
        string verb = VerbOf(callSite.Fqn);
        if (verb == UnknownVerb)
        {
            return new CallSiteLinkResult(callSite, CallSiteLinkOutcome.UnknownVerb, [], []);
        }

        // v0.13.0: an absolute-URL call site (`https://host/api/orders`) is handled entirely
        // separately from the base-path-prefix dance below — it already specifies its own root,
        // so prepending an ASSUMED base path to a fully-qualified URL makes no sense the way it
        // does for a bare relative path. Matched by PATH ONLY; the host is carried on the result
        // regardless of match outcome (CallSiteLinkResult.Host's own doc comment) so a call site
        // that genuinely hits a different, external API still links by path but stays visibly
        // external, never silently treated as if it were this backend's own host.
        string written = CallSiteIdentity.PathOf(callSite);
        var split = RouteTemplate.TrySplitAbsoluteUrl(written, out string? host, out string pathOnly);
        if (split == RouteTemplate.AbsoluteUrlSplitResult.Ambiguous)
        {
            return new CallSiteLinkResult(
                callSite, CallSiteLinkOutcome.AmbiguousHost, [], [],
                AmbiguityReason: $"'{callSite.Name}' starts with a scheme (looks like an absolute URL) but its host could not be cleanly separated from its path — not matched against any endpoint");
        }

        if (split == RouteTemplate.AbsoluteUrlSplitResult.Clean)
        {
            var (absolute, viaAbsolute) = Through(proxies, pathOnly);
            return LinkAbsoluteUrl(callSite, verb, host!, absolute, endpoints, basePathPrefix, tokenTolerance) with { ViaProxy = viaAbsolute };
        }

        // v0.20.0: `${path}/${route}` names no endpoint. It used to get an edge to every two-segment
        // route, so one shared helper showed up as a caller of dozens of unrelated endpoints.
        if (RouteTemplate.Normalize(callSite.Name).Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } segments
            && segments.All(RouteTemplate.IsHole))
        {
            return new CallSiteLinkResult(
                callSite, CallSiteLinkOutcome.NoSkeletonMatch, [], [],
                AmbiguityReason: "every segment of the path is a runtime value, so it says nothing about which endpoint is called");
        }

        // v0.15.0: `${apiUrl}/api/SellerPortal` with a runtime-computed apiUrl arrives as
        // `{*}/api/SellerPortal`. The hole is the base (a host, a base path, or both — unknown),
        // so the remainder is linked exactly like a relative call site and any link made this way
        // is marked inferred. Found on a production frontend, where it was an orphan.
        bool dynamicBase = TrySplitDynamicBase(written, out string remainder);
        var (path, via) = Through(proxies, dynamicBase ? remainder : written);
        var result = LinkRelative(callSite, verb, path, endpoints, basePathPrefix, tokenTolerance) with { ViaProxy = via };
        return dynamicBase && result.Endpoints.Count > 0 ? result with { ViaDynamicBase = true } : result;
    }

    /// <summary>
    /// Whether <paramref name="template"/> starts with the extractor's anonymous hole as its whole
    /// first segment (<c>{*}/...</c>) and keeps at least one literal segment after it. A template
    /// of holes only (<c>{*}/{*}</c>) is not split: its remainder would match every parameterized
    /// endpoint. <paramref name="remainder"/> keeps its leading slash.
    /// </summary>
    public static bool TrySplitDynamicBase(string template, out string remainder)
    {
        remainder = template;
        if (!template.StartsWith("{*}/", StringComparison.Ordinal))
        {
            return false;
        }

        string rest = template["{*}".Length..];
        if (!RouteTemplate.Normalize(rest).Split('/').Any(static s => !RouteTemplate.IsHole(s)))
        {
            return false;
        }

        remainder = rest;
        return true;
    }

    /// <summary>The relative-path flow: the path as-is and with <paramref name="basePathPrefix"/> applied, then the token-tolerant fallback.</summary>
    private static CallSiteLinkResult LinkRelative(
        SymbolNode callSite,
        string verb,
        string path,
        IReadOnlyList<PreparedEndpoint> endpoints,
        string basePathPrefix,
        IReadOnlyDictionary<string, IReadOnlySet<int>>? tokenTolerance)
    {
        var raw = Candidate.Of(path);
        var prefixed = Candidate.Of(basePathPrefix + path);
        bool singleCandidate = raw.Skeleton == prefixed.Skeleton;

        var rawMatches = MatchSameVerb(endpoints, verb, raw);
        var prefixedMatches = singleCandidate ? rawMatches : MatchSameVerb(endpoints, verb, prefixed);
        if (!singleCandidate)
        {
            (rawMatches, prefixedMatches) = YieldCatchAllOnly(rawMatches, prefixedMatches);
        }

        if (!singleCandidate && rawMatches.Count > 0 && prefixedMatches.Count > 0)
        {
            var combined = rawMatches.Concat(prefixedMatches)
                .GroupBy(e => e.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            return new CallSiteLinkResult(
                callSite, CallSiteLinkOutcome.SetEdge, combined, [],
                AmbiguityReason: $"prefix-ambiguous: '{callSite.Name}' matches an endpoint both as-is and with the '{basePathPrefix}' prefix applied — not resolved automatically");
        }

        if (rawMatches.Count > 0)
        {
            return ResolveForSkeleton(callSite, raw.Skeleton, rawMatches);
        }

        if (prefixedMatches.Count > 0)
        {
            return ResolveForSkeleton(callSite, prefixed.Skeleton, prefixedMatches);
        }

        if (TryLinkWithTokenTolerance(
                callSite, verb, endpoints, tokenTolerance, basePathPrefix,
                raw, singleCandidate ? null : prefixed, secondIsStripped: false) is { } tolerant)
        {
            return tolerant;
        }

        var otherVerbMatches = MatchAnyVerb(endpoints, raw);
        if (!singleCandidate)
        {
            otherVerbMatches = otherVerbMatches
                .Concat(MatchAnyVerb(endpoints, prefixed))
                .GroupBy(e => e.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
        }

        var outcome = otherVerbMatches.Count > 0 ? CallSiteLinkOutcome.VerbMismatch : CallSiteLinkOutcome.NoSkeletonMatch;
        return new CallSiteLinkResult(callSite, outcome, [], otherVerbMatches);
    }

    /// <summary>
    /// v0.13.1 fix (reports/v0130-regression-investigation-0of22-realworld.md, fix A): an
    /// absolute-URL call site's stripped path (`pathOnly`, host already removed) is matched
    /// against endpoints AS-IS first — but real-world backends sometimes register routes WITHOUT
    /// the base-path segment the frontend's own `API_ROOT` bakes in (e.g. an ASP.NET MVC
    /// <c>IApplicationModelConvention</c> injects <c>/api</c> at runtime, invisible to static
    /// endpoint extraction — confirmed against the real `gothinkster/aspnetcore-realworld-example-app`
    /// + `react-redux-realworld-example-app` pair). A SECOND candidate — the same path with
    /// <paramref name="basePathPrefix"/> stripped from its front, when present — is tried ONLY as
    /// a sequential fallback: it is never preferred over a match the as-authored path already
    /// found, and it is never silently substituted — a link made through it is always visibly
    /// marked (<see cref="CallSiteLinkResult.ViaPrefixStripped"/>), never rendered like a literal
    /// match. If BOTH the as-authored path and the stripped path independently match a real
    /// endpoint, that is disclosed as a set-edge ambiguity (reusing the exact "prefix-ambiguous"
    /// shape the relative-path add-prefix case already has, v0.12.3) rather than silently
    /// preferring one. <paramref name="basePathPrefix"/> empty (`--base-path ""`) disables the
    /// stripped candidate entirely — same "opt out of all base-path guessing" contract the
    /// relative-path flow already honors.
    /// </summary>
    private static CallSiteLinkResult LinkAbsoluteUrl(
        SymbolNode callSite,
        string verb,
        string host,
        string pathOnly,
        IReadOnlyList<PreparedEndpoint> endpoints,
        string basePathPrefix,
        IReadOnlyDictionary<string, IReadOnlySet<int>>? tokenTolerance)
    {
        var asAuthored = Candidate.Of(pathOnly);
        var asAuthoredMatches = MatchSameVerb(endpoints, verb, asAuthored);

        var stripped = TryStripBasePathPrefix(asAuthored, basePathPrefix);
        var strippedMatches = stripped is not null
            ? MatchSameVerb(endpoints, verb, stripped)
            : [];
        (asAuthoredMatches, strippedMatches) = YieldCatchAllOnly(asAuthoredMatches, strippedMatches);

        if (stripped is not null && asAuthoredMatches.Count > 0 && strippedMatches.Count > 0)
        {
            var combined = asAuthoredMatches.Concat(strippedMatches)
                .GroupBy(e => e.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            return new CallSiteLinkResult(
                callSite, CallSiteLinkOutcome.SetEdge, combined, [],
                AmbiguityReason: $"prefix-ambiguous: '{callSite.Name}' matches an endpoint both as its own path and with the '{basePathPrefix}' prefix stripped — not resolved automatically",
                Host: host);
        }

        if (asAuthoredMatches.Count > 0)
        {
            return ResolveForSkeleton(callSite, asAuthored.Skeleton, asAuthoredMatches) with { Host = host };
        }

        if (strippedMatches.Count > 0)
        {
            // Sequential fallback: only reached because asAuthoredMatches was empty above — never
            // preferred over an as-authored match, always visibly marked as inferred.
            return ResolveForSkeleton(callSite, stripped!.Skeleton, strippedMatches) with { Host = host, ViaPrefixStripped = true };
        }

        if (TryLinkWithTokenTolerance(
                callSite, verb, endpoints, tokenTolerance, basePathPrefix,
                asAuthored, stripped, secondIsStripped: true) is { } tolerant)
        {
            return tolerant with { Host = host };
        }

        var otherVerbMatches = MatchAnyVerb(endpoints, asAuthored);
        if (stripped is not null)
        {
            otherVerbMatches = otherVerbMatches
                .Concat(MatchAnyVerb(endpoints, stripped))
                .GroupBy(e => e.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
        }

        var outcome = otherVerbMatches.Count > 0 ? CallSiteLinkOutcome.VerbMismatch : CallSiteLinkOutcome.NoSkeletonMatch;
        return new CallSiteLinkResult(callSite, outcome, [], otherVerbMatches, Host: host);
    }

    /// <summary>
    /// Segment-aware: returns <paramref name="path"/> with the normalized
    /// <paramref name="basePathPrefix"/> removed from its front, or null when the prefix is empty
    /// (disables the fallback entirely) or <paramref name="path"/> doesn't start with it at a
    /// segment boundary — never a partial-word match (e.g. "apiary" must not strip as "api" +
    /// "ary"). Root-only skeleton (`skeleton == normalizedPrefix` exactly) strips to "".
    /// </summary>
    private static Candidate? TryStripBasePathPrefix(Candidate path, string basePathPrefix)
    {
        string normalizedPrefix = RouteTemplate.Normalize(basePathPrefix);
        if (normalizedPrefix.Length == 0)
        {
            return null;
        }

        if (path.Skeleton == normalizedPrefix)
        {
            return new Candidate(string.Empty, null);
        }

        string withSlash = normalizedPrefix + "/";
        return path.Skeleton.StartsWith(withSlash, StringComparison.Ordinal)
            ? new Candidate(path.Skeleton[withSlash.Length..], path.Holes?.WithoutFirst(withSlash.Count(static c => c == '/')))
            : null;
    }

    /// <summary>
    /// v0.14.0 (B4): the last-resort fallback, reached only when no literal or prefix candidate
    /// matched. Tries the same candidate skeletons in the same order with
    /// <see cref="RouteTemplate.MatchesWithTokenTolerance"/>, restricted to endpoints that have
    /// token segments. The same "never silently prefer" rule applies: if both candidates match,
    /// that is a set edge with an ambiguity reason. Every result is marked
    /// <see cref="CallSiteLinkResult.ViaTokenTransformerTolerance"/>. Null when tolerance is off
    /// or nothing matches.
    /// </summary>
    private static CallSiteLinkResult? TryLinkWithTokenTolerance(
        SymbolNode callSite,
        string verb,
        IReadOnlyList<PreparedEndpoint> endpoints,
        IReadOnlyDictionary<string, IReadOnlySet<int>>? tokenTolerance,
        string basePathPrefix,
        Candidate firstPath,
        Candidate? secondPath,
        bool secondIsStripped)
    {
        if (tokenTolerance is null || tokenTolerance.Count == 0)
        {
            return null;
        }

        var first = MatchSameVerbTolerant(endpoints, verb, firstPath, tokenTolerance);
        var second = secondPath is null ? [] : MatchSameVerbTolerant(endpoints, verb, secondPath, tokenTolerance);
        (first, second) = YieldCatchAllOnly(first, second);
        if (first.Count > 0 && second.Count > 0)
        {
            var combined = first.Concat(second)
                .GroupBy(e => e.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            string how = secondIsStripped ? "stripped" : "applied";
            return new CallSiteLinkResult(
                callSite, CallSiteLinkOutcome.SetEdge, combined, [],
                AmbiguityReason: $"prefix-ambiguous: '{callSite.Name}' matches (token-transformer-tolerant) both as-is and with the '{basePathPrefix}' prefix {how} — not resolved automatically",
                ViaTokenTransformerTolerance: true);
        }

        if (first.Count > 0)
        {
            return ResolveForSkeleton(callSite, firstPath.Skeleton, first) with { ViaTokenTransformerTolerance = true };
        }

        if (second.Count > 0)
        {
            return ResolveForSkeleton(callSite, secondPath!.Skeleton, second) with
            {
                ViaTokenTransformerTolerance = true,
                ViaPrefixStripped = secondIsStripped,
            };
        }

        return null;
    }

    private static List<SymbolNode> MatchSameVerbTolerant(
        IReadOnlyList<PreparedEndpoint> endpoints,
        string verb,
        Candidate path,
        IReadOnlyDictionary<string, IReadOnlySet<int>> tokenTolerance) =>
        endpoints
            .Where(e => e.Verb == verb
                && tokenTolerance.TryGetValue(e.Node.Id, out var segments)
                && RouteTemplate.MatchesWithTokenTolerance(e.Template, path.Skeleton, segments, e.Constraints, path.Holes))
            .Select(e => e.Node)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

    private static List<SymbolNode> MatchSameVerb(IReadOnlyList<PreparedEndpoint> endpoints, string verb, Candidate path) =>
        endpoints
            .Where(e => e.Verb == verb && RouteTemplate.Matches(e.Template, path.Skeleton, e.Constraints, path.Holes))
            .Select(e => e.Node)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

    private static List<SymbolNode> MatchAnyVerb(IReadOnlyList<PreparedEndpoint> endpoints, Candidate path) =>
        endpoints
            .Where(e => RouteTemplate.Matches(e.Template, path.Skeleton, e.Constraints, path.Holes))
            .Select(e => e.Node)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

    private static CallSiteLinkResult ResolveForSkeleton(SymbolNode callSite, string skeleton, IReadOnlyList<SymbolNode> sameVerbMatches)
    {
        if (sameVerbMatches.Count == 1)
        {
            return new CallSiteLinkResult(callSite, CallSiteLinkOutcome.Unique, sameVerbMatches, []);
        }

        return TryResolveByLiteralPrecedence(skeleton, sameVerbMatches) is { } winner
            ? new CallSiteLinkResult(callSite, CallSiteLinkOutcome.PrecedenceResolved, [winner], [])
            : new CallSiteLinkResult(callSite, CallSiteLinkOutcome.SetEdge, sameVerbMatches, []);
    }

    /// <summary>
    /// The scoped route-precedence rule (§Q2.2): applies ONLY when the call site's own segment
    /// at every position where the candidates differ is a concrete literal — that literal IS the
    /// value ASP.NET would receive at runtime, so "literal beats parameter" can be legitimately
    /// applied. If the call site's own segment there is itself a hole, no concrete value is
    /// known and precedence has nothing to compare against — this deliberately returns null
    /// (the caller falls through to a set edge), the same outcome as true fan-out. This is NOT a
    /// general ASP.NET route-precedence engine (a custom or unknown constraint is never ranked on,
    /// nor is a catch-all's constraint) — the measured real data never needed one (investigation §Q6).
    ///
    /// Candidates are compared by what binds each of the call's segments: a literal ranks before a
    /// complex segment or a constrained parameter, those before an unconstrained parameter, and a
    /// parameter before a catch-all (<c>{*path}</c>), as in ASP.NET's own route precedence
    /// (<see cref="PrecedenceRank"/>) — so <c>/api/orders/{orderId:int}</c> wins over
    /// <c>/api/orders/{slug}</c> for <c>/api/orders/42</c>, and <c>/api/files/{id}</c> and <c>/api/files/readme</c> both win over
    /// <c>/api/files/{*path}</c> for <c>/api/files/readme</c>. Past the call's last segment, a
    /// template that ends there ranks before one with an optional segment left out
    /// (<c>/api/orders</c> beats <c>/api/orders/{id?}</c> for <c>/api/orders</c>) — the call's
    /// path ending there is as concrete as a literal.
    /// </summary>
    private static SymbolNode? TryResolveByLiteralPrecedence(string callSkeleton, IReadOnlyList<SymbolNode> candidates)
    {
        string[] callSegments = callSkeleton.Split('/');
        var withSegments = candidates
            .Select(c =>
            {
                string[] bindings = RouteTemplate.SegmentBindings(RouteTemplate.Normalize(c.Name), callSegments.Length);
                var constraints = RouteConstraints.Parse(c.Name);
                string[] ranked = bindings
                    .Select((binding, i) => binding + PrecedenceRank(binding, i, callSegments, constraints))
                    .ToArray();
                return (Node: c, Segments: ranked);
            })
            .ToList();
        int width = withSegments.Max(c => c.Segments.Length);

        // A position differs when what binds there differs — or only its rank does
        // ({orderId:int} and {slug} share the skeleton token {x}).
        var diffPositions = Enumerable.Range(0, width)
            .Where(i => withSegments.Select(c => BindingAt(c.Segments, i)).Distinct().Count() > 1)
            .ToList();
        if (diffPositions.Count == 0)
        {
            // All candidates are identical at every segment (e.g. duplicate Endpoint
            // registrations of the same route) -- nothing to disambiguate; a set edge to all of
            // them is correct, since they genuinely are indistinguishable in the graph.
            return null;
        }

        bool callIsLiteralAtEveryDiff = diffPositions.All(i => i >= callSegments.Length || !RouteTemplate.IsHole(callSegments[i]));
        if (!callIsLiteralAtEveryDiff)
        {
            return null;
        }

        // Score each candidate at each differing position; the candidate with the
        // lexicographically smallest score wins IF it is the unique minimum.
        var scored = withSegments
            .Select(c => (c.Node, ScoreKey: string.Concat(diffPositions.Select(i => RankAt(c.Segments, i)))))
            .OrderBy(c => c.ScoreKey, StringComparer.Ordinal)
            .ToList();

        var winners = scored.Where(c => c.ScoreKey == scored[0].ScoreKey).ToList();
        return winners.Count == 1 ? winners[0].Node : null;
    }

    /// <summary>What binds path position <paramref name="i"/> in a candidate, rank last; empty past the template's end.</summary>
    private static string BindingAt(string[] rankedBindings, int i) => i < rankedBindings.Length ? rankedBindings[i] : string.Empty;

    /// <summary>The rank of what binds path position <paramref name="i"/>; past the template's end it ranks as a literal.</summary>
    private static char RankAt(string[] rankedBindings, int i) => i < rankedBindings.Length ? rankedBindings[i][^1] : '0';

    /// <summary>
    /// ASP.NET Core's inbound route precedence for what binds the call's segment at
    /// <paramref name="i"/> — lower wins: 0 a literal (or a position past the call's end, where
    /// the template's own segment is left out), 1 a complex segment (<c>{name}.{ext}</c>) or a
    /// parameter whose constraints were all checked against the call's value
    /// (<c>{orderId:int}</c>), 2 any other parameter (an unknown or custom constraint might reject
    /// the value at runtime, so it is not ranked on), 3 a catch-all.
    /// </summary>
    private static char PrecedenceRank(string binding, int i, string[] callSegments, RouteConstraints? constraints)
    {
        string? value = i < callSegments.Length ? callSegments[i] : null;
        return binding switch
        {
            RouteTemplate.CatchAllToken => '3',
            RouteTemplate.ParameterToken or RouteTemplate.OptionalToken =>
                value is not null && constraints is not null && constraints.IsVerifiedConstrained(i, value) ? '1' : '2',
            _ => value is not null && constraints is not null && constraints.ComplexSegmentAccepts(i, value) ? '1' : '0',
        };
    }

    /// <summary>
    /// When BOTH of a call site's candidate paths (as-is and with the base path applied or
    /// stripped) match, a candidate whose every match is a catch-all route (<c>{*path}</c>) yields
    /// to the other: a catch-all is the least specific route there is (a root <c>/{*slug}</c>
    /// matches every path), so it must not make an otherwise clean link prefix-ambiguous — the
    /// same "literal or parameter beats catch-all" rule <see cref="TryResolveByLiteralPrecedence"/>
    /// applies within one candidate. Both catch-all-only, or neither, stays as it was.
    /// </summary>
    private static (List<SymbolNode> First, List<SymbolNode> Second) YieldCatchAllOnly(List<SymbolNode> first, List<SymbolNode> second)
    {
        if (first.Count == 0 || second.Count == 0)
        {
            return (first, second);
        }

        bool firstCatchAllOnly = first.All(IsCatchAllRoute);
        bool secondCatchAllOnly = second.All(IsCatchAllRoute);
        return (firstCatchAllOnly, secondCatchAllOnly) switch
        {
            (true, false) => ([], second),
            (false, true) => (first, []),
            _ => (first, second),
        };
    }

    private static bool IsCatchAllRoute(SymbolNode endpoint) => RouteTemplate.EndsWithCatchAll(RouteTemplate.Normalize(endpoint.Name));

    /// <summary>The verb is the FQN's first token — "GET /api/sellers" -> "GET" (matches SlnmapQueries.Endpoints.cs's own convention).</summary>
    private static string VerbOf(string fqn) => fqn[..fqn.IndexOf(' ', StringComparison.Ordinal)];
}
