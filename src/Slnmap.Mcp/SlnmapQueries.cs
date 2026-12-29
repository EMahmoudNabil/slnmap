using System.Text.RegularExpressions;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The read-only query operations behind the MCP tools, returning compact, capped, counts-first text.
/// Kept separate from the tool attributes so it can be unit-tested directly against a graph store.
/// Inputs are fully qualified names (never node ids); unresolved FQNs yield "did you mean" suggestions.
/// </summary>
public sealed partial class SlnmapQueries
{
    private const int FindLimit = 20;
    // A kind filter already narrows the result set at the source (see FindSymbolAsync) — unlike an
    // unfiltered substring search, it can't blow up to thousands of matches, so it earns a bigger
    // page. Fixes the common "20+ matches, showing first 20" on e.g.
    // find_symbol(query: "MyApp.Application.", kind: "Namespace") on a solution with more than 20
    // real namespaces under that prefix.
    private const int FindLimitWithKind = 50;
    private const int DependencyCap = 50;
    private const int ImpactListCap = 100;
    private const int ImpactTraversalCap = 10_000;
    private const int TraversalStarts = 5_000; // each is a parameter of the query, and SQLite takes 32,766
    private const int ImpactDepth = 5;
    private const int FrontendImpactDepth = 30; // a shared component is often 8-11 renders away from its page
    private const int ImpactCallsFollowed = 100;
    private const int MaxIndirectRounds = 4;
    private const int IndirectExpansionCap = 2_000;
    private const int RequestSenderDepth = 3; // request <- endpoint method <- Endpoint <- FrontendCallSite
    private const int UsageCap = 50;
    private const int ContractListCap = 5;
    private const int SuggestionCap = 5;
    private const int NamespaceListCap = 15;
    private const int ProjectDependencyCap = 40;

    // HandledBy: an endpoint "uses" its handler, so find_usages(handler) surfaces its endpoints.
    // Inherits/Implements: a type naming the symbol in its base list uses it there (tagged as such).
    private static readonly RelationshipKind[] UsageKinds =
    [
        RelationshipKind.Calls, RelationshipKind.References, RelationshipKind.HandledBy, RelationshipKind.CallsEndpoint,
        RelationshipKind.Inherits, RelationshipKind.Implements,
        // Frontend structure: a module that imports/re-exports a module, a component that renders
        // a component, a component or hook that calls a hook (tagged in the row, like [inherits]).
        RelationshipKind.Imports, RelationshipKind.ReExports, RelationshipKind.Renders, RelationshipKind.UsesHook,
        // Any other mention of a frontend declaration. Writes has no place here: every write is a reference too.
        RelationshipKind.Uses, RelationshipKind.UsesMember,
    ];

    /// <summary>Nodes of the frontend producer: they belong to no C# project, so impact_analysis groups them apart.</summary>
    internal static bool IsFrontendKind(NodeKind kind) =>
        kind is NodeKind.FrontendCallSite or NodeKind.FrontendModule or NodeKind.FrontendComponent or NodeKind.FrontendHook
            or NodeKind.FrontendFunction or NodeKind.FrontendType or NodeKind.FrontendValue;

    private static string? FrontendUsageTag(RelationshipKind kind) => kind switch
    {
        RelationshipKind.Imports => " [imports]",
        RelationshipKind.ReExports => " [re-exports]",
        RelationshipKind.Renders => " [renders]",
        RelationshipKind.UsesHook => " [uses-hook]",
        _ => null,
    };

    private readonly IGraphStore _store;
    private readonly AnswerStyle _style;

    public SlnmapQueries(IGraphStore store, AnswerStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _style = style ?? AnswerStyle.Full;
    }

    /// <param name="offset">
    /// Where in the full match list this page starts — the same paging as get_dependencies. A page
    /// is <see cref="FindLimit"/> matches (<see cref="FindLimitWithKind"/> with a kind filter), the
    /// header carries the exact total, and the output names the offset of the next page.
    /// </param>
    public async Task<string> FindSymbolAsync(string query, string? kind, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return ToolFailure.MissingParameter(
                "query",
                ToolParameters.Of(nameof(SlnmapTools.FindSymbol)),
                "Provide a search string in 'query' — matched case-insensitively against symbol name and fully qualified name, e.g. {\"query\": \"IShape\"}.");
        }

        NodeKind? kindFilter = null;
        if (!string.IsNullOrWhiteSpace(kind))
        {
            if (!Enum.TryParse(kind, ignoreCase: true, out NodeKind parsed))
            {
                return ToolFailure.InvalidParameter(
                    "kind",
                    ToolParameters.Of(nameof(SlnmapTools.FindSymbol)),
                    $"Unknown kind '{kind}'. Valid kinds: {string.Join(", ", Enum.GetNames<NodeKind>())}.");
            }

            kindFilter = parsed;
        }

