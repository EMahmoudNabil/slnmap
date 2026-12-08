using Slnmap.Core.Storage;

namespace Slnmap.Core.Provenance;

/// <summary>Which producer's git state a set of meta keys describes.</summary>
public enum ProvenanceSide
{
    /// <summary>The repository containing the solution, recorded by <c>analyze</c>.</summary>
    Backend,

    /// <summary>The repository containing the frontend root, recorded by <c>analyze-ts</c>.</summary>
    Frontend,
}

/// <summary>
/// Stores and reads a graph's git provenance in the <c>meta</c> table (issue S-011): which commit,
/// branch and dirty state <c>analyze</c> / <c>analyze-ts</c> last ran on. The four keys of a side
/// are always written or removed together, so they never mix two runs.
/// </summary>
public static class GraphProvenance
{
    private const string True = "true";
    private const string False = "false";

    /// <summary>
    /// Reads the git state of the repository containing <paramref name="directory"/> and records it
    /// into <paramref name="meta"/> for <paramref name="side"/>, replacing what an earlier run
    /// recorded there. When git has nothing to say (not a repository, git missing or failing) the
    /// side's keys are removed — an old commit must not outlive the run that recorded it — and the
    /// call returns <see langword="null"/>. Never fails the caller's run: only cancellation of
    /// <paramref name="cancellationToken"/> escapes.
    /// </summary>
    public static async Task<GitProvenance?> RecordAsync(
        IDictionary<string, string> meta,
        ProvenanceSide side,
        IGitReader git,
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(git);

        GitProvenance? provenance;
        try
        {
            provenance = await git.ReadAsync(directory, includeDirty: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            provenance = null;
        }

        Write(meta, side, provenance);
        return provenance;
    }

    /// <summary>Replaces <paramref name="side"/>'s keys in <paramref name="meta"/>; <see langword="null"/> removes them.</summary>
    public static void Write(IDictionary<string, string> meta, ProvenanceSide side, GitProvenance? provenance)
    {
        ArgumentNullException.ThrowIfNull(meta);
        var keys = Keys(side);
        meta.Remove(keys.Commit);
        meta.Remove(keys.Branch);
        meta.Remove(keys.Dirty);
        meta.Remove(keys.RepoRoot);
        if (provenance is null)
        {
            return;
        }

        meta[keys.Commit] = provenance.Commit;
        meta[keys.RepoRoot] = provenance.RepoRoot;
        if (provenance.Branch is not null)
        {
            meta[keys.Branch] = provenance.Branch;
        }

        if (provenance.Dirty is { } dirty)
        {
            meta[keys.Dirty] = dirty ? True : False;
        }
    }

    /// <summary>
    /// What <paramref name="side"/>'s last run recorded, or <see langword="null"/> when it recorded
    /// nothing (no git at the time, or a graph written before provenance existed).
    /// </summary>
    public static GitProvenance? Read(IReadOnlyDictionary<string, string> meta, ProvenanceSide side)
    {
        ArgumentNullException.ThrowIfNull(meta);
        var keys = Keys(side);
        if (!meta.TryGetValue(keys.Commit, out var commit) || string.IsNullOrWhiteSpace(commit)
            || !meta.TryGetValue(keys.RepoRoot, out var repoRoot) || string.IsNullOrWhiteSpace(repoRoot))
        {
            return null;
        }

        bool? dirty = meta.TryGetValue(keys.Dirty, out var dirtyRaw)
            ? dirtyRaw switch
            {
                True => true,
                False => false,
                _ => null,
            }
            : null;
        return new GitProvenance(repoRoot, commit, meta.GetValueOrDefault(keys.Branch), dirty);
    }

    private static (string Commit, string Branch, string Dirty, string RepoRoot) Keys(ProvenanceSide side) => side switch
    {
        ProvenanceSide.Backend => (MetaKeys.GitCommit, MetaKeys.GitBranch, MetaKeys.GitDirty, MetaKeys.GitRepoRoot),
        ProvenanceSide.Frontend => (MetaKeys.FrontendGitCommit, MetaKeys.FrontendGitBranch, MetaKeys.FrontendGitDirty, MetaKeys.FrontendGitRepoRoot),
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null),
    };
}
