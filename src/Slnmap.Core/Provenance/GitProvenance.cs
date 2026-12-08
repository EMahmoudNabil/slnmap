namespace Slnmap.Core.Provenance;

/// <summary>
/// The git state of a repository at one moment: what a graph was built from (issue S-011), or
/// where HEAD is now. Without it, a graph built a week ago on another branch answers "no tests",
/// "unknown endpoint" or "no callers" with full confidence.
/// </summary>
/// <param name="RepoRoot">Absolute path of the repository's working-tree root.</param>
/// <param name="Commit">Full SHA of HEAD.</param>
/// <param name="Branch">Short branch name (e.g. <c>main</c>), or <see langword="null"/> on a detached HEAD.</param>
/// <param name="Dirty">
/// Whether the work tree had uncommitted changes — tracked or untracked files, the
/// <c>git status --porcelain</c> definition; <see langword="null"/> when it was not checked or git
/// could not tell in time.
/// </param>
public sealed record GitProvenance(string RepoRoot, string Commit, string? Branch, bool? Dirty)
{
    private const int ShortCommitLength = 12;

    /// <summary>The first 12 characters of <see cref="Commit"/>.</summary>
    public string ShortCommit => Commit.Length > ShortCommitLength ? Commit[..ShortCommitLength] : Commit;

    /// <summary>
    /// <c>"&lt;sha12&gt; on &lt;branch&gt;"</c> (or <c>"on detached HEAD"</c>), followed by
    /// <c>" (dirty)"</c> when <see cref="Dirty"/> is true.
    /// </summary>
    public string Describe() =>
        $"{ShortCommit} on {Branch ?? "detached HEAD"}{(Dirty == true ? " (dirty)" : string.Empty)}";

    /// <summary>Whether <paramref name="other"/> points at the same commit (SHAs compared case-insensitively).</summary>
    public bool SameCommitAs(GitProvenance other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Commit, other.Commit, StringComparison.OrdinalIgnoreCase);
    }
}