        offset = Math.Max(offset, 0);
        int pageSize = kindFilter is null ? FindLimit : FindLimitWithKind;
        int total;
        List<SymbolNode> page;
        string[] words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1)
        {
            var all = await NodesWithWordsAsync(words, kindFilter, cancellationToken).ConfigureAwait(false);
            total = all.Count;
            page = all.Skip(offset).Take(pageSize).ToList();
        }
        else if (kindFilter is null)
        {
            // Counted in the store (not by loading every match), so a one-letter query on a large
            // graph still reports its exact total cheaply.
            string pattern = $"%{query}%";
            total = await _store.CountNodesAsync(pattern, cancellationToken).ConfigureAwait(false);
            page = total > offset
                ? (await _store.FindNodesAsync(pattern, pageSize, offset, cancellationToken).ConfigureAwait(false)).ToList()
                : [];
        }
        else
        {
            // Filter by kind at the source (not after a capped page), so a common substring paired
            // with a rare kind can't push valid matches past the limit. Same order as the store's
            // FindNodesAsync, id last, so pages are stable.
            var ofKind = await _store.GetNodesByKindAsync(kindFilter.Value, cancellationToken).ConfigureAwait(false);
            var all = ofKind
                .Where(n => n.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || n.Fqn.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(n => n.Fqn.Length)
                .ThenBy(n => n.Fqn, StringComparer.Ordinal)
                .ThenBy(n => n.Id, StringComparer.Ordinal)
                .ToList();
            total = all.Count;
            page = all.Skip(offset).Take(pageSize).ToList();
        }

        if (total == 0 && await PlaceOfAsync(query, cancellationToken).ConfigureAwait(false) is { Files: [var file] } place)
        {
            var declared = await DeclaredInAsync(file, cancellationToken).ConfigureAwait(false);
            var all = (place.Line is { } line ? new[] { AtLine(declared, file, line) }.OfType<SymbolNode>() : declared)
                .Where(n => kindFilter is null || n.Kind == kindFilter).ToList();
            total = all.Count;
            page = all.Skip(offset).Take(pageSize).ToList();
        }

        if (total == 0)
        {
            string kindNote = kindFilter is null ? string.Empty : $" of kind {kindFilter}";
            return $"No symbols match '{query}'{kindNote}. Try a shorter substring (matching is case-insensitive over names and FQNs){(kindFilter is null ? "" : ", or drop the kind filter")}.";
        }

        bool paged = offset > 0 || total > pageSize;
        string pageNote = paged && page.Count > 0
            ? $" (showing {offset + 1}-{offset + page.Count} of {total})"
            : string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine($"{total} match(es) for '{query}'{pageNote}:");
        if (page.Count == 0)
        {
            int lastPageStart = (total - 1) / pageSize * pageSize;
            builder.AppendLine($"  offset {offset} is past the end: {total} match(es) in total; the last page starts at offset {lastPageStart}.");
        }

        foreach (var node in page)
        {
            builder.AppendLine(FormatNodeLine(node));
        }

        int remaining = total - offset - page.Count;
        if (page.Count > 0 && remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page, or refine your query.");
        }

        return builder.ToString().TrimEnd();
    }

    /// <param name="offset">
    /// v0.16.0: where in the full list this page starts. The list is capped at <see cref="DependencyCap"/>
    /// per call; the output names the offset of the next page, so a caller walks a large result
    /// instead of reading "...truncated".
    /// </param>
    public async Task<string> GetDependenciesAsync(string fqn, string direction, int depth, int offset = 0, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        if (!TryParseDirection(direction, out var edgeDirection))
        {
            return ToolFailure.InvalidParameter(
                "direction",
                ToolParameters.Of(nameof(SlnmapTools.GetDependencies)),
                "direction must be 'incoming' (who depends on this) or 'outgoing' (what this depends on).");
        }

        depth = Math.Clamp(depth, 1, 3);
        offset = Math.Max(offset, 0);
        var (node, resolution) = await ResolveOneAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (node is null)
        {
            return resolution;
        }

        // A type depends on what its members depend on: its own edges alone (base list, attributes)
        // would answer "2 dependencies" for a class whose methods call into twenty others.
        var own = new HashSet<string>(StringComparer.Ordinal) { node.Id };
        if (IsTypeKind(node.Kind))
        {
            own.UnionWith((await MembersOfAsync(node.Id, cancellationToken).ConfigureAwait(false)).Select(static m => m.Id));
        }

        string Other(RelationshipEdge edge) => edgeDirection == EdgeDirection.Outgoing ? edge.TargetId : edge.SourceId;
        var directEdges = new List<RelationshipEdge>();
        foreach (string id in own)
        {
            directEdges.AddRange((await _store.GetEdgesAsync(id, edgeDirection, null, cancellationToken).ConfigureAwait(false))
                .Where(e => e.Kind != RelationshipKind.Contains && (e.SourceId == e.TargetId || !own.Contains(Other(e)))));
        }

        directEdges = [.. directEdges.DistinctBy(e => (e.Kind, Other(e)))];
        var neighborIds = directEdges.Select(Other).Distinct(StringComparer.Ordinal);
        var nodesById = (await _store.GetNodesByIdsAsync(neighborIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(n => n.Id, StringComparer.Ordinal);

        // Everything the tool could list, in display order — direct edges grouped by kind, then
        // the transitive reach — so a page is a plain slice of it. Each item carries its group's
        // header (with the group's full count), so a page that starts mid-group still says how
        // big that group is. Within a group the order is by FQN: the store returns edges in no
        // promised order, and pages are only meaningful over a stable one.
        var items = new List<(string Group, string Line)>();
        foreach (var group in directEdges.GroupBy(e => e.Kind).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal))
        {
            string header = $"  {group.Key} ({group.Count()}):";
            var labels = group
                .Select(edge =>
                {
                    string id = Other(edge);
                    return nodesById.TryGetValue(id, out var n) ? $"[{n.Kind}] {n.Fqn}" : id;
                })
                .OrderBy(static label => label, StringComparer.Ordinal);
            foreach (string label in labels)
            {
                items.Add((header, $"    {label}"));
            }
        }

        if (depth > 1)
        {
            var walked = await _store.TraverseAsync(own, edgeDirection, depth, ImpactTraversalCap, cancellationToken).ConfigureAwait(false);
            var transitive = walked
                .Where(r => r.Depth >= 2)
                .OrderBy(static r => r.Depth)
                .ThenBy(static r => r.Node.Fqn, StringComparer.Ordinal)
                .ToList();
            string header = $"  Transitive (depth 2-{depth}): {transitive.Count}{(walked.Count >= ImpactTraversalCap ? "+ (walk capped)" : string.Empty)}";
            foreach (var reached in transitive)
            {
                items.Add((header, $"    [{reached.Node.Kind}] {reached.Node.Fqn} @depth {reached.Depth}"));
            }
        }

        var page = items.Skip(offset).Take(DependencyCap).ToList();
        bool paged = offset > 0 || items.Count > DependencyCap;
        string pageNote = paged && page.Count > 0
            ? $" (showing {offset + 1}-{offset + page.Count} of {items.Count})"
            : string.Empty;

        string directionWord = edgeDirection == EdgeDirection.Outgoing ? "outgoing (depends on)" : "incoming (depended on by)";
        var builder = new StringBuilder();
        builder.AppendLine($"{resolution}Dependencies of {node.Kind} {node.Fqn} — {directionWord}, depth {depth}{(own.Count > 1 ? $", including its {own.Count - 1} member(s)" : string.Empty)}{pageNote}:");

        if (directEdges.Count == 0)
        {
            // For outgoing, an empty result usually means the only calls are into external packages,
            // which are not tracked — say so rather than a bare "(none)" that reads as a miss. For
            // incoming, it simply means nothing in the solution depends on this symbol.
            builder.AppendLine(edgeDirection == EdgeDirection.Outgoing
                ? "  No dependencies within this solution. Calls into external packages aren't tracked."
                : "  Nothing else in this solution depends on this symbol.");
        }
        else if (page.Count == 0)
        {
            int lastPageStart = (items.Count - 1) / DependencyCap * DependencyCap;
            builder.AppendLine($"  offset {offset} is past the end: {items.Count} item(s) in total; the last page starts at offset {lastPageStart}.");
        }

        string? currentGroup = null;
        foreach (var (group, line) in page)
        {
            if (!string.Equals(group, currentGroup, StringComparison.Ordinal))
            {
                builder.AppendLine(group);
                currentGroup = group;
            }

            builder.AppendLine(line);
        }

        int remaining = items.Count - offset - page.Count;
        if (page.Count > 0 && remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page.");
        }

        return builder.ToString().TrimEnd();
    }

    public Task<string> ImpactAnalysisAsync(string fqn, CancellationToken cancellationToken = default) =>
        ImpactAnalysisAsync(fqn, offset: 0, cancellationToken);

    /// <param name="offset">
    /// Where in the dependent list this page starts, <see cref="ImpactListCap"/> per call, nearest
    /// first. The totals, endpoints and route pages come with the first page only.
    /// </param>
    public async Task<string> ImpactAnalysisAsync(string fqn, int offset, CancellationToken cancellationToken = default)
    {
        offset = Math.Max(offset, 0);
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        var resolved = await ResolveNameAsync(fqn, cancellationToken).ConfigureAwait(false);
        var (matches, notFound) = resolved;
        if (notFound is not null)
        {
            return await PerOverloadAsync(resolved, offset, name => ImpactAnalysisAsync(name, 0, cancellationToken)).ConfigureAwait(false) ?? notFound;
        }

        // Seeds are the nodes we traverse dependents from. `changing` is the API surface actually
        // being modified (it is the change, not something impacted by it) and is removed at the end.
        var seeds = matches.ToDictionary(n => n.Id, n => n, StringComparer.Ordinal);
        var changing = new HashSet<string>(matches.Select(m => m.Id), StringComparer.Ordinal);
        int impactDepth = matches.All(m => IsFrontendKind(m.Kind) && m.Kind != NodeKind.FrontendModule) ? FrontendImpactDepth : ImpactDepth;
        var implementers = new List<SymbolNode>();
        var contracts = new List<BaseMember>();
        foreach (var target in matches)
        {
            if (target.Kind is NodeKind.Class or NodeKind.Record or NodeKind.Struct)
            {
                // Callers name a type's members, or hold the interface it implements, far more often
                // than they name the type: an injected service would otherwise reach nothing.
                foreach (var member in await MembersOfAsync(target.Id, cancellationToken).ConfigureAwait(false))
                {
                    seeds[member.Id] = member;
                    changing.Add(member.Id);

                    // The members of a nested type are here too; those look up their own type.
                    bool own = member.Fqn.StartsWith($"{target.Fqn}.{member.Name}", StringComparison.Ordinal);
                    contracts.AddRange(await SeedImplementedMembersAsync(member, seeds, cancellationToken, own ? target : null).ConfigureAwait(false));
                }
            }
            else if (target.Kind == NodeKind.Interface)
            {
                await ExpandInterfaceTypeAsync(target, seeds, changing, implementers, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // An interface member: its concrete implementations/overrides also break on a change.
                await ExpandInterfaceMembersAsync(target, seeds, implementers, cancellationToken).ConfigureAwait(false);
                contracts.AddRange(await SeedImplementedMembersAsync(target, seeds, cancellationToken).ConfigureAwait(false));
            }
        }

        // One walk from all seeds: shortest depth from any of them, and a type with a hundred members
        // costs one query, not a hundred.
        var walked = await _store.TraverseAsync(seeds.Keys.ToList(), EdgeDirection.Incoming, impactDepth, ImpactTraversalCap, cancellationToken).ConfigureAwait(false);
        bool capped = walked.Count >= ImpactTraversalCap; // totals below are then a lower bound
        var impacted = walked.ToDictionary(static r => r.Node.Id, StringComparer.Ordinal);

        // The implementing members themselves are impacted (they must change with the interface).
        foreach (var member in implementers)
        {
            impacted.TryAdd(member.Id, new ReachableNode(member, 1));
        }

        // A mediator handler is called through its request type, never directly: continue from the request.
        // The same holds for a class member reached on the way whose callers hold its interface. Each hop can
        // expose the next one, so repeat until nothing new appears (bounded: a huge blast radius needs no more).
        int viaRequests = 0;
        var checkedForRequests = new HashSet<string>(StringComparer.Ordinal);
        var checkedForContracts = new HashSet<string>(StringComparer.Ordinal);
        var writtenSince = new WrittenPath();
        for (int round = 0; round < MaxIndirectRounds && impacted.Count <= IndirectExpansionCap; round++)
        {
            int before = impacted.Count;
            await FollowWrittenLinesAsync(matches, seeds.Values, impacted, changing, impactDepth, writtenSince, cancellationToken).ConfigureAwait(false);
            viaRequests += await FollowMediatorRequestsAsync(matches, impacted, checkedForRequests, cancellationToken).ConfigureAwait(false);
            await FollowImplementedMembersAsync(impacted, changing, checkedForContracts, cancellationToken).ConfigureAwait(false);
            if (impacted.Count == before)
            {
                break;
            }
        }

        // The depth of the C# side ends about where the frontend begins: go on from the calls to the pages.
        var calls = impacted.Values.Where(static r => r.Node.Kind == NodeKind.FrontendCallSite).ToDictionary(static r => r.Node.Id, static r => r.Depth, StringComparer.Ordinal);
        if (calls.Count is > 0 and <= ImpactCallsFollowed && impacted.Count <= IndirectExpansionCap)
        {
            int nearest = calls.Values.Min();
            foreach (var reached in await _store.TraverseAsync(calls.Keys, EdgeDirection.Incoming, FrontendImpactDepth, ImpactTraversalCap, cancellationToken).ConfigureAwait(false))
            {
                impacted.TryAdd(reached.Node.Id, reached with { Depth = nearest + reached.Depth });
            }
        }

        // The symbols under change (the interface and its own members) are not their own dependents.
        foreach (var id in changing)
        {
            impacted.Remove(id);
        }

        string targetLabel = matches.Count == 1
            ? $"{matches[0].Kind} {matches[0].Fqn}"
            : $"{matches.Count} symbols named {fqn}";
        if (impacted.Count == 0)
        {
            var alone = new StringBuilder().AppendLine($"Impact of changing {targetLabel}: nothing else in the graph depends on it.");
            AppendWrittenPath(alone, writtenSince);
            return (alone
                + await ConventionMappingSectionAsync(matches, cancellationToken).ConfigureAwait(false)).TrimEnd();
        }

        var all = impacted.Values.OrderBy(r => r.Depth).ThenBy(r => r.Node.Fqn, StringComparer.Ordinal).ToList();
        var attributor = ProjectAttributor.From(await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));

        var builder = new StringBuilder();
        string countSuffix = capped ? "+ (traversal capped; totals are a lower bound)" : string.Empty;
        builder.AppendLine($"Impact of changing {targetLabel}: {all.Count}{countSuffix} dependent symbol(s).");
        if (offset > 0)
        {
            await (_style.ShowCode
                ? AppendImpactRowsAsync(builder, all, seeds.Keys, false, offset, cancellationToken)
                : AppendDependentsAsync(builder, all, offset, cancellationToken)).ConfigureAwait(false);
            return builder.ToString().TrimEnd();
        }

        if (implementers.Count > 0)
        {
            builder.AppendLine($"Includes {implementers.Count} interface implementation(s)/override(s).");
        }

        foreach (var contract in contracts.Take(ContractListCap))
        {
            builder.AppendLine($"Includes callers through the {(contract.OnInterface ? "interface member it implements" : "base member it overrides")}: {contract.Member.Fqn}");
        }

        if (contracts.Count > ContractListCap)
        {
            builder.AppendLine($"  ...and through {contracts.Count - ContractListCap} more interface/base member(s).");
        }

        AppendWrittenPath(builder, writtenSince);
        if (viaRequests > 0)
        {
            builder.AppendLine($"Continues through {viaRequests} mediator request type(s): handler -> request -> its senders (by the handler's IRequestHandler<TRequest> base).");
        }

        var inTests = _style.ShowCode ? await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false) : static _ => false;
        int atLimit = all.Count(r => r.Depth == impactDepth && !inTests(r.Node));
        if (atLimit > 0)
        {
            builder.AppendLine($"Stops at depth {impactDepth}: {atLimit} symbol(s) sit at the limit, so dependents further out may exist - run impact_analysis on one of them to go on.");
        }

        if (_style.ShowCode)
        {
            await AppendImpactRowsAsync(builder, all, seeds.Keys, atLimit > 0, offset, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            builder.AppendLine("By project:");
            foreach (var group in all
                .GroupBy(r => attributor.ProjectOf(r.Node.FilePath) ?? (IsFrontendKind(r.Node.Kind) ? "(frontend)" : "(unknown)"))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                builder.AppendLine($"  {group.Key}: {group.Count()}");
            }

            builder.AppendLine("By kind:");
            foreach (var group in all.GroupBy(r => r.Node.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.ToString(), StringComparer.Ordinal))
            {
                builder.AppendLine($"  {group.Key}: {group.Count()}");
            }

            // Endpoints are the far end of the chain, so a long list of nearer symbols (often tests) hides them.
            var endpoints = all.Where(r => r.Node.Kind == NodeKind.Endpoint).ToList();
            if (endpoints.Count > 0 && all.Count > ImpactListCap)
            {
                builder.AppendLine($"Endpoints reached ({endpoints.Count}): {string.Join(", ", endpoints.Take(ImpactListCap).Select(e => e.Node.Fqn))}");
            }

            // The same for the route pages of a Next.js app: what the user of a shared component wants to know.
            var pages = all.Where(r => r.Node.Kind == NodeKind.FrontendComponent)
                .Select(r => RoutePageOf(r.Node))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (pages.Count > 0)
            {
                builder.AppendLine($"Route pages reached ({pages.Count}):");
                foreach (string page in pages.Take(ImpactListCap))
                {
                    builder.AppendLine($"  {page}");
                }

                if (pages.Count > ImpactListCap)
                {
                    builder.AppendLine($"  ...and {pages.Count - ImpactListCap} more.");
                }
            }

            await AppendDependentsAsync(builder, all, offset, cancellationToken).ConfigureAwait(false);
        }

        // The cross-stack leg (handler -> endpoint -> frontend call sites) is only as accurate as
        // the endpoint's route template, which a registered route convention can rewrite.
        if (all.Any(r => r.Node.Kind is NodeKind.Endpoint or NodeKind.FrontendCallSite))
        {
            await AppendRouteConventionNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        }

        if (all.Any(r => r.Node.Kind == NodeKind.FrontendCallSite))
        {
            await AppendStoredLinksStalenessNoteAsync(builder, cancellationToken).ConfigureAwait(false);
        }

        builder.Append(await ConventionMappingSectionAsync(matches, cancellationToken).ConfigureAwait(false));
        return builder.ToString().TrimEnd();
    }

    public async Task<string> GetArchitectureOverviewAsync(CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);

        // Both read every edge, and neither needs the other.
        var counting = Task.Run(() => _store.GetStatisticsAsync(cancellationToken), cancellationToken);
        var (dependencies, _) = await CountProjectDependenciesAsync(cancellationToken).ConfigureAwait(false);
        var statistics = await counting.ConfigureAwait(false);
        var nodesByKind = statistics.NodesByKind;
        var edgesByKind = statistics.EdgesByKind;
        var projects = statistics.Projects.OrderBy(n => n, StringComparer.Ordinal).ToList();
        var namespaces = (await _store.GetNodesByKindAsync(NodeKind.Namespace, cancellationToken).ConfigureAwait(false))
            .OrderBy(n => n.Fqn.Length)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .Take(NamespaceListCap)
            .ToList();

        var builder = new StringBuilder();
        builder.AppendLine("Architecture overview");
        if (meta.TryGetValue(MetaKeys.SolutionPath, out var solutionPath))
        {
            builder.AppendLine($"Solution: {solutionPath}");
        }

        builder.AppendLine($"Totals: {statistics.NodeCount} nodes, {statistics.EdgeCount} edges across {projects.Count} project(s).");
        builder.AppendLine($"Projects ({projects.Count}): {string.Join(", ", projects)}");

        builder.AppendLine($"Project dependencies (derived from symbol references, up to {ProjectDependencyCap}):");
        var rankedDependencies = dependencies.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.From, StringComparer.Ordinal).ToList();
        if (rankedDependencies.Count == 0)
        {
            builder.AppendLine("  (none)");
        }
        else
        {
            foreach (var (pair, count) in rankedDependencies.Take(ProjectDependencyCap))
            {
                builder.AppendLine($"  {pair.From} -> {pair.To} ({count})");
            }
        }

        builder.AppendLine("Node kinds:");
        foreach (var (kind, count) in nodesByKind.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.ToString(), StringComparer.Ordinal))
        {
            builder.AppendLine($"  {kind}: {count}");
        }

        builder.AppendLine("Edge kinds:");
        foreach (var (kind, count) in edgesByKind.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.ToString(), StringComparer.Ordinal))
        {
            builder.AppendLine($"  {kind}: {count}");
        }

        builder.AppendLine($"Namespaces ({nodesByKind.GetValueOrDefault(NodeKind.Namespace)}, top-level first, up to {NamespaceListCap}):");
        foreach (var ns in namespaces)
        {
            builder.AppendLine($"  {ns.Fqn}");
        }

        return builder.ToString().TrimEnd();
    }

    public Task<string> FindUsagesAsync(string fqn, CancellationToken cancellationToken = default) =>
        FindUsagesAsync(fqn, includeImplementations: false, cancellationToken: cancellationToken);

    /// <param name="includeImplementations">
    /// v0.16.0, opt-in: also count usages of what implements or overrides the symbol — an
    /// interface's (or base class's) implementing types, or the matching member on each of them.
    /// "Who uses IShape" and "who uses IShape or anything that implements it" are different
    /// questions, so the default stays the first; a usage found only through an implementation
    /// says which one.
    /// </param>
    /// <param name="offset">
    /// Where in the full usage list this page starts — the same paging as get_dependencies:
    /// <see cref="UsageCap"/> per call, the output names the offset of the next page, so usage 51
    /// onwards is reachable instead of "...and N more". With or without implementations, the list
    /// is ordered by file, then FQN, then id, so pages never overlap or skip.
    /// </param>
    /// <param name="context">
    /// Lines of code to show around each usage, with the signature of the member it is in and the
    /// constants it names: what a review of every caller reads next. 0 shows the line alone.
    /// </param>
    public async Task<string> FindUsagesAsync(string fqn, bool includeImplementations, int offset = 0, int context = 0, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        offset = Math.Max(offset, 0);
        bool showCode = _style.ShowCode || context > 0;

        var resolved = await ResolveNameAsync(fqn, cancellationToken).ConfigureAwait(false);
        var (matches, notFound) = resolved;
        if (notFound is not null)
        {
            return await PerOverloadAsync(resolved, offset, name => FindUsagesAsync(name, includeImplementations, 0, context, cancellationToken)).ConfigureAwait(false) ?? notFound;
        }

        var implementations = new List<SymbolNode>();
        if (includeImplementations)
        {
            var seen = matches.Select(static m => m.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var target in matches)
            {
                foreach (var implementation in await ImplementationsOfAsync(target, cancellationToken).ConfigureAwait(false))
                {
                    if (seen.Add(implementation.Id))
                    {
                        implementations.Add(implementation);
                    }
                }
            }
        }

        // A caller that holds the interface (or the base class) refers to ITS member, so a service
        // method's own edges say "nobody": count those callers too, marked in the row.
        var known = matches.ToDictionary(static m => m.Id, StringComparer.Ordinal);
        var contracts = new List<BaseMember>();
        foreach (var target in matches)
        {
            contracts.AddRange(await SeedImplementedMembersAsync(target, known, cancellationToken).ConfigureAwait(false));
        }

        var contractTag = contracts.ToDictionary(static c => c.Member.Id, static c => c.OnInterface ? " [via interface]" : " [via base]", StringComparer.Ordinal);
        var viaContract = new Dictionary<string, string>(StringComparer.Ordinal);

        var userIds = new HashSet<string>(StringComparer.Ordinal);
        var directUsers = new HashSet<string>(StringComparer.Ordinal);
        var viaImplementation = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        // Schema v3: where each user first refers to the target — the line printed, instead of
        // the line the containing member starts on. A direct usage's location wins over one
        // reached only through an implementation (matches are walked first, so directUsers is
        // complete by then); an edge without one (older graph, synthesized edge) leaves the
        // member's own line as before. Schema v4: a reference that writes the name wins over one
        // that does not (var, new()), and a user none of whose references writes it is marked.
        var firstReference = new Dictionary<string, RelationshipEdge>(StringComparer.Ordinal);

        // A type that derives from or implements the symbol directly: the row says so.
        var baseOf = new Dictionary<string, RelationshipKind>(StringComparer.Ordinal);
        var frontendTag = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in matches.Concat(implementations).Concat(contracts.Select(static c => c.Member)))
        {
            bool isImplementation = !matches.Contains(target);
            foreach (var kind in UsageKinds)
            {
                foreach (var edge in await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false))
                {
                    userIds.Add(edge.SourceId);
                    if (FrontendUsageTag(kind) is { } tag)
                    {
                        frontendTag.TryAdd(edge.SourceId, tag);
                    }

                    if (!isImplementation && kind is RelationshipKind.Inherits or RelationshipKind.Implements)
                    {
                        baseOf[edge.SourceId] = kind;
                    }

                    if (!isImplementation || !directUsers.Contains(edge.SourceId))
                    {
                        firstReference[edge.SourceId] = firstReference.TryGetValue(edge.SourceId, out var kept)
                            ? RelationshipEdge.Merge(kept, edge)
                            : edge;
                    }

                    if (!isImplementation)
                    {
                        directUsers.Add(edge.SourceId);
                    }
                    else if (contractTag.TryGetValue(target.Id, out string? throughContract))
                    {
                        viaContract.TryAdd(edge.SourceId, throughContract);
                    }
                    else
                    {
                        if (!viaImplementation.TryGetValue(edge.SourceId, out var via))
                        {
                            via = new SortedSet<string>(StringComparer.Ordinal);
                            viaImplementation[edge.SourceId] = via;
                        }

                        via.Add(target.Fqn);
                    }
                }
            }
        }

        // An implementation is not a user of what it implements.
        foreach (var implementation in implementations)
        {
            userIds.Remove(implementation.Id);
        }

        string implementationsNote = includeImplementations
            ? implementations.Count > 0
                ? $"; including {implementations.Count} implementation(s): {string.Join(", ", implementations.Select(static i => i.Fqn).Take(5))}{(implementations.Count > 5 ? ", ..." : string.Empty)}"
                : "; no implementations found"
            : string.Empty;

        if (userIds.Count == 0)
        {
            return ($"No usages found for {matches[0].Fqn}{implementationsNote}.{await NoUsagesReasonAsync(matches[0], contracts, cancellationToken).ConfigureAwait(false)}\n"
                + await ConventionUsageSectionAsync(matches, cancellationToken).ConfigureAwait(false)).TrimEnd();
        }

        var users = await _store.GetNodesByIdsAsync(userIds, cancellationToken).ConfigureAwait(false);
        // id last: the store returns nodes in no promised order, and pages are only meaningful over
        // a total one.
        var ordered = users
            .OrderBy(n => n.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();
        var page = ordered.Skip(offset).Take(UsageCap).ToList();
        bool paged = offset > 0 || ordered.Count > UsageCap;
        string pageNote = paged && page.Count > 0
            ? $" (showing {offset + 1}-{offset + page.Count} of {ordered.Count})"
            : string.Empty;

        int throughContracts = ordered.Count(u => viaContract.ContainsKey(u.Id) && !directUsers.Contains(u.Id) && !viaImplementation.ContainsKey(u.Id));
        string contractsNote = throughContracts > 0
            ? $"; {throughContracts} through {string.Join(", ", contracts.Take(ContractListCap).Select(static c => c.Member.Fqn))}"
            : string.Empty;

        // Who changes a value matters more than who reads it: those rows come first, at the line that writes.
        var writes = await WritesToAsync(matches, cancellationToken).ConfigureAwait(false);
        var lineResolver = new LineResolver();

        string TagsOf(SymbolNode user)
        {
            string via = !directUsers.Contains(user.Id) && viaImplementation.TryGetValue(user.Id, out var through)
                ? $" via {string.Join(", ", through)}"
                : !directUsers.Contains(user.Id) ? viaContract.GetValueOrDefault(user.Id, string.Empty) : string.Empty;
            string baseTag = baseOf.TryGetValue(user.Id, out var baseKind)
                ? baseKind == RelationshipKind.Inherits ? " [inherits]" : " [implements]"
                : frontendTag.GetValueOrDefault(user.Id, string.Empty);
            string writeTag = writes.TryGetValue(user.Id, out var write) ? $" [writes]{ReadsNote(write, firstReference.GetValueOrDefault(user.Id), lineResolver)}" : string.Empty;
            return (firstReference.GetValueOrDefault(user.Id) is { IsImplicit: true } ? " [implicit]" : string.Empty) + baseTag + writeTag + via;
        }

        var builder = new StringBuilder();
        if (showCode)
        {
            var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
            int writers = writes.Count == 0 ? 0 : ordered.Count(u => writes.ContainsKey(u.Id) && !isTest(u));
            string writesNote = writers > 0 ? $"; {writers} outside tests change it and come first [writes]" : string.Empty;
            builder.AppendLine($"{ordered.Count} usage(s) of {matches[0].Fqn}{implementationsNote}{contractsNote}{writesNote}; one row per member, with every line that uses it and the code of the first:");
            var rows = ordered.OrderBy(u => writes.ContainsKey(u.Id) ? 0 : 1)
                .Select(u => new UsageRow(u, writes.GetValueOrDefault(u.Id) ?? firstReference.GetValueOrDefault(u.Id), TagsOf(u)));
            await AppendUsageRowsAsync(builder, [.. rows], offset, context, cancellationToken).ConfigureAwait(false);
            page = [];
        }
        else
        {
            builder.AppendLine($"{ordered.Count} usage(s) of {matches[0].Fqn} (by containing member, up to {UsageCap}{implementationsNote}{contractsNote}){pageNote}:");
        }

        if (page.Count == 0 && !showCode)
        {
            int lastPageStart = (ordered.Count - 1) / UsageCap * UsageCap;
            builder.AppendLine($"  offset {offset} is past the end: {ordered.Count} usage(s) in total; the last page starts at offset {lastPageStart}.");
        }

        bool anyImplicit = false;
        foreach (var user in page)
        {
            firstReference.TryGetValue(user.Id, out var first);
            string location = first?.Location is { } reference
                ? $"{reference.FilePath}:{LinesOf(first, lineResolver)}"
                : user.FilePath is { } file
                    ? $"{file}:{lineResolver.LineOf(file, user.Span?.Start ?? 0)}"
                    : "(no source location)";
            anyImplicit |= first is { IsImplicit: true };
            builder.AppendLine($"  [{user.Kind}] {user.Fqn} — {location}{TagsOf(user)}");
        }

        int remaining = ordered.Count - offset - page.Count;
        if (page.Count > 0 && remaining > 0)
        {
            builder.AppendLine($"  ...{remaining} more; pass offset={offset + page.Count} for the next page.");
        }

        // The legend follows the list and its paging footer, and only on a page that shows the tag.
        if (anyImplicit)
        {
            builder.AppendLine("[implicit] = the member never writes the name (var, a target-typed new(), an argument at its position); the line is where it reaches it.");
        }

        if (throughContracts > 0 && offset == 0)
        {
            int others = 0;
            foreach (var contract in contracts)
            {
                others = Math.Max(others, (await ImplementationsOfAsync(contract.Member, cancellationToken).ConfigureAwait(false)).Count - matches.Count);
            }

            builder.AppendLine("[via interface]/[via base] = the caller names the interface or base member this one implements or overrides"
                + (others > 0 ? $"; {others} other type(s) do too, so such a call may reach one of them." : "."));
        }

        // The inferred section is about the symbol, not about one page of its usages: it comes once,
        // with the first page, after the list and its paging footer — never repeated on every page.
        if (offset == 0)
        {
            builder.Append(await ConventionUsageSectionAsync(matches, cancellationToken).ConfigureAwait(false));
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// What implements or overrides <paramref name="target"/>: for an interface or class, the types
    /// that implement or derive from it (transitively); for a member of one, the matching member on
    /// each of those types. Empty for anything else.
    /// </summary>
    private async Task<IReadOnlyList<SymbolNode>> ImplementationsOfAsync(SymbolNode target, CancellationToken cancellationToken)
    {
        if (target.Kind is NodeKind.Interface or NodeKind.Class)
        {
            return await ClosureAsync(target.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false);
        }

        if (target.Kind is not (NodeKind.Method or NodeKind.Property or NodeKind.Event or NodeKind.Field))
        {
            return [];
        }

        var containerEdges = await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
        var containers = await _store.GetNodesByIdsAsync(containerEdges.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false);
        var owner = containers.FirstOrDefault(static c => c.Kind is NodeKind.Interface or NodeKind.Class);
        if (owner is null || !target.Fqn.StartsWith(owner.Fqn, StringComparison.Ordinal))
        {
            return [];
        }

        string memberSuffix = target.Fqn[owner.Fqn.Length..]; // e.g. ".Area()"
        var result = new List<SymbolNode>();
        foreach (var type in await ClosureAsync(owner.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
        {
            var candidates = await _store.GetNodesByFqnAsync(type.Fqn + memberSuffix, cancellationToken).ConfigureAwait(false);
            result.AddRange(candidates.Where(m => m.Kind == target.Kind));
        }

        return result;
    }

    /// <summary>
    /// Expands an interface type for impact analysis: its own members are seeded (so their callers —
    /// often in other files — are counted) and marked as part of the change; the implementing/derived
    /// types and the matching members on them are added as impacted implementers.
    /// </summary>
    private async Task ExpandInterfaceTypeAsync(
        SymbolNode iface,
        Dictionary<string, SymbolNode> seeds,
        HashSet<string> changing,
        List<SymbolNode> implementers,
        CancellationToken cancellationToken)
    {
        var memberEdges = await _store.GetEdgesAsync(iface.Id, EdgeDirection.Outgoing, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
        var members = await _store.GetNodesByIdsAsync(memberEdges.Select(e => e.TargetId), cancellationToken).ConfigureAwait(false);
        foreach (var member in members)
        {
            seeds[member.Id] = member;
            changing.Add(member.Id);
            await ExpandInterfaceMembersAsync(member, seeds, implementers, cancellationToken).ConfigureAwait(false);
        }

        foreach (var implementerType in await ClosureAsync(iface.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
        {
            if (seeds.TryAdd(implementerType.Id, implementerType))
            {
                implementers.Add(implementerType);
            }
        }
    }

    /// <summary>
    /// If <paramref name="target"/> is a member declared on an interface, finds the matching member on
    /// every implementing/derived type and adds it to <paramref name="seeds"/> and <paramref name="implementers"/>.
    /// </summary>
    private async Task ExpandInterfaceMembersAsync(
        SymbolNode target,
        Dictionary<string, SymbolNode> seeds,
        List<SymbolNode> implementers,
        CancellationToken cancellationToken)
    {
        if (target.Kind is not (NodeKind.Method or NodeKind.Property or NodeKind.Event or NodeKind.Field))
        {
            return;
        }

        var containerEdges = await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
        var containers = await _store.GetNodesByIdsAsync(containerEdges.Select(e => e.SourceId), cancellationToken).ConfigureAwait(false);
        var iface = containers.FirstOrDefault(c => c.Kind == NodeKind.Interface);
        if (iface is null || !target.Fqn.StartsWith(iface.Fqn, StringComparison.Ordinal))
        {
            return;
        }

        string memberSuffix = target.Fqn[iface.Fqn.Length..]; // e.g. ".Area()"
        foreach (var implementerType in await ClosureAsync(iface.Id, [RelationshipKind.Implements, RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false))
        {
            var candidates = await _store.GetNodesByFqnAsync(implementerType.Fqn + memberSuffix, cancellationToken).ConfigureAwait(false);
            foreach (var member in candidates.Where(m => m.Kind == target.Kind))
            {
                if (seeds.TryAdd(member.Id, member))
                {
                    implementers.Add(member);
                }
            }
        }
    }

    /// <summary>
    /// If <paramref name="target"/> is a member of a class/record/struct, seeds the interface member(s) it
    /// implements and the base-class member(s) it overrides: callers hold the interface or the base, so
    /// their edges point there. Returns those members. <paramref name="type"/> is what declares it, when known.
    /// </summary>
    private async Task<IReadOnlyList<BaseMember>> SeedImplementedMembersAsync(
        SymbolNode target,
        Dictionary<string, SymbolNode> seeds,
        CancellationToken cancellationToken,
        SymbolNode? type = null)
    {
        if (target.Kind is not (NodeKind.Method or NodeKind.Property or NodeKind.Event))
        {
            return [];
        }

        if (type is null)
        {
            var containerEdges = await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
            var containers = await _store.GetNodesByIdsAsync(containerEdges.Select(e => e.SourceId), cancellationToken).ConfigureAwait(false);
            type = containers.FirstOrDefault(c => c.Kind is NodeKind.Class or NodeKind.Record or NodeKind.Struct);
        }

        if (type is null || !target.Fqn.StartsWith(type.Fqn, StringComparison.Ordinal))
        {
            return [];
        }

        string memberSuffix = target.Fqn[type.Fqn.Length..];
        bool overrides = target.MemberFlags is { } flags && flags.Contains("override", StringComparison.Ordinal);
        var found = new List<BaseMember>();
        foreach (var baseType in await BaseTypesOfAsync(type.Id, cancellationToken).ConfigureAwait(false))
        {
            bool onInterface = baseType.Kind == NodeKind.Interface;
            if (!onInterface && !overrides)
            {
                continue; // a base-class member of the same signature it does not override is only hidden
            }

            if (await SameMemberOnAsync(baseType, target, memberSuffix, cancellationToken).ConfigureAwait(false) is { } member
                && seeds.TryAdd(member.Id, member))
            {
                found.Add(new BaseMember(member, onInterface));
            }
        }

        return found;
    }

    /// <summary>
    /// Every type in this graph that a type implements or derives from, at any distance. Remembered for
    /// the length of this query (one instance answers one call): a type's members all ask for the same.
    /// </summary>
    private async Task<IReadOnlyList<SymbolNode>> BaseTypesOfAsync(string typeId, CancellationToken cancellationToken)
    {
        if (_baseTypes.TryGetValue(typeId, out var known))
        {
            return known;
        }

        var found = new List<SymbolNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { typeId };
        var queue = new Queue<string>(seen);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            foreach (var kind in new[] { RelationshipKind.Implements, RelationshipKind.Inherits })
            {
                var edges = await _store.GetEdgesAsync(current, EdgeDirection.Outgoing, kind, cancellationToken).ConfigureAwait(false);
                foreach (var baseType in await _store.GetNodesByIdsAsync(edges.Select(e => e.TargetId), cancellationToken).ConfigureAwait(false))
                {
                    if (seen.Add(baseType.Id))
                    {
                        queue.Enqueue(baseType.Id);
                        found.Add(baseType);
                    }
                }
            }
        }

        _baseTypes[typeId] = found;
        return found;
    }

    private readonly Dictionary<string, IReadOnlyList<SymbolNode>> _baseTypes = new(StringComparer.Ordinal);

    /// <summary>An interface member another member implements, or a base-class member it overrides.</summary>
    private sealed record BaseMember(SymbolNode Member, bool OnInterface);

    /// <summary>
    /// The member of <paramref name="baseType"/> that <paramref name="target"/> implements or overrides:
    /// the one with the same signature, looked up by id. On a generic base the signature is written with
    /// the type parameter (<c>IRepo&lt;T&gt;.Get(T)</c>), so there the only member of the same name, kind
    /// and parameter count is taken; none when that is not unique.
    /// </summary>
    private async Task<SymbolNode?> SameMemberOnAsync(SymbolNode baseType, SymbolNode target, string memberSuffix, CancellationToken cancellationToken)
    {
        string memberId = SymbolNode.CreateId(target.Kind, baseType.Fqn + memberSuffix);
        if ((await _store.GetNodesByIdsAsync([memberId], cancellationToken).ConfigureAwait(false)) is [var same, ..])
        {
            return same;
        }

        if (!baseType.Fqn.EndsWith('>'))
        {
            return null;
        }

        var candidates = (await MembersOfAsync(baseType.Id, cancellationToken).ConfigureAwait(false))
            .Where(m => m.Kind == target.Kind
                && string.Equals(m.Name, target.Name, StringComparison.Ordinal)
                && ParameterCount(m.Fqn) == ParameterCount(target.Fqn))
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>How many parameters an FQN's parameter list has; -1 when it has no list.</summary>
    private static int ParameterCount(string fqn)
    {
        int open = fqn.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return -1;
        }

        int depth = 0, commas = 0;
        bool any = false;
        foreach (char c in fqn.AsSpan(open + 1, Math.Max(0, fqn.Length - open - 2)))
        {
            any = true;
            depth += c is '<' or '(' or '[' ? 1 : c is '>' or ')' or ']' ? -1 : 0;
            commas += c == ',' && depth == 0 ? 1 : 0;
        }

        return any ? commas + 1 : 0;
    }

    private static bool IsTypeKind(NodeKind kind) =>
        kind is NodeKind.Class or NodeKind.Interface or NodeKind.Struct or NodeKind.Record or NodeKind.Enum;

    /// <summary>Everything declared inside a type, nested types and their members included.</summary>
    private async Task<IReadOnlyList<SymbolNode>> MembersOfAsync(string typeId, CancellationToken cancellationToken)
    {
        var members = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        var queue = new Queue<string>([typeId]);
        while (queue.Count > 0)
        {
            var contains = await _store.GetEdgesAsync(queue.Dequeue(), EdgeDirection.Outgoing, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
            foreach (var member in await _store.GetNodesByIdsAsync(contains.Select(static e => e.TargetId), cancellationToken).ConfigureAwait(false))
            {
                // A type also contains the endpoints it registers; those are what it serves, not its members.
                if (member.Kind != NodeKind.Endpoint && members.TryAdd(member.Id, member) && IsTypeKind(member.Kind))
                {
                    queue.Enqueue(member.Id);
                }
            }
        }

        return [.. members.Values];
    }

    /// <summary>
    /// Why "no usages" can be the wrong conclusion for a member: it implements or overrides something,
    /// so its callers never name it. Empty for a member nothing stands in front of.
    /// </summary>
    private async Task<string> NoUsagesReasonAsync(SymbolNode target, IReadOnlyList<BaseMember> contracts, CancellationToken cancellationToken)
    {
        if (contracts.Count > 0)
        {
            return $" Nor for the member it implements or overrides ({string.Join(", ", contracts.Take(ContractListCap).Select(static c => c.Member.Fqn))}).";
        }

        if (target.MemberFlags is not { } flags
            || !(flags.Contains("interface-impl", StringComparison.Ordinal) || flags.Contains("override", StringComparison.Ordinal)))
        {
            return string.Empty;
        }

        var owner = (await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var bases = owner is null ? [] : await _store.GetExternalBasesAsync(owner.SourceId, cancellationToken).ConfigureAwait(false);
        if (bases.Count == 0)
        {
            return " It implements or overrides a member of a base type, so callers that hold that type are not counted here.";
        }

        string? request = bases.Select(static b => FirstTypeArgumentOfHandler(b.DisplayFqn)).FirstOrDefault(static r => r is not null);
        return request is not null && string.Equals(target.Name, "Handle", StringComparison.Ordinal)
            ? $" A mediator calls it: for who sends the request, use find_usages on {request}."
            : $" It implements or overrides a member declared outside the solution ({string.Join(", ", bases.Select(static b => b.DisplayFqn).Distinct(StringComparer.Ordinal).Take(3))}), so that library calls it.";
    }

    /// <summary>One page of impact_analysis' dependents, with the paging footer the other tools use.</summary>
    private async Task AppendDependentsAsync(StringBuilder builder, IReadOnlyList<ReachableNode> all, int offset, CancellationToken cancellationToken)
    {
        var page = all.Skip(offset).Take(ImpactListCap).ToList();
        if (page.Count == 0)
        {
            builder.AppendLine(PastTheEnd(offset, all.Count, ImpactListCap, "dependent(s)"));
            return;
        }

        // An inferred frontend link is marked here too, never shown like a literal one.
        var inferredLinks = await InferredLinkMarkersAsync(
            [.. page.Where(r => r.Node.Kind == NodeKind.FrontendCallSite).Select(r => r.Node)],
            cancellationToken).ConfigureAwait(false);
        builder.AppendLine($"Dependents (nearest first, up to {ImpactListCap}){PageNote(offset, all.Count, ImpactListCap)}:");
        foreach (var reached in page)
        {
            string marker = inferredLinks.GetValueOrDefault(reached.Node.Id) ?? string.Empty;
            builder.AppendLine($"  [{reached.Node.Kind}] {reached.Node.Fqn} @depth {reached.Depth}{marker}");
        }

        AppendNextPage(builder, offset, page.Count, all.Count);
    }

    /// <summary>Adds the callers of the interface or base members that impacted class methods implement or override.</summary>
    private async Task FollowImplementedMembersAsync(
        Dictionary<string, ReachableNode> impacted,
        HashSet<string> changing,
        HashSet<string> expanded,
        CancellationToken cancellationToken)
    {
        var methods = impacted.Values.Where(r => r.Node.Kind == NodeKind.Method && expanded.Add(r.Node.Id)).ToList();
        var flagged = await KeepFlaggedAsync(methods, ["interface-impl", "override"], cancellationToken).ConfigureAwait(false);

        // Most of them implement an interface of a package (every mediator handler does), which has no node
        // to continue from: keep the ones whose type has a base in this graph.
        var typeOf = await ContainersOfAsync(flagged.Select(static r => r.Node.Id), cancellationToken).ConfigureAwait(false);
        var types = typeOf.Values.Distinct(StringComparer.Ordinal).ToList();
        var withBase = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in new[] { RelationshipKind.Implements, RelationshipKind.Inherits })
        {
            withBase.UnionWith((await _store.GetEdgesAsync(types, EdgeDirection.Outgoing, kind, cancellationToken).ConfigureAwait(false)).Select(static e => e.SourceId));
        }

        foreach (var sameDepth in flagged.Where(r => typeOf.TryGetValue(r.Node.Id, out var type) && withBase.Contains(type)).GroupBy(static r => r.Depth).OrderBy(static g => g.Key))
        {
            var members = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
            foreach (var reached in sameDepth)
            {
                await SeedImplementedMembersAsync(reached.Node, members, cancellationToken).ConfigureAwait(false);
            }

            foreach (var member in members.Values)
            {
                impacted.TryAdd(member.Id, new ReachableNode(member, sameDepth.Key));
            }

            foreach (var caller in await _store.TraverseAsync(members.Keys, EdgeDirection.Incoming, RequestSenderDepth, ImpactTraversalCap, cancellationToken).ConfigureAwait(false))
            {
                if (!changing.Contains(caller.Node.Id))
                {
                    impacted.TryAdd(caller.Node.Id, new ReachableNode(caller.Node, sameDepth.Key + caller.Depth));
                }
            }
        }
    }

    /// <summary>The id of what declares each member, by member id.</summary>
    private async Task<Dictionary<string, string>> ContainersOfAsync(IEnumerable<string> memberIds, CancellationToken cancellationToken)
    {
        var containers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edge in await _store.GetEdgesAsync(memberIds.ToList(), EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false))
        {
            containers.TryAdd(edge.TargetId, edge.SourceId);
        }

        return containers;
    }

    /// <summary>
    /// Keeps the nodes the analyzer marked with one of <paramref name="wanted"/>, read (flags included) in one
    /// query: a traversal does not return <see cref="SymbolNode.MemberFlags"/>. When none of them has any flag (a graph from before schema v2,
    /// or simply none here) all are kept, so the caller checks each one - slower, never wrong.
    /// </summary>
    private async Task<IReadOnlyList<ReachableNode>> KeepFlaggedAsync(
        IReadOnlyList<ReachableNode> nodes,
        string[] wanted,
        CancellationToken cancellationToken)
    {
        var flagged = (await _store.GetNodesByIdsAsync(nodes.Select(r => r.Node.Id), cancellationToken).ConfigureAwait(false))
            .Where(n => n.MemberFlags is not null)
            .ToDictionary(n => n.Id, StringComparer.Ordinal);
        return flagged.Count == 0
            ? nodes
            : [.. nodes
                .Where(r => flagged.TryGetValue(r.Node.Id, out var own) && own.MemberFlags!.Split(',').Intersect(wanted, StringComparer.Ordinal).Any())
                .Select(r => r with { Node = flagged[r.Node.Id] })];
    }

    [GeneratedRegex(@"(^|/)app/(.+/)?page\.[jt]sx?$")]
    private static partial Regex NextRoutePage();

    /// <summary>What the framework puts around every page of a folder; no code of the project renders it.</summary>
    [GeneratedRegex(@"(^|/)app/(.+/)?(layout|template)\.[jt]sx?$")]
    private static partial Regex NextRouteLayout();

    private static readonly NodeKind[] RequestKinds = [NodeKind.Record, NodeKind.Class, NodeKind.Struct];

    private static readonly string[] MediatorHandlerInterfaces =
        ["IRequestHandler", "ICommandHandler", "IQueryHandler", "IStreamRequestHandler", "INotificationHandler"];

    /// <summary>
    /// For every mediator handler among the targets and the impacted symbols, adds its request type and what
    /// sends that request. The request type is the first type argument of the handler's external base
    /// (<c>Mediator.IRequestHandler&lt;TRequest, TResponse&gt;</c>), so no naming convention is assumed.
    /// </summary>
    private async Task<int> FollowMediatorRequestsAsync(
        IReadOnlyList<SymbolNode> targets,
        Dictionary<string, ReachableNode> impacted,
        HashSet<string> handledTypes,
        CancellationToken cancellationToken)
    {
        var ownIds = new HashSet<string>(targets.Select(t => t.Id), StringComparer.Ordinal);
        var reachedNodes = targets.Select(t => new ReachableNode(t, 0)).Concat(impacted.Values).Where(r => !handledTypes.Contains(r.Node.Id)).ToList();
        var classes = await KeepFlaggedAsync([.. reachedNodes.Where(r => r.Node.Kind == NodeKind.Class)], ["external-base"], cancellationToken).ConfigureAwait(false);
        var handles = reachedNodes.Where(r => r.Node.Kind == NodeKind.Method && string.Equals(r.Node.Name, "Handle", StringComparison.Ordinal) && handledTypes.Add(r.Node.Id));
        var handlers = classes.Concat(handles).ToList();
        var typeOf = await ContainersOfAsync(handlers.Where(static r => r.Node.Kind != NodeKind.Class).Select(static r => r.Node.Id), cancellationToken).ConfigureAwait(false);
        var depthOf = new Dictionary<string, int>(StringComparer.Ordinal); // handler type -> how far it was reached
        foreach (var reached in handlers.OrderBy(static r => r.Depth))
        {
            string? typeId = reached.Node.Kind == NodeKind.Class ? reached.Node.Id : typeOf.GetValueOrDefault(reached.Node.Id);
            if (typeId is not null && handledTypes.Add(typeId))
            {
                depthOf.Add(typeId, reached.Depth);
            }
        }

        var requestDepth = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var externalBase in await _store.GetExternalBasesAsync(depthOf.Keys, cancellationToken).ConfigureAwait(false))
        {
            if (FirstTypeArgumentOfHandler(externalBase.ConstructedFqn ?? externalBase.BaseFqn) is not { } requestFqn)
            {
                continue;
            }

            foreach (string id in RequestKinds.Select(kind => SymbolNode.CreateId(kind, requestFqn)))
            {
                int depth = depthOf[externalBase.TypeId] + 1;
                requestDepth[id] = requestDepth.TryGetValue(id, out int nearer) ? Math.Min(nearer, depth) : depth;
            }
        }

        // One walk per depth, nearest first, so every sender keeps its shortest distance.
        var requests = await _store.GetNodesByIdsAsync(requestDepth.Keys, cancellationToken).ConfigureAwait(false);
        foreach (var sameDepth in requests.GroupBy(r => requestDepth[r.Id]).OrderBy(static g => g.Key))
        {
            foreach (var request in sameDepth.Where(r => !ownIds.Contains(r.Id)))
            {
                impacted.TryAdd(request.Id, new ReachableNode(request, sameDepth.Key));
            }

            foreach (var sender in await SendersOfAsync([.. sameDepth], cancellationToken).ConfigureAwait(false))
            {
                if (!ownIds.Contains(sender.Node.Id))
                {
                    impacted.TryAdd(sender.Node.Id, new ReachableNode(sender.Node, sameDepth.Key + sender.Depth));
                }
            }
        }

        return requests.Count;
    }

    /// <summary>
    /// What creates these requests, takes them or passes them on, and what uses that. Not who names one only for a
    /// constant of it, nor its handler and its validator, which name it in their base list: who uses those sends nothing.
    /// </summary>
    private async Task<IReadOnlyList<ReachableNode>> SendersOfAsync(IReadOnlyList<SymbolNode> requests, CancellationToken cancellationToken)
    {
        var fqnOf = requests.ToDictionary(static r => r.Id, static r => r.Fqn, StringComparer.Ordinal);
        var users = new HashSet<(string User, string Request)>();
        foreach (var kind in (RelationshipKind[])[RelationshipKind.References, RelationshipKind.Inherits, RelationshipKind.Implements])
        {
            users.UnionWith((await _store.GetEdgesAsync(fqnOf.Keys, EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false)).Select(static e => (e.SourceId, e.TargetId)));
        }

        users.ExceptWith((await _store.GetEdgesAsync(fqnOf.Keys, EdgeDirection.Incoming, RelationshipKind.NamesOnly, cancellationToken).ConfigureAwait(false))
            .Select(static e => (e.SourceId, e.TargetId)));
        var nodes = (await _store.GetNodesByIdsAsync(users.Select(static u => u.User), cancellationToken).ConfigureAwait(false)).ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var takenBy = (await _store.GetExternalBasesAsync([.. nodes.Values.Where(static n => n.Kind == NodeKind.Class).Select(static n => n.Id)], cancellationToken).ConfigureAwait(false))
            .Select(static b => (b.TypeId, Request: RequestNamedByBase(b))).ToHashSet();
        string[] direct = [.. users.Where(u => nodes.ContainsKey(u.User) && !fqnOf.ContainsKey(u.User) && !takenBy.Contains((u.User, fqnOf[u.Request])))
            .Select(static u => u.User).Distinct(StringComparer.Ordinal)];

        var senders = direct.Select(id => new ReachableNode(nodes[id], 1)).ToList();
        foreach (string[] some in direct.Chunk(TraversalStarts))
        {
            senders.AddRange((await _store.TraverseAsync(some, EdgeDirection.Incoming, RequestSenderDepth - 1, ImpactTraversalCap, cancellationToken).ConfigureAwait(false))
                .Where(r => !fqnOf.ContainsKey(r.Node.Id)).Select(static r => r with { Depth = r.Depth + 1 }));
        }

        return [.. senders.OrderBy(static s => s.Depth)];
    }

    /// <summary>The request a type handles or validates, by this base of it: <c>App.CreateOrder</c> of <c>AbstractValidator&lt;App.CreateOrder&gt;</c>.</summary>
    private static string? RequestNamedByBase(ExternalBase externalBase)
    {
        string written = externalBase.ConstructedFqn ?? externalBase.BaseFqn;
        return FirstTypeArgumentOfHandler(written) ?? (written.StartsWith(ValidatorBase, StringComparison.Ordinal) ? written[ValidatorBase.Length..^1] : null);
    }

    private static string? FirstTypeArgumentOfHandler(string baseFqn)
    {
        int open = baseFqn.IndexOf('<');
        if (open < 0)
        {
            return null;
        }

        string name = baseFqn[(baseFqn.LastIndexOf('.', open) + 1)..open];
        if (!MediatorHandlerInterfaces.Contains(name, StringComparer.Ordinal))
        {
            return null;
        }

        int depth = 0;
        for (int i = open + 1; i < baseFqn.Length; i++)
        {
            char c = baseFqn[i];
            if (c == '<')
            {
                depth++;
            }
            else if (depth == 0 && (c == ',' || c == '>'))
            {
                return baseFqn[(open + 1)..i].Trim();
            }
            else if (c == '>')
            {
                depth--;
            }
        }

        return null;
    }

    /// <summary>Types reachable by following the given incoming edge kinds from <paramref name="startTypeId"/> (transitive).</summary>
    private async Task<IReadOnlyList<SymbolNode>> ClosureAsync(string startTypeId, RelationshipKind[] kinds, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(startTypeId);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            foreach (var kind in kinds)
            {
                foreach (var edge in await _store.GetEdgesAsync(current, EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false))
                {
                    if (seen.Add(edge.SourceId))
                    {
                        queue.Enqueue(edge.SourceId);
                    }
                }
            }
        }

        return await _store.GetNodesByIdsAsync(seen, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(SymbolNode? Node, string Resolution)> ResolveOneAsync(string fqn, CancellationToken cancellationToken)
    {
        var (matches, notFound) = await ResolveNameAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
        {
            return (null, notFound);
        }

        // A single FQN can map to several nodes (e.g. an explicit interface implementation shares the
        // Type.Member form with an ordinary member). Note it and use the first deterministically.
        string note = matches.Count == 1
            ? string.Empty
            : $"note: {matches.Count} symbols share this FQN ({string.Join(", ", matches.Select(m => m.Kind))}); using the first.\n";
        return (matches[0], note);
    }

    /// <summary>
    /// The nodes with every one of <paramref name="words"/>, in any order and case: "cancel order" is
    /// <c>OrderStore.CancelAsync</c>. Those with all of them in their own name come first.
    /// </summary>
    private async Task<IReadOnlyList<SymbolNode>> NodesWithWordsAsync(IReadOnlyList<string> words, NodeKind? kind, CancellationToken cancellationToken)
    {
        string longest = words.MaxBy(static w => w.Length)!;
        return [.. (await _store.FindNodesAsync($"%{longest}%", int.MaxValue, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(n => (kind is null || n.Kind == kind) && words.All(w => n.Fqn.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(n => words.All(w => n.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(static n => n.Fqn.Length).ThenBy(static n => n.Fqn, StringComparer.Ordinal).ThenBy(static n => n.Id, StringComparer.Ordinal)];
    }

    private async Task<string> NotFoundAsync(string fqn, CancellationToken cancellationToken)
    {
        string seed = LastSegment(fqn);
        string[] words = fqn.Contains('(', StringComparison.Ordinal) ? [] : fqn.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var near = string.IsNullOrEmpty(seed)
            ? []
            : words.Length > 1
                ? [.. (await NodesWithWordsAsync(words, null, cancellationToken).ConfigureAwait(false)).Take(SuggestionCap)]
                : await _store.FindNodesAsync($"%{seed}%", SuggestionCap, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (near.Count == 0)
        {
            return $"No symbol with FQN '{fqn}'. Use find_symbol to search by name.";
        }

        var builder = new StringBuilder();
        builder.AppendLine($"No symbol with FQN '{fqn}'. Did you mean:");
        foreach (var node in near)
        {
            builder.AppendLine(FormatNodeLine(node));
        }

        return builder.ToString().TrimEnd();
    }

    private async Task<string?> NotAnalyzedAsync(CancellationToken cancellationToken)
    {
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        return meta.ContainsKey(MetaKeys.LastAnalyzed)
            ? null
            : "The code graph has not been built yet — run 'slnmap analyze <solution>' first.";
    }

    private static string FormatNodeLine(SymbolNode node)
    {
        string location = node.FilePath is { } file ? $" — {file}" : string.Empty;
        return $"  [{node.Kind}] {node.Fqn}{location}";
    }

    private static bool TryParseDirection(string direction, out EdgeDirection edgeDirection)
    {
        switch (direction?.Trim().ToLowerInvariant())
        {
            case "incoming" or "in" or "dependents":
                edgeDirection = EdgeDirection.Incoming;
                return true;
            case "outgoing" or "out" or "dependencies":
                edgeDirection = EdgeDirection.Outgoing;
                return true;
            default:
                edgeDirection = default;
                return false;
        }
    }

    private static string LastSegment(string fqn)
    {
        int paren = fqn.IndexOf('(', StringComparison.Ordinal);
        string head = paren >= 0 ? fqn[..paren] : fqn;
        int dot = head.LastIndexOf('.');
        return dot >= 0 ? head[(dot + 1)..] : head;
    }

    /// <summary>
    /// Attributes a symbol to its owning project by file path: a file lives under its project's
    /// directory. Longest-matching directory wins (handles nested projects). Reliable even when
    /// several projects share a namespace, which a containment walk cannot disambiguate.
    /// </summary>
    private sealed class ProjectAttributor
    {
        private readonly IReadOnlyList<(string Directory, string Name)> _projects;

        private ProjectAttributor(IReadOnlyList<(string, string)> projects) => _projects = projects;

        public static ProjectAttributor From(IEnumerable<SymbolNode> projectNodes)
        {
            var projects = projectNodes
                .Where(p => p.FilePath is not null)
                .Select(p => (Directory: NormalizeDirectory(Path.GetDirectoryName(p.FilePath!)), p.Name))
                .Where(p => p.Directory.Length > 0)
                .OrderByDescending(p => p.Directory.Length)
                .ToList();
            return new ProjectAttributor(projects);
        }

        public string? ProjectOf(string? file)
        {
            if (file is null)
            {
                return null;
            }

            string normalized = file.Replace('\\', '/');
            foreach (var (directory, name) in _projects)
            {
                if (normalized.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }

            return null;
        }

        // Trailing slash so "…/WebMVC/" does not prefix-match "…/WebMVC.Tests/…".
        private static string NormalizeDirectory(string? directory) =>
            string.IsNullOrEmpty(directory) ? string.Empty : directory.Replace('\\', '/').TrimEnd('/') + "/";
    }

    /// <summary>Best-effort char-offset → 1-based line, reading (and caching) source files that still exist.</summary>
    private sealed class LineResolver
    {
        private readonly Dictionary<string, string?> _contents = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]?> _lines = new(StringComparer.Ordinal);

        public string LineOf(string file, int charOffset)
        {
            if (!_contents.TryGetValue(file, out var text))
            {
                text = File.Exists(file) ? SafeRead(file) : null;
                _contents[file] = text;
            }

            if (text is null || charOffset < 0 || charOffset > text.Length)
            {
                return "?";
            }

            int line = 1;
            for (int i = 0; i < charOffset; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                }
            }

            return line.ToString();
        }

        public int LengthOf(string file) => _contents.GetValueOrDefault(file)?.Length ?? 0;

        /// <summary>The file as lines, null when it cannot be read.</summary>
        public string[]? LinesOf(string file)
        {
            if (!_lines.TryGetValue(file, out var lines))
            {
                lines = _lines[file] = WholeText(file)?.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            }

            return lines;
        }

        /// <summary>The file as it is, which is what the offsets of the graph count in; null when it cannot be read.</summary>
        public string? WholeText(string file)
        {
            LineOf(file, 0);
            return _contents.GetValueOrDefault(file);
        }

        /// <summary>The line of code at an offset, trimmed and cut to a readable width; empty when the file cannot be read.</summary>
        public string TextOf(string file, int charOffset)
        {
            LineOf(file, charOffset);
            if (_contents.GetValueOrDefault(file) is not { } text || charOffset < 0 || charOffset >= text.Length)
            {
                return string.Empty;
            }

            int start = charOffset == 0 ? 0 : text.LastIndexOf('\n', charOffset - 1) + 1;
            int end = text.IndexOf('\n', charOffset);
            string line = text[start..(end < 0 ? text.Length : end)].Trim();
            return line.Length <= CodeWidth ? line : line[..CodeWidth] + "...";
        }

        /// <summary>The nearest line above that opens the block around an offset, skipping the ones that name nothing (<c>try {</c>, <c>if (…) {</c>).</summary>
        public string EnclosingLineOf(string file, int charOffset)
        {
            if (LinesOf(file) is not { } lines || !int.TryParse(LineOf(file, charOffset), System.Globalization.CultureInfo.InvariantCulture, out int number))
            {
                return string.Empty;
            }

            int at = number - 1;
            int indent = IndentOf(lines[at]);
            for (int i = at - 1; i >= 0 && indent > 0; i--)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || IndentOf(lines[i]) >= indent)
                {
                    continue;
                }

                // ") {" ends a parameter list written over several lines; what it belongs to starts at the same indentation.
                if (line[0] == ')')
                {
                    indent = IndentOf(lines[i]) + 1;
                    continue;
                }

                indent = IndentOf(lines[i]);
                if (char.IsLetter(line[0]) && !BlocksWithoutName.Contains(line.Split(' ', '(', '{')[0])
                    && !line.StartsWith("async (", StringComparison.Ordinal) && !line.StartsWith("async(", StringComparison.Ordinal))
                {
                    return line.Length <= CodeWidth ? line : line[..CodeWidth] + "...";
                }
            }

            return string.Empty;
        }

        private static readonly HashSet<string> BlocksWithoutName = new(StringComparer.Ordinal)
        {
            "try", "if", "else", "for", "while", "switch", "case", "return", "do", "catch", "finally", "await", "default",
        };

        private static int IndentOf(string line) => line.Length - line.TrimStart().Length;

        /// <summary>The line at an offset, with the next one when the value of a field is written there.</summary>
        public string DeclarationOf(string file, int charOffset)
        {
            string line = TextOf(file, charOffset);
            if (!line.EndsWith('=') || LinesOf(file) is not { } lines)
            {
                return line;
            }

            int next = int.Parse(LineOf(file, charOffset), System.Globalization.CultureInfo.InvariantCulture);
            return next < lines.Length ? $"{line} {lines[next].Trim()}" : line;
        }

        private static string? SafeRead(string file)
        {
            try
            {
                return File.ReadAllText(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
