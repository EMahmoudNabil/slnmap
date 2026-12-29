using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The graph with every place it names moved to where that line is in the files as they are now. The graph
/// keeps offsets into the text it was built from; after an edit above a method, the old offset points at
/// another method, and an answer would print that one's code under this one's name. Applied here, where
/// every query reads, so no query has to know about it.
/// </summary>
/// <remarks>
/// It corrects places and drops references whose code was deleted. It cannot add what was written since:
/// that takes a compiler, and <see cref="ChangeNote"/> shows the changed lines that name the symbol instead.
/// Paths found by walking the graph (<see cref="IGraphStore.TraverseAsync(string, EdgeDirection, int, int, CancellationToken)"/>)
/// still go through a deleted reference.
/// </remarks>
public sealed class LiveGraphStore : IGraphStore
{
    /// <summary>The place of a symbol that is no longer written in its file: past the end of any text.</summary>
    internal static readonly SourceSpan Gone = new(int.MaxValue, int.MaxValue);

    private readonly IGraphStore _graph;
    private readonly SourceChangeReader _reader = new();
    private volatile SourceChanges _changes = SourceChanges.Unknown;
    private volatile Tuple<SourceChanges, IReadOnlyList<WrittenLine>>? _written;

    public LiveGraphStore(IGraphStore graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _graph = graph;
    }

    /// <summary>What the last <see cref="RefreshAsync"/> found.</summary>
    public SourceChanges Changes => _changes;

    /// <summary>Looks at the files again. Called once per tool call, before the query runs.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default) =>
        _changes = await _reader.ReadAsync(_graph, cancellationToken).ConfigureAwait(false);

