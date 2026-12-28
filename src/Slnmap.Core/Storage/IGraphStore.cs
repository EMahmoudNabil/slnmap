using Slnmap.Core.Graph;

namespace Slnmap.Core.Storage;

/// <summary>Persists and queries a code graph.</summary>
public partial interface IGraphStore : IAsyncDisposable
{
    /// <summary>
    /// Ensures the database file and schema exist (creating an empty graph if absent).
    /// Must be called before any read member. The write path (<see cref="SaveAsync"/>)
    /// initializes its own database and does not require this first.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Until the result is disposed, the reads of the caller may share what they open. For the many small reads
    /// of one answer, and no longer: an analysis cannot replace the graph meanwhile.
    /// </summary>
    IDisposable KeepOpen() => NothingKept.Instance;

    /// <summary>For a store that opens nothing.</summary>
    private sealed class NothingKept : IDisposable
    {
        public static readonly NothingKept Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Atomically replaces the stored graph with <paramref name="graph"/>, the file hashes in
    /// <paramref name="files"/>, and the metadata in <paramref name="meta"/>. The new graph is
    /// built in a temporary database and swapped in only on success, so an interrupted call never
    /// corrupts or truncates the existing graph. This rewrites the whole file — a change confined to
    /// one edge kind or a few node kinds belongs in <see cref="ReplaceEdgesAsync"/> /
    /// <see cref="ReplaceNodesAsync"/>, which update it in place.
    /// </summary>
    Task SaveAsync(
        CodeGraph graph,
        IEnumerable<FileRecord> files,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces every stored edge of <paramref name="kind"/> with <paramref name="edges"/>, deletes
    /// the meta keys in <paramref name="removedMetaKeys"/> and upserts the entries of
    /// <paramref name="meta"/> (other keys are kept), in place and in one transaction — nodes, other
    /// edge kinds, facts and file hashes are not touched, and the file is not rebuilt. Only the
    /// difference is written, <see cref="RelationshipEdge.Location"/> included: an edge whose
    /// location changed is rewritten, and a repeated (source, target) keeps its earliest location as
    /// in <see cref="CodeGraph.AddEdge"/>. An edge whose source or target is not a stored node is
    /// skipped, never stored dangling. Every edge must be of <paramref name="kind"/>. The meta
    /// removals are applied before the upserts, so a key in both ends with its
    /// <paramref name="meta"/> value; <see cref="MetaKeys.SchemaVersion"/> is never written or
    /// removed (it describes the file). Throws <see cref="InvalidOperationException"/> for a
    /// database of another schema version.
    /// </summary>
    Task ReplaceEdgesAsync(
        RelationshipKind kind,
        IEnumerable<RelationshipEdge> edges,
        IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces every stored node of <paramref name="kinds"/> with <paramref name="nodes"/>, deletes
    /// the meta keys in <paramref name="removedMetaKeys"/> and upserts the entries of
    /// <paramref name="meta"/> (other keys are kept), in place and in one transaction. A stored node
    /// that is not in <paramref name="nodes"/> is deleted together with every edge touching it; one
    /// that is (same id) keeps its edges and their locations, even when its own file changes.
    /// Nothing else is touched — facts such as external calls and external bases included — and the
    /// file is not rebuilt; unchanged nodes are not rewritten. When an id repeats, the first node
    /// wins. Every node must be of one of <paramref name="kinds"/>. Meta is written as in
    /// <see cref="ReplaceEdgesAsync"/>: removals first, never <see cref="MetaKeys.SchemaVersion"/>.
    /// Throws <see cref="InvalidOperationException"/> for a database of another schema version.
    /// </summary>
    Task ReplaceNodesAsync(
        IReadOnlyCollection<NodeKind> kinds,
        IEnumerable<SymbolNode> nodes,
        IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null,
        CancellationToken cancellationToken = default);

    /// <summary>Loads the full stored graph into memory.</summary>
    Task<CodeGraph> LoadGraphAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// All nodes whose fully qualified name equals <paramref name="fqn"/> exactly (case-sensitive,
    /// no wildcards). Usually one, but a single FQN can map to several nodes of different kinds, so
    /// callers must not assume uniqueness. Empty when nothing matches.
    /// </summary>
    Task<IReadOnlyList<SymbolNode>> GetNodesByFqnAsync(string fqn, CancellationToken cancellationToken = default);

    /// <summary>
    /// All nodes whose simple name equals <paramref name="name"/> exactly (case-sensitive, no
    /// wildcards): how a name written without its namespace or parameter list is resolved.
    /// The default implementation filters a pattern search; a store with an index on the name
    /// should override it.
    /// </summary>
    async Task<IReadOnlyList<SymbolNode>> GetNodesByNameAsync(string name, CancellationToken cancellationToken = default) =>
        [.. (await FindNodesAsync($"%{name}%", int.MaxValue, 0, cancellationToken).ConfigureAwait(false))
            .Where(n => string.Equals(n.Name, name, StringComparison.Ordinal))];

    /// <summary>
    /// The same whatever the case of its letters, for a name that <see cref="GetNodesByNameAsync"/> does not find: it
    /// may read every node, so it is no replacement for it.
    /// </summary>
    async Task<IReadOnlyList<SymbolNode>> GetNodesByNameInAnyCaseAsync(string name, CancellationToken cancellationToken = default) =>
        [.. (await FindNodesAsync($"%{name}%", int.MaxValue, 0, cancellationToken).ConfigureAwait(false))
            .Where(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))];

    /// <summary>
    /// How many edges (every kind except <see cref="RelationshipKind.Contains"/>) run from one
    /// container to another, where <paramref name="containerOf"/> names a node's container — its
    /// project, its namespace — or null to leave the node out. Edges inside one container are not
    /// counted. The default implementation loads the whole graph; a store that can count in place
    /// should override it.
    /// </summary>
    async Task<IReadOnlyDictionary<(string From, string To), int>> CountEdgesBetweenAsync(
        Func<SymbolNode, string?> containerOf,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containerOf);
        var graph = await LoadGraphAsync(cancellationToken).ConfigureAwait(false);
        var containers = graph.Nodes.ToDictionary(static n => n.Id, containerOf, StringComparer.Ordinal);
        var counts = new Dictionary<(string From, string To), int>();
        foreach (var edge in graph.Edges.Where(static e => e.Kind != RelationshipKind.Contains))
        {
            if (containers.GetValueOrDefault(edge.SourceId) is { } from
                && containers.GetValueOrDefault(edge.TargetId) is { } to
                && !string.Equals(from, to, StringComparison.Ordinal))
            {
                counts[(from, to)] = counts.GetValueOrDefault((from, to)) + 1;
            }
        }

        return counts;
    }

