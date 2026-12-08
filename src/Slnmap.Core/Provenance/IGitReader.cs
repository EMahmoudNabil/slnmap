namespace Slnmap.Core.Provenance;

/// <summary>Reads the git state of the repository containing a directory.</summary>
public interface IGitReader
{
    /// <summary>
    /// HEAD's commit and branch of the repository containing <paramref name="directory"/>, and —
    /// when <paramref name="includeDirty"/> — whether its work tree has uncommitted changes.
    /// Returns <see langword="null"/> when the directory is not inside a git work tree, the
    /// repository has no commit yet, git is not installed, or git fails or times out. Never throws,
    /// except <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/>
    /// is cancelled.
    /// </summary>
    Task<GitProvenance?> ReadAsync(string directory, bool includeDirty, CancellationToken cancellationToken = default);
}
