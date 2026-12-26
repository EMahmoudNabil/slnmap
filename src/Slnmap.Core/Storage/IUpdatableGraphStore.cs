using Slnmap.Core.Graph;

namespace Slnmap.Core.Storage;

/// <summary>What `slnmap update` reads and writes: the rows of a few files, without loading the graph.</summary>
public interface IUpdatableGraphStore : IGraphStore
{
    /// <summary>
    /// The edges that reading <paramref name="paths"/> produced: the references written in them, and what
    /// contains the symbols declared in them.
    /// </summary>
    Task<IReadOnlyList<RelationshipEdge>> GetEdgesOfFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>The files with a reference to one of <paramref name="nodeIds"/>, each with the ids it refers to.</summary>
    Task<IReadOnlyList<(string File, string NodeId)>> GetReferencesToAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken = default);

    /// <summary>The nodes with one of <paramref name="names"/> as their simple name.</summary>
    Task<IReadOnlyList<SymbolNode>> GetNodesNamedAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken = default);

    /// <summary>The files that call a method of a library with one of <paramref name="names"/>.</summary>
    Task<IReadOnlyList<string>> GetFilesCallingLibraryMethodsAsync(IReadOnlySet<string> names, CancellationToken cancellationToken = default);

    /// <summary>The facts read from <paramref name="paths"/>, as a graph without nodes and edges.</summary>
    Task<CodeGraph> GetFactsOfFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the difference in one transaction, then drops the namespaces that contain nothing any more.
    /// False, and nothing written, when the graph is not the one the difference was computed from.
    /// </summary>
    Task<bool> ApplyAsync(GraphPatch patch, CancellationToken cancellationToken = default);

    /// <summary>What was saved of the projects by <see cref="SaveProjectsAsync"/>, or null.</summary>
    Task<byte[]?> GetProjectsAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves how the projects are built, so that an update does not have to ask MSBuild. A full save drops it.</summary>
    Task SaveProjectsAsync(byte[] projects, CancellationToken cancellationToken = default);
}

/// <summary>The difference between the stored graph and the one of the files now.</summary>
public sealed record GraphPatch
{
    /// <summary>The <see cref="MetaKeys.LastAnalyzed"/> of the graph it was computed from.</summary>
    public required string? LastAnalyzed { get; init; }

    /// <summary>The files that were read again: their facts are replaced by <see cref="Facts"/>.</summary>
    public required IReadOnlyCollection<string> Files { get; init; }

    /// <summary>The files that are gone.</summary>
    public required IReadOnlyCollection<string> RemovedFiles { get; init; }

    public required IReadOnlyCollection<FileRecord> Records { get; init; }

    public required IReadOnlyCollection<SymbolNode> Nodes { get; init; }

    /// <summary>The ids of the nodes to drop, with every edge that touches them.</summary>
    public required IReadOnlyCollection<string> RemovedNodes { get; init; }

    public required IReadOnlyCollection<RelationshipEdge> Edges { get; init; }

    public required IReadOnlyCollection<RelationshipEdge> RemovedEdges { get; init; }

    public required CodeGraph Facts { get; init; }

    public required IReadOnlyDictionary<string, string> Meta { get; init; }

    public bool ChangesGraph => Nodes.Count + RemovedNodes.Count + Edges.Count + RemovedEdges.Count > 0;
}