    /// <summary>Fetches the nodes with the given ids (order unspecified, missing ids omitted).</summary>
    Task<IReadOnlyList<SymbolNode>> GetNodesByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);

    /// <summary>All nodes of the given <paramref name="kind"/>.</summary>
    Task<IReadOnlyList<SymbolNode>> GetNodesByKindAsync(NodeKind kind, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds up to <paramref name="limit"/> nodes whose name or fully qualified name matches
    /// <paramref name="pattern"/> (SQL LIKE semantics, <c>%</c> and <c>_</c> wildcards): those whose own
    /// name matches first, then shortest FQN, then by FQN, then by id — a stable order, so <paramref name="offset"/> (the number
    /// of matches to skip) pages through it.
    /// </summary>
    Task<IReadOnlyList<SymbolNode>> FindNodesAsync(
        string pattern,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default);

    /// <summary>How many nodes <see cref="FindNodesAsync"/> matches for <paramref name="pattern"/>, with no limit.</summary>
    Task<int> CountNodesAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Returns edges touching <paramref name="nodeId"/> in the given direction, optionally filtered by kind.</summary>
    Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        string nodeId,
        EdgeDirection direction,
        RelationshipKind? kind = null,
        CancellationToken cancellationToken = default);

    /// <summary>The edges of <paramref name="kind"/> touching any of <paramref name="nodeIds"/>, in one call.</summary>
    async Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        IReadOnlyCollection<string> nodeIds,
        EdgeDirection direction,
        RelationshipKind kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        var edges = new List<RelationshipEdge>();
        foreach (string id in nodeIds)
        {
            edges.AddRange(await GetEdgesAsync(id, direction, kind, cancellationToken).ConfigureAwait(false));
        }

