namespace Slnmap.Core.Provenance;

/// <summary>What happened to a file between a commit and the work tree.</summary>
public enum GitChangeKind
{
    Edited,

    /// <summary>Added since, or not tracked yet.</summary>
    Added,

    Deleted,
}

/// <summary>Lines of a file as it is now that are not the ones of the commit.</summary>
/// <param name="First">1-based; with a <paramref name="Count"/> of 0, the line after which something was removed (0 = at the top).</param>
/// <param name="Count">How many lines; 0 when lines were only removed.</param>
/// <param name="Removed">The lines that were there before, the ones others took the place of included.</param>
public sealed record GitChangedLines(int First, int Count, IReadOnlyList<string> Removed);

/// <summary>A file that is not what it was in the commit.</summary>
/// <param name="Path">From the root of the repository, with forward slashes.</param>
/// <param name="Kind">What happened to it.</param>
/// <param name="Lines">Which lines; empty for an added or deleted file, and for one that is not source code.</param>
public sealed record GitChangedFile(string Path, GitChangeKind Kind, IReadOnlyList<GitChangedLines> Lines);

/// <summary>The work tree, uncommitted and untracked files included, compared with a commit.</summary>
/// <param name="Root">The root of the work tree.</param>
/// <param name="Commit">The commit compared with: where HEAD left the branch asked for, or HEAD itself.</param>
/// <param name="Files">Every file that differs, by path.</param>
public sealed record GitChanges(string Root, string Commit, IReadOnlyList<GitChangedFile> Files);
