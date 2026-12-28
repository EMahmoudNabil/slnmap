using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int EndpointListCap = 100;
    private const int EndpointFindCap = 25;
    private const int LiteralSiblingCap = 10;
    private static readonly string[] KnownVerbs = ["GET", "POST", "PUT", "DELETE", "PATCH"];

    /// <summary>
    /// Lists Endpoint nodes grouped by project, each with its handler and registration file:line,
    /// optionally filtered by HTTP verb and/or route prefix. Appends the analysis's
    /// unresolved-registration count when non-zero, so coverage is never overstated.
    /// </summary>
    /// <param name="offset">
    /// Where in the full (filtered) list this page starts — the same paging as find_usages:
    /// <see cref="EndpointListCap"/> per call, the header carries the exact total and the output
    /// names the offset of the next page. The list is ordered by template, then verb (unique per
    /// endpoint), so pages never overlap or skip.
    /// </param>
    public async Task<string> ListEndpointsAsync(string? verb, string? prefix, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        offset = Math.Max(offset, 0);
        string? verbFilter = null;
        if (!string.IsNullOrWhiteSpace(verb))
        {
            verbFilter = verb.Trim().ToUpperInvariant();
            if (!KnownVerbs.Contains(verbFilter, StringComparer.Ordinal))
            {
                return ToolFailure.InvalidParameter(
                    "verb",
                    ToolParameters.Of(nameof(SlnmapTools.ListEndpoints)),
                    $"Unknown verb '{verb}'. Valid verbs: {string.Join(", ", KnownVerbs)}.");
            }
        }

        var endpoints = await _store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false);
        if (endpoints.Count == 0)
        {
            return await NoEndpointsMessageAsync(cancellationToken).ConfigureAwait(false);
        }

        string? normalizedPrefix = string.IsNullOrWhiteSpace(prefix) ? null : RouteTemplate.Normalize(prefix);
        var filtered = endpoints
            .Where(e => verbFilter is null || VerbOf(e).Equals(verbFilter, StringComparison.Ordinal))
            .Where(e => normalizedPrefix is null || RouteTemplate.StartsWithPrefix(RouteTemplate.Normalize(e.Name), normalizedPrefix))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ThenBy(e => VerbOf(e), StringComparer.Ordinal)
            .ToList();

        string filterNote = (verbFilter, prefix) switch
        {
            (null, null or "") => string.Empty,
            (not null, null or "") => $" with verb {verbFilter}",
            (null, _) => $" under '{prefix}'",
            _ => $" with verb {verbFilter} under '{prefix}'",
        };
        if (filtered.Count == 0)
        {
            var none = new StringBuilder();
            none.AppendLine($"0 of {endpoints.Count} endpoint(s) match{filterNote}. "
                + "The prefix is compared against the composed route template (e.g. '/api/sellers'); call list_endpoints without filters to see everything.");
            await AppendUnresolvedRegistrationsAsync(none, cancellationToken).ConfigureAwait(false);
            return none.ToString().TrimEnd();
        }

        var page = filtered.Skip(offset).Take(EndpointListCap).ToList();
        bool paged = offset > 0 || filtered.Count > EndpointListCap;
        string pageNote = paged && page.Count > 0
            ? $" (showing {offset + 1}-{offset + page.Count} of {filtered.Count})"
            : string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine($"{filtered.Count} endpoint(s){filterNote}{pageNote}:");
        if (page.Count == 0)
        {
            int lastPageStart = (filtered.Count - 1) / EndpointListCap * EndpointListCap;
            builder.AppendLine($"  offset {offset} is past the end: {filtered.Count} endpoint(s) in total; the last page starts at offset {lastPageStart}.");
        }

        await AppendEndpointLinesAsync(builder, page, cancellationToken).ConfigureAwait(false);
        int remaining = filtered.Count - offset - page.Count;
        if (page.Count > 0 && remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page, or filter by prefix or verb.");
        }

        await AppendUnresolvedNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Finds endpoints whose route template matches <paramref name="route"/> — exact, or by the
    /// framework's own matching semantics (case-insensitive; a {param} hole binds a concrete
    /// segment, in either direction — but only a segment the parameter's inline route
    /// constraints accept, so "status-options" never binds {orderId:int}; an optional {id?}
    /// segment may be absent, and a catch-all {*path} binds the rest of the path). Optionally
    /// narrowed by verb. A miss names the same-shaped endpoints a constraint ruled out.
    /// A template query's holes follow the same rules in the other direction: a constrained hole
    /// (<c>{assignmentId:int}</c>) binds only a literal its constraints accept (never
    /// <c>user-options</c>). An unconstrained hole (<c>{p}</c>) does bind a literal — the routes
    /// overlap — but when some match has a parameter wherever the query has a hole, the matches
    /// whose literal segment fills a query hole are listed apart, labelled as literal sibling
    /// routes: the template names the parameter route, and ASP.NET's precedence sends the literal
    /// path to the literal route. With no such parameter match, the literal routes are the matches.
    /// </summary>
    public async Task<string> FindEndpointAsync(string route, string? verb, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        if (string.IsNullOrWhiteSpace(route))
        {
            return ToolFailure.MissingParameter(
                "route",
                ToolParameters.Of(nameof(SlnmapTools.FindEndpoint)),
                "Provide a route in 'route', e.g. {\"route\": \"/api/sellers/{id}\"} — a concrete path like \"/api/sellers/42\" also matches its template.");
        }

        string? verbFilter = null;
        if (!string.IsNullOrWhiteSpace(verb))
        {
            verbFilter = verb.Trim().ToUpperInvariant();
            if (!KnownVerbs.Contains(verbFilter, StringComparer.Ordinal))
            {
                return ToolFailure.InvalidParameter(
                    "verb",
                    ToolParameters.Of(nameof(SlnmapTools.FindEndpoint)),
                    $"Unknown verb '{verb}'. Valid verbs: {string.Join(", ", KnownVerbs)}.");
            }
        }

        var endpoints = await _store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false);
        if (endpoints.Count == 0)
        {
            return await NoEndpointsMessageAsync(cancellationToken).ConfigureAwait(false);
        }

        string normalizedQuery = RouteTemplate.Normalize(route);
        // A template query's own constraints: its {id:int} hole binds only a literal it accepts.
        var queryConstraints = RouteConstraints.Parse(route);
        var matches = endpoints
            .Where(e => verbFilter is null || VerbOf(e).Equals(verbFilter, StringComparison.Ordinal))
            .Where(e => RouteTemplate.Matches(RouteTemplate.Normalize(e.Name), normalizedQuery, RouteConstraints.Parse(e.Name), queryConstraints))
            .OrderBy(e => e.Fqn, StringComparer.Ordinal)
            .ToList();

        // v0.14.0 (B4): no literal match, but a RouteTokenTransformerConvention is registered — try
        // the token-tolerant comparison (token-derived segments only), and say so on every hit.
        bool viaTokenTolerance = false;
        if (matches.Count == 0)
        {
            var tokenTolerance = CrossStackLinker.BuildTokenTolerance(
                await _store.GetDisclosuresAsync(DisclosureKinds.RouteConvention, cancellationToken).ConfigureAwait(false),
                await _store.GetDisclosuresAsync(DisclosureKinds.TokenSegments, cancellationToken).ConfigureAwait(false));
            if (tokenTolerance is { Count: > 0 })
            {
                matches = endpoints
                    .Where(e => verbFilter is null || VerbOf(e).Equals(verbFilter, StringComparison.Ordinal))
                    .Where(e => tokenTolerance.TryGetValue(e.Id, out var segments)
                        && RouteTemplate.MatchesWithTokenTolerance(
                            RouteTemplate.Normalize(e.Name), normalizedQuery, segments, RouteConstraints.Parse(e.Name), queryConstraints))
                    .OrderBy(e => e.Fqn, StringComparer.Ordinal)
                    .ToList();
                viaTokenTolerance = matches.Count > 0;
            }
        }

        var builder = new StringBuilder();
        if (matches.Count == 0)
        {
            string verbNote = verbFilter is null ? string.Empty : $" with verb {verbFilter}";
            builder.AppendLine($"No endpoint matches '{route}'{verbNote} (compared case-insensitively, {{param}} holes match concrete segments their route constraints accept).");

            // An endpoint whose shape matches but whose constraint rejects a segment
            // (":int" cannot bind "status-options") is named, so the miss is not a mystery.
            var constraintRejected = endpoints
                .Where(e => verbFilter is null || VerbOf(e).Equals(verbFilter, StringComparison.Ordinal))
                .Where(e => RouteTemplate.Matches(RouteTemplate.Normalize(e.Name), normalizedQuery))
                .OrderBy(e => e.Fqn, StringComparer.Ordinal)
                .Take(SuggestionCap)
                .ToList();
            if (constraintRejected.Count > 0)
            {
                builder.AppendLine("Same route shape, but a route constraint rejects a segment of this path (e.g. :int cannot bind a non-number) — the endpoint's, or the query's own:");
                await AppendEndpointLinesAsync(builder, constraintRejected, cancellationToken).ConfigureAwait(false);
            }

            var near = NearMisses(endpoints, normalizedQuery).Except(constraintRejected).ToList();
            if (near.Count > 0)
            {
                builder.AppendLine("Did you mean:");
                await AppendEndpointLinesAsync(builder, near, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                builder.AppendLine("Use list_endpoints to browse all routes, optionally filtered by prefix (a tool of 'slnmap serve --tools all'), or explain with \"/api/route/*\" for one feature.");
            }

            await AppendUnresolvedRegistrationsAsync(builder, cancellationToken).ConfigureAwait(false);
            await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
            return builder.ToString().TrimEnd();
        }

        // A template query names a parameter route: when some match has a parameter wherever the
        // query has a hole, a match whose LITERAL segment fills a query hole is a sibling route
        // (ASP.NET sends that literal path to the literal route first) — listed apart, labelled.
        var literalSiblings = matches
            .Where(e => RouteTemplate.QueryHoleBindsLiteral(RouteTemplate.Normalize(e.Name), normalizedQuery))
            .ToList();
        if (literalSiblings.Count == matches.Count)
        {
            literalSiblings = [];
        }
        else if (literalSiblings.Count > 0)
        {
            matches = matches.Except(literalSiblings).ToList();
        }

        string siblingNote = literalSiblings.Count > 0 ? $" (+{literalSiblings.Count} literal route(s) listed separately)" : string.Empty;
        builder.AppendLine(viaTokenTolerance
            ? $"{matches.Count} endpoint(s) match '{route}' via token-transformer-tolerant match (inferred: a registered "
                + "RouteTokenTransformerConvention rewrites [controller]/[action] segments; only those segments were compared "
                + $"ignoring '-'/'_' — no literal match exists){siblingNote}:"
            : $"{matches.Count} endpoint(s) match '{route}'{siblingNote}:");
        await AppendEndpointLinesAsync(builder, matches.Take(EndpointFindCap).ToList(), cancellationToken, includeFrontendCallers: true).ConfigureAwait(false);
        if (matches.Count > EndpointFindCap)
        {
            builder.AppendLine($"  ...and {matches.Count - EndpointFindCap} more — give a more specific route or a verb.");
        }

        if (literalSiblings.Count > 0)
        {
            builder.AppendLine(
                "Literal routes a {param} hole in the query also matches — different endpoints from the parameter route above; "
                + "ASP.NET routes these literal paths to them first:");
            await AppendEndpointLinesAsync(builder, literalSiblings.Take(LiteralSiblingCap).ToList(), cancellationToken).ConfigureAwait(false);
            if (literalSiblings.Count > LiteralSiblingCap)
            {
                builder.AppendLine($"  ...and {literalSiblings.Count - LiteralSiblingCap} more — give a verb or a more specific route.");
            }
        }

        await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        return builder.ToString().TrimEnd();
    }

    private async Task<string> NoEndpointsMessageAsync(CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        builder.Append(
            "The graph contains no Endpoint nodes. Endpoints are extracted at analyze time from ASP.NET Core "
            + "Minimal API registrations (MapGet/MapPost/...) and attribute-routed controllers ([Route]/[HttpGet]) — "
            + "re-run 'slnmap analyze' with a current slnmap if this graph predates them.");
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (meta.TryGetValue(MetaKeys.ConventionalControllers, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int conventional)
            && conventional > 0)
        {
            builder.Append(
                $" Note: this solution has {conventional} conventionally-routed controller(s) (no route attributes; "
                + "routed by MapControllerRoute patterns) — those are a different routing system and are not modeled.");
        }

        if (meta.TryGetValue(MetaKeys.ControllersRouteAttributesUnresolved, out var unresolvedAttributesRaw)
            && int.TryParse(unresolvedAttributesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int unresolvedAttributes)
            && unresolvedAttributes > 0)
        {
            builder.Append(
                $" Note: {unresolvedAttributes} controller(s) have route attributes whose types don't resolve (is the "
                + "project restored?) — their routes can't be read, so their actions are not modeled.");
        }

        if (meta.TryGetValue(MetaKeys.RazorPagesNotModeled, out var razorPagesRaw)
            && int.TryParse(razorPagesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int razorPages)
            && razorPages > 0)
        {
            builder.Append(
                $" Note: this solution has {razorPages} Razor Page(s) (PageModel-derived, OnGet/OnPost/... handlers) — "
                + "those route by file location, a different routing system, and are not modeled.");
        }

        if (meta.TryGetValue(MetaKeys.ControllerLikeClassesUnrecognized, out var controllerLikeRaw)
            && int.TryParse(controllerLikeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int controllerLike)
            && controllerLike > 0)
        {
            builder.Append(
                $" Note: this solution has {controllerLike} class(es) that look like a controller but were not "
                + "recognized as one (see 'slnmap analyze --verbose' for which, and why).");
        }

        return builder.ToString();
    }

    /// <summary>The verb is the FQN's first token — "GET /api/sellers" → "GET" (design §2.3: no extra columns).</summary>
    private static string VerbOf(SymbolNode endpoint)
    {
        int space = endpoint.Fqn.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? endpoint.Fqn[..space] : endpoint.Fqn;
    }

    /// <summary>
    /// Renders endpoints grouped by owning project as "VERB template → handler — file:line".
    /// <paramref name="includeFrontendCallers"/> (find_endpoint only — list_endpoints stays as
    /// dense as it already is) appends a "Called from the frontend by:" line naming every
    /// FrontendCallSite with an incoming CallsEndpoint edge, per
    /// cross-stack-linker-implementation.md Part 3.3.
    /// </summary>
    private async Task AppendEndpointLinesAsync(
        StringBuilder builder, IReadOnlyList<SymbolNode> endpoints, CancellationToken cancellationToken, bool includeFrontendCallers = false)
    {
        var attributor = ProjectAttributor.From(
            await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        var resolver = new LineResolver();
        bool listedFrontendCallers = false;

        // --route-prefix (v0.14.0): a user-stated prefix is never presented as derived from code.
        var prefixed = (await _store.GetDisclosuresAsync(DisclosureKinds.RoutePrefixApplied, cancellationToken).ConfigureAwait(false))
            .Select(static d => d.Detail)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var group in endpoints
            .GroupBy(e => attributor.ProjectOf(e.FilePath) ?? "(unknown project)")
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            builder.AppendLine($"{group.Key}:");
            foreach (var endpoint in group)
            {
                var handlerEdges = await _store.GetEdgesAsync(endpoint.Id, EdgeDirection.Outgoing, RelationshipKind.HandledBy, cancellationToken).ConfigureAwait(false);
                var handlers = await _store.GetNodesByIdsAsync(handlerEdges.Select(e => e.TargetId), cancellationToken).ConfigureAwait(false);
                string handlerLabel = handlers.Count switch
                {
                    0 => "(no resolvable handler — lambda or local function)",
                    1 => handlers[0].Fqn,
                    _ => string.Join(" | ", handlers.Select(h => h.Fqn).OrderBy(f => f, StringComparer.Ordinal)),
                };
                string location = endpoint.FilePath is { } file
                    ? $" — {file}:{resolver.LineOf(file, endpoint.Span?.Start ?? 0)}"
                    : string.Empty;
                string prefixNote = prefixed.Contains(endpoint.Fqn) ? " [prefix: user-supplied]" : string.Empty;
                builder.AppendLine($"  {endpoint.Fqn}{prefixNote} → {handlerLabel}{location}");

                if (includeFrontendCallers)
                {
                    var callerEdges = await _store.GetEdgesAsync(endpoint.Id, EdgeDirection.Incoming, RelationshipKind.CallsEndpoint, cancellationToken).ConfigureAwait(false);
                    if (callerEdges.Count > 0)
                    {
                        var callers = await _store.GetNodesByIdsAsync(callerEdges.Select(e => e.SourceId), cancellationToken).ConfigureAwait(false);
                        var inferredLinks = await InferredLinkMarkersAsync(callers, cancellationToken).ConfigureAwait(false);
                        listedFrontendCallers = true;
                        string callerList = string.Join(", ", callers
                            .OrderBy(c => c.Fqn, StringComparer.Ordinal)
                            .Select(c => c.Fqn + (inferredLinks.GetValueOrDefault(c.Id) ?? string.Empty)));
                        if (_style.ShowCode)
                        {
                            builder.AppendLine($"    Frontend calls ({callers.Count}){await FrontendFolderAsync(cancellationToken).ConfigureAwait(false)}:");
                            foreach (var caller in callers.OrderBy(static c => c.Fqn, StringComparer.Ordinal))
                            {
                                builder.AppendLine($"      {CallSiteRow(caller, inferredLinks.GetValueOrDefault(caller.Id), resolver)}");
                            }

                            continue;
                        }

                        builder.AppendLine($"    Called from the frontend by: {callerList}");
                    }
                }
            }
        }

        if (listedFrontendCallers)
        {
            await AppendStoredLinksStalenessNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Names the endpoint registrations the graph does not hold, with the place and the reason, so that an answer
    /// that finds no endpoint is not read as "there is none". Those of one file with the same reason are one line:
    /// a helper that cannot be followed hides a whole feature behind a few of them.
    /// </summary>
    private async Task AppendUnresolvedRegistrationsAsync(StringBuilder builder, CancellationToken cancellationToken, string consequence = "are not listed")
    {
        var unresolved = await _store.GetDisclosuresAsync(DisclosureKinds.UnresolvedEndpoint, cancellationToken).ConfigureAwait(false);
        if (unresolved.Count == 0)
        {
            return;
        }

        builder.AppendLine($"note: {unresolved.Count} registration(s) could not be resolved statically and {consequence}:");
        var resolver = new LineResolver();
        var groups = unresolved
            .GroupBy(static d => (d.FilePath, d.Detail))
            .Select(static g => (g.Key.FilePath, g.Key.Detail, First: g.Min(static d => d.SpanStart), Count: g.Count()))
            .OrderByDescending(static g => g.Count)
            .ThenBy(static g => g.FilePath, StringComparer.Ordinal)
            .ThenBy(static g => g.First)
            .ToList();
        foreach (var (file, detail, first, count) in groups.Take(UnresolvedRegistrationCap))
        {
            string more = count > 1 ? $" (+{count - 1} more in this file)" : string.Empty;
            builder.AppendLine($"  {file}:{resolver.LineOf(file, first)}{more} — {detail}");
        }

        if (groups.Count > UnresolvedRegistrationCap)
        {
            builder.AppendLine($"  ...and {groups.Skip(UnresolvedRegistrationCap).Sum(static g => g.Count)} more — 'slnmap analyze --verbose' prints each with its location and reason.");
        }
    }

    private const int UnresolvedRegistrationCap = 5;

    private async Task AppendUnresolvedNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        await AppendUnresolvedRegistrationsAsync(builder, cancellationToken).ConfigureAwait(false);
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (meta.TryGetValue(MetaKeys.ConventionalControllers, out var conventionalRaw)
            && int.TryParse(conventionalRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int conventional)
            && conventional > 0)
        {
            builder.AppendLine($"note: {conventional} conventionally-routed controller(s) (no route attributes) are not modeled — a different routing system, not an extraction failure.");
        }

        if (meta.TryGetValue(MetaKeys.ControllersRouteAttributesUnresolved, out var unresolvedAttributesRaw)
            && int.TryParse(unresolvedAttributesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int unresolvedAttributes)
            && unresolvedAttributes > 0)
        {
            builder.AppendLine($"note: {unresolvedAttributes} controller(s) have route attributes whose types don't resolve (is the project restored?) — their routes can't be read, so their actions are not listed.");
        }

        if (meta.TryGetValue(MetaKeys.RazorPagesNotModeled, out var razorPagesRaw)
            && int.TryParse(razorPagesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int razorPages)
            && razorPages > 0)
        {
            builder.AppendLine($"note: {razorPages} Razor Page(s) (PageModel-derived) are not modeled — they route by file location, a different routing system, not an extraction failure.");
        }

        if (meta.TryGetValue(MetaKeys.ControllerLikeClassesUnrecognized, out var controllerLikeRaw)
            && int.TryParse(controllerLikeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int controllerLike)
            && controllerLike > 0)
        {
            builder.AppendLine($"note: {controllerLike} class(es) look like a controller but were not recognized as one — see 'slnmap analyze --verbose' for which, and why.");
        }

        await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Discloses every registered MVC model convention (v0.14.0,
    /// reports/gap-b-route-conventions-investigation.md): each can rewrite controller route
    /// templates at startup — a prefix injected, tokens slugified — so the templates this tool
    /// reports, and anything matched against them, may not be what the app actually serves.
    /// Read from the disclosures table, so it names each convention and where it is registered.
    /// </summary>
    private async Task AppendRouteConventionNoteAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        var conventions = await _store.GetDisclosuresAsync(DisclosureKinds.RouteConvention, cancellationToken).ConfigureAwait(false);
        if (conventions.Count == 0)
        {
            return;
        }

        builder.AppendLine(
            $"note: {conventions.Count} route convention(s) can rewrite controller routes at startup, invisibly to static "
            + "analysis — routes here are as declared in source and may differ from what the app serves:");
        var resolver = new LineResolver();
        foreach (var convention in conventions.Take(RouteConventionNoteCap))
        {
            string effect = convention.Detail.StartsWith(CrossStackLinker.RouteTokenTransformerConvention, StringComparison.Ordinal)
                ? " — transforms [controller]/[action]/[area] token values (e.g. kebab-case: 'ChangePassword' served as 'change-password')"
                : string.Empty;
            builder.AppendLine($"  {convention.Detail} — {convention.FilePath}:{resolver.LineOf(convention.FilePath, convention.SpanStart)}{effect}");
        }

        if (conventions.Count > RouteConventionNoteCap)
        {
            builder.AppendLine($"  ...and {conventions.Count - RouteConventionNoteCap} more — 'slnmap analyze --verbose' lists them all.");
        }
    }

    private const int RouteConventionNoteCap = 5;

    /// <summary>Closest templates by shared trailing segment, so a near-miss query gets pointed somewhere real.</summary>
    private static List<SymbolNode> NearMisses(IReadOnlyList<SymbolNode> endpoints, string normalizedQuery)
    {
        string lastSegment = normalizedQuery.Split('/').LastOrDefault(s => s.Length > 0 && !RouteTemplate.IsHole(s)) ?? string.Empty;
        if (lastSegment.Length == 0)
        {
            return [];
        }

        return endpoints
            .Where(e => RouteTemplate.Normalize(e.Name).Contains(lastSegment, StringComparison.Ordinal))
            .OrderBy(e => e.Name.Length)
            .ThenBy(e => e.Fqn, StringComparer.Ordinal)
            .Take(SuggestionCap)
            .ToList();
    }
}