        return edges;
    }

    /// <summary>
    /// Only which nodes the edges of <paramref name="kinds"/> touching any of <paramref name="nodeIds"/> connect, each pair
    /// once: for a question about many edges and none of their places.
    /// </summary>
    async Task<IReadOnlyList<(string SourceId, string TargetId)>> GetEdgeEndsAsync(
        IReadOnlyCollection<string> nodeIds,
        EdgeDirection direction,
        IReadOnlyCollection<RelationshipKind> kinds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var ends = new HashSet<(string, string)>();
        foreach (var kind in kinds)
        {
            ends.UnionWith((await GetEdgesAsync(nodeIds, direction, kind, cancellationToken).ConfigureAwait(false)).Select(static e => (e.SourceId, e.TargetId)));
        }

        return [.. ends];
    }

    /// <summary>
    /// Transitively reaches nodes connected to <paramref name="startId"/> along dependency edges
    /// (every kind except structural <see cref="RelationshipKind.Contains"/>), via a recursive query
    /// over the edge table. <see cref="EdgeDirection.Incoming"/> yields dependents ("what breaks if
    /// this changes"); <see cref="EdgeDirection.Outgoing"/> yields dependencies. Results are tagged
    /// with shortest depth, bounded by <paramref name="maxDepth"/> hops and <paramref name="maxResults"/> rows.
    /// </summary>
    Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        string startId,
        EdgeDirection direction,
        int maxDepth = 5,
        int maxResults = 500,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="TraverseAsync(string, EdgeDirection, int, int, CancellationToken)"/> from several
    /// start nodes at once, in one recursive query: each reached node is tagged with its shortest
    /// depth from ANY start, the starts themselves are never returned, and
    /// <paramref name="maxResults"/> bounds the combined result (nearest first, then by FQN). One
    /// walk instead of one per start — a type and all of its members, for example.
    /// </summary>
    Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        IReadOnlyCollection<string> startIds,
        EdgeDirection direction,
        int maxDepth = 5,
        int maxResults = 500,
        CancellationToken cancellationToken = default);

    /// <summary>Counts-first summary of the stored graph.</summary>
    Task<GraphStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    /// <summary>All metadata key/value pairs (see <see cref="MetaKeys"/>).</summary>
    Task<IReadOnlyDictionary<string, string>> GetMetaAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Nodes of the given <paramref name="kinds"/> and declared <paramref name="accessibilities"/>
    /// that no other node depends on — zero incoming edges of any kind except structural
    /// <see cref="RelationshipKind.Contains"/> (so a handler reached via HandledBy, a type only
    /// inherited from, or an interface only implemented all count as used). Ordered by FQN. Empty
    /// for a graph built before schema v2 (no accessibility column).
    /// </summary>
    Task<IReadOnlyList<SymbolNode>> GetUnreferencedNodesAsync(
        IReadOnlyCollection<NodeKind> kinds,
        IReadOnlyCollection<string> accessibilities,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// External calls whose target namespace equals <paramref name="prefix"/> or starts with it
    /// plus '.', whose target assembly equals it, or whose target is the type or member of that
    /// name (<c>System.IO.File</c>, <c>System.Guid.NewGuid</c>, with or without a type-parameter or
    /// parameter list; case-insensitive) — "where do we call EF Core?". Each row is one (caller, target) pair with its first site and call count. Empty
    /// for a graph built before schema v2.
    /// </summary>
    Task<IReadOnlyList<ExternalCall>> GetExternalCallsAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>Distinct external target namespaces with their (caller, target) pair counts, for suggestions.</summary>
    Task<IReadOnlyList<(string Namespace, int Pairs)>> GetExternalNamespacesAsync(CancellationToken cancellationToken = default);

    /// <summary>Every recorded DI registration, ordered by file and position (schema v2; empty before).</summary>
    Task<IReadOnlyList<DiRegistration>> GetDiRegistrationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Every distinct applied attribute FQN with its usage count (schema v2; empty before).</summary>
    Task<IReadOnlyList<(string AttributeFqn, int Count)>> GetAttributeSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Every usage of the attribute with exactly this FQN, ordered by file and position.</summary>
    Task<IReadOnlyList<AttributeUsage>> GetAttributeUsagesAsync(string attributeFqn, CancellationToken cancellationToken = default);

    /// <summary>
    /// The external base class and interfaces declared directly on the type with node id
    /// <paramref name="typeId"/> (schema v3), ordered by file and position. Empty for a type with
    /// none, and for a graph built before schema v3.
    /// </summary>
    Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(string typeId, CancellationToken cancellationToken = default);

    /// <summary>The external bases of several types, in one call.</summary>
    async Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(IReadOnlyCollection<string> typeIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeIds);
        var bases = new List<ExternalBase>();
        foreach (string id in typeIds)
        {
            bases.AddRange(await GetExternalBasesAsync(id, cancellationToken).ConfigureAwait(false));
        }

        return bases;
    }

    /// <summary>
    /// Every source type that names the external type <paramref name="fqn"/> in its base list
    /// (schema v3). Matches, ignoring spaces, the definition's FQN (<see cref="ExternalBase.BaseFqn"/>)
    /// or the constructed form a type uses (<see cref="ExternalBase.ConstructedFqn"/>, which then
    /// finds only the types using that construction), or — when <paramref name="fqn"/> has no
    /// type-parameter list — the definition by the name before it, so <c>Acme.IStep</c> finds
    /// <c>Acme.IStep&lt;TIn, TOut&gt;</c>. Empty before schema v3.
    /// </summary>
    Task<IReadOnlyList<ExternalBase>> FindExternalBaseUsesAsync(string fqn, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disclosures of the given <paramref name="kind"/> (see <see cref="DisclosureKinds"/>), ordered
    /// by file and position. Empty for a graph built before schema v2.
    /// </summary>
    Task<IReadOnlyList<Disclosure>> GetDisclosuresAsync(string kind, CancellationToken cancellationToken = default);

    /// <summary>Content hashes of all files seen by the last analysis, keyed by path. Used for incremental re-analysis.</summary>
    Task<IReadOnlyDictionary<string, string>> GetFileHashesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Edge traversal direction relative to a node.</summary>
public enum EdgeDirection
{
    Outgoing = 0,
    Incoming = 1,
    Both = 2,
}
