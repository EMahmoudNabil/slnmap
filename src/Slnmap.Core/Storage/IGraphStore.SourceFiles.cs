namespace Slnmap.Core.Storage;

/// <summary>What the graph knows about the files it was built from.</summary>
public partial interface IGraphStore
{
    /// <summary>
    /// Every file the graph was built from, the frontend's included, without <see cref="FileRecord.Lines"/>.
    /// The frontend's are missing from a graph built before they were recorded.
    /// </summary>
    Task<IReadOnlyList<FileRecord>> GetSourceFilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Every symbol declared in one of <paramref name="paths"/>.</summary>
    Task<IReadOnlyList<Graph.SymbolNode>> GetNodesInFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>The records of <paramref name="paths"/> that have line fingerprints, with them.</summary>
    Task<IReadOnlyList<FileRecord>> GetFileLinesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces what is recorded of the frontend's files (the ones <see cref="SaveAsync"/> was not given),
    /// in place. A later <see cref="SaveAsync"/> keeps them as long as the graph has a node in the file.
    /// </summary>
    Task ReplaceFrontendFilesAsync(IReadOnlyCollection<FileRecord> files, CancellationToken cancellationToken = default);
}