    /// <summary>Whether the graph was built or updated again since the last <see cref="RefreshAsync"/>.</summary>
    public async Task<bool> IsAnotherBuildAsync(CancellationToken cancellationToken = default) =>
        _reader.Build is { } seen && seen != SourceChangeReader.BuildOf(await _graph.GetMetaAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>The lines that are new or changed since the graph was built, read once for each state of the files.</summary>
    internal async Task<IReadOnlyList<WrittenLine>> LinesWrittenSinceAsync(CancellationToken cancellationToken)
    {
        var changes = _changes;
        if (_written is { } known && ReferenceEquals(known.Item1, changes))
        {
            return known.Item2;
        }

        var nodes = await GetNodesInFilesAsync([.. changes.Files.Keys], cancellationToken).ConfigureAwait(false);
        var lines = LinesWrittenSince.Read(changes, nodes.ToLookup(static n => n.FilePath!, StringComparer.Ordinal));
        _written = Tuple.Create(changes, lines);
        return lines;
    }

    public async Task<IReadOnlyList<SymbolNode>> GetNodesInFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesInFilesAsync(paths, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByFqnAsync(string fqn, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByNameAsync(string name, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByNameInAnyCaseAsync(string name, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesByNameInAnyCaseAsync(name, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByKindAsync(NodeKind kind, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetNodesByKindAsync(kind, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> FindNodesAsync(string pattern, int limit = 50, int offset = 0, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.FindNodesAsync(pattern, limit, offset, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<SymbolNode>> GetUnreferencedNodesAsync(
        IReadOnlyCollection<NodeKind> kinds, IReadOnlyCollection<string> accessibilities, CancellationToken cancellationToken = default) =>
        Nodes(await _graph.GetUnreferencedNodesAsync(kinds, accessibilities, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        string startId, EdgeDirection direction, int maxDepth = 5, int maxResults = 500, CancellationToken cancellationToken = default) =>
        Reached(await _graph.TraverseAsync(startId, direction, maxDepth, maxResults, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        IReadOnlyCollection<string> startIds, EdgeDirection direction, int maxDepth = 5, int maxResults = 500, CancellationToken cancellationToken = default) =>
        Reached(await _graph.TraverseAsync(startIds, direction, maxDepth, maxResults, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        string nodeId, EdgeDirection direction, RelationshipKind? kind = null, CancellationToken cancellationToken = default) =>
        await EdgesAsync(await _graph.GetEdgesAsync(nodeId, direction, kind, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        IReadOnlyCollection<string> nodeIds, EdgeDirection direction, RelationshipKind kind, CancellationToken cancellationToken = default) =>
        await EdgesAsync(await _graph.GetEdgesAsync(nodeIds, direction, kind, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>As the last analysis has them: which of them an edit removed is known by their places, and nobody asks for those here.</summary>
    public Task<IReadOnlyList<(string SourceId, string TargetId)>> GetEdgeEndsAsync(
        IReadOnlyCollection<string> nodeIds, EdgeDirection direction, IReadOnlyCollection<RelationshipKind> kinds, CancellationToken cancellationToken = default) =>
        _graph.GetEdgeEndsAsync(nodeIds, direction, kinds, cancellationToken);

    public async Task<IReadOnlyList<ExternalCall>> GetExternalCallsAsync(string prefix, CancellationToken cancellationToken = default) =>
        Facts(await _graph.GetExternalCallsAsync(prefix, cancellationToken).ConfigureAwait(false), static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    public async Task<IReadOnlyList<DiRegistration>> GetDiRegistrationsAsync(CancellationToken cancellationToken = default) =>
        Facts(await _graph.GetDiRegistrationsAsync(cancellationToken).ConfigureAwait(false), static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    public async Task<IReadOnlyList<AttributeUsage>> GetAttributeUsagesAsync(string attributeFqn, CancellationToken cancellationToken = default) =>
        Facts(await _graph.GetAttributeUsagesAsync(attributeFqn, cancellationToken).ConfigureAwait(false), static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    public async Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(string typeId, CancellationToken cancellationToken = default) =>
        Bases(await _graph.GetExternalBasesAsync(typeId, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(IReadOnlyCollection<string> typeIds, CancellationToken cancellationToken = default) =>
        Bases(await _graph.GetExternalBasesAsync(typeIds, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<ExternalBase>> FindExternalBaseUsesAsync(string fqn, CancellationToken cancellationToken = default) =>
        Bases(await _graph.FindExternalBaseUsesAsync(fqn, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<Disclosure>> GetDisclosuresAsync(string kind, CancellationToken cancellationToken = default) =>
        Facts(await _graph.GetDisclosuresAsync(kind, cancellationToken).ConfigureAwait(false), static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    public async Task<IReadOnlyList<MappingPair>> GetMappingPairsFromTypeAsync(string sourceTypeId, CancellationToken cancellationToken = default) =>
        Facts(await _graph.GetMappingPairsFromTypeAsync(sourceTypeId, cancellationToken).ConfigureAwait(false), static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    // What follows names no place in a file, or belongs to a writer.
    public IDisposable KeepOpen() => _graph.KeepOpen();

    public Task InitializeAsync(CancellationToken cancellationToken = default) => _graph.InitializeAsync(cancellationToken);

    public Task SaveAsync(CodeGraph graph, IEnumerable<FileRecord> files, IReadOnlyDictionary<string, string> meta, CancellationToken cancellationToken = default) =>
        _graph.SaveAsync(graph, files, meta, cancellationToken);

    public Task ReplaceEdgesAsync(
        RelationshipKind kind, IEnumerable<RelationshipEdge> edges, IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null, CancellationToken cancellationToken = default) =>
        _graph.ReplaceEdgesAsync(kind, edges, meta, removedMetaKeys, cancellationToken);

    public Task ReplaceNodesAsync(
        IReadOnlyCollection<NodeKind> kinds, IEnumerable<SymbolNode> nodes, IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null, CancellationToken cancellationToken = default) =>
        _graph.ReplaceNodesAsync(kinds, nodes, meta, removedMetaKeys, cancellationToken);

    public Task ReplaceFrontendFilesAsync(IReadOnlyCollection<FileRecord> files, CancellationToken cancellationToken = default) =>
        _graph.ReplaceFrontendFilesAsync(files, cancellationToken);

    public Task<CodeGraph> LoadGraphAsync(CancellationToken cancellationToken = default) => _graph.LoadGraphAsync(cancellationToken);

    public Task<IReadOnlyDictionary<(string From, string To), int>> CountEdgesBetweenAsync(
        Func<SymbolNode, string?> containerOf, CancellationToken cancellationToken = default) =>
        _graph.CountEdgesBetweenAsync(containerOf, cancellationToken);

    public Task<int> CountNodesAsync(string pattern, CancellationToken cancellationToken = default) => _graph.CountNodesAsync(pattern, cancellationToken);

    public Task<GraphStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => _graph.GetStatisticsAsync(cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetMetaAsync(CancellationToken cancellationToken = default) => _graph.GetMetaAsync(cancellationToken);

    public Task<IReadOnlyList<(string Namespace, int Pairs)>> GetExternalNamespacesAsync(CancellationToken cancellationToken = default) =>
        _graph.GetExternalNamespacesAsync(cancellationToken);

    public Task<IReadOnlyList<(string AttributeFqn, int Count)>> GetAttributeSummaryAsync(CancellationToken cancellationToken = default) =>
        _graph.GetAttributeSummaryAsync(cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetFileHashesAsync(CancellationToken cancellationToken = default) => _graph.GetFileHashesAsync(cancellationToken);

    public Task<IReadOnlyList<FileRecord>> GetSourceFilesAsync(CancellationToken cancellationToken = default) => _graph.GetSourceFilesAsync(cancellationToken);

    public Task<IReadOnlyList<FileRecord>> GetFileLinesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) =>
        _graph.GetFileLinesAsync(paths, cancellationToken);

    public ValueTask DisposeAsync() => _graph.DisposeAsync();

    /// <summary>The name a symbol is declared under in its file, or null when its text is not a name (an operator, a route, a call site).</summary>
    internal static string? WrittenName(SymbolNode node)
    {
        string name = node.Kind == NodeKind.Constructor ? ConstructedType(node.Fqn) : node.Name;
        return name.Length > 0 && !name.StartsWith("op_", StringComparison.Ordinal) && name.All(static c => char.IsLetterOrDigit(c) || c is '_' or '$') ? name : null;
    }

    /// <summary>"Ns.Order.Order(int)" → "Order".</summary>
    private static string ConstructedType(string fqn)
    {
        string name = fqn.Split('(')[0];
        return name[(name.LastIndexOf('.') + 1)..];
    }

    private LineMap? LinesOf(string? file) => file is not null && _changes.Files.TryGetValue(file, out var changed) ? changed.Lines : null;

    private IReadOnlyList<SymbolNode> Nodes(IReadOnlyList<SymbolNode> nodes) =>
        _changes.Files.Count == 0 ? nodes : [.. nodes.Select(Node)];

    private IReadOnlyList<ReachableNode> Reached(IReadOnlyList<ReachableNode> nodes) =>
        _changes.Files.Count == 0 ? nodes : [.. nodes.Select(r => r with { Node = Node(r.Node) })];

    private SymbolNode Node(SymbolNode node)
    {
        if (node.Span is not { } span || LinesOf(node.FilePath) is not { } lines)
        {
            return node;
        }

        return node with
        {
            Span = WrittenName(node) is { } name
                ? lines.Declaration(span, name) ?? Gone
                : lines.Nearest(span.Start) is { } start ? new SourceSpan(start, Math.Max(start, lines.Nearest(span.End) ?? start)) : Gone,
        };
    }

    private async Task<IReadOnlyList<RelationshipEdge>> EdgesAsync(IReadOnlyList<RelationshipEdge> edges, CancellationToken cancellationToken)
    {
        if (_changes.Files.Count == 0)
        {
            return edges;
        }

        var moved = new List<RelationshipEdge>(edges.Count);
        var edited = new List<(RelationshipEdge Edge, int Index)>();
        foreach (var edge in edges)
        {
            if (edge.Location is not { } location || LinesOf(location.FilePath) is not { } lines)
            {
                moved.Add(edge);
            }
            else if (edge.MoreSpans.All(at => lines.Offset(at) is not null) && lines.Offset(location.SpanStart) is { } at)
            {
                moved.Add(edge with { Location = location with { SpanStart = at }, MoreSpans = [.. edge.MoreSpans.Select(m => lines.Offset(m)!.Value)] });
            }
            else
            {
                edited.Add((edge, moved.Count));
                moved.Add(edge with { Location = null, MoreSpans = [] });
            }
        }

        if (edited.Count == 0)
        {
            return moved;
        }

        // The line of a reference was edited: it is still there when the code that made it still names the target.
        var ends = (await GetNodesByIdsAsync(edited.SelectMany(static e => new[] { e.Edge.SourceId, e.Edge.TargetId }).Distinct(), cancellationToken).ConfigureAwait(false))
            .ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var deleted = new HashSet<int>();
        foreach (var (edge, index) in edited)
        {
            var location = edge.Location!.Value;
            if (!ends.TryGetValue(edge.SourceId, out var source) || !ends.TryGetValue(edge.TargetId, out var target))
            {
                continue;
            }

            // The other lines first: what an edit did to one reference says nothing about the rest.
            var lines = LinesOf(location.FilePath)!;
            string? name = WrittenName(target);
            int[] still = [.. edge.Locations.Select(l => lines.Offset(l.SpanStart) ?? (name is null ? -1 : lines.IndexInReplacement(name, l.SpanStart))).Where(static at => at >= 0).Distinct().Order()];
            if (still.Length > 0)
            {
                moved[index] = edge with { Location = location with { SpanStart = still[0] }, MoreSpans = still[1..] };
                continue;
            }

            if (name is null)
            {
                continue;
            }

            // None of them is left: the code around them can be there under another name.
            int found = -1;
            if (source.Span is { } within && within != Gone && string.Equals(source.FilePath, location.FilePath, StringComparison.Ordinal))
            {
                found = lines.IndexOfReference(name, within);
            }

            if (found >= 0)
            {
                moved[index] = edge with { Location = location with { SpanStart = found }, MoreSpans = [] };
            }
            else if (!edge.IsImplicit && target.Kind is NodeKind.Method or NodeKind.Property or NodeKind.Field or NodeKind.EnumMember)
            {
                // A member is used by its name. A type often is not ("new()", a lambda's parameter), and an
                // import can rename what it brings in, so for those the reference stays, without a place.
                deleted.Add(index);
            }
        }

        return deleted.Count == 0 ? moved : [.. moved.Where((_, i) => !deleted.Contains(i))];
    }

    private IReadOnlyList<ExternalBase> Bases(IReadOnlyList<ExternalBase> bases) =>
        Facts(bases, static f => (f.FilePath, f.SpanStart), static (f, at) => f with { SpanStart = at });

    /// <summary>Facts whose line was removed are dropped; one whose line was edited stays, at what replaced it.</summary>
    private IReadOnlyList<T> Facts<T>(IReadOnlyList<T> facts, Func<T, (string File, int At)> placeOf, Func<T, int, T> moveTo)
        where T : class
    {
        if (_changes.Files.Count == 0)
        {
            return facts;
        }

        var moved = new List<T>(facts.Count);
        foreach (var fact in facts)
        {
            var (file, at) = placeOf(fact);
            if (LinesOf(file) is not { } lines)
            {
                moved.Add(fact);
            }
            else if (lines.Nearest(at) is { } now)
            {
                moved.Add(moveTo(fact, now));
            }
        }

        return moved;
    }
}
