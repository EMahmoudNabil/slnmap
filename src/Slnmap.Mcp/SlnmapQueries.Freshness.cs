using Slnmap.Core.Provenance;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    /// <summary>
    /// The warning prefixed to every tool's answer when the repository's HEAD has moved off the
    /// commit the graph was built from — one line for the solution's repository, one
    /// for the frontend's when <c>analyze-ts</c> recorded a different one. A stale graph answers
    /// "no tests", "unknown endpoint" or "no callers" with full confidence, so like the not-restored
    /// note it qualifies every answer and is attached at the tool choke point.
    /// <see langword="null"/> when HEAD still matches, when nothing was recorded (no git at
    /// analysis time, an older graph), or when git can't read HEAD now.
    /// </summary>
    /// <param name="heads">Reads the current HEAD of a repository.</param>
    /// <param name="changes">
    /// What comparing the files themselves found. A side that was compared needs no guess from its commit:
    /// a moved HEAD whose files are all the same is not a stale graph, and the ones that differ are named by <see cref="ChangeNote"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    public async Task<string?> StaleGraphNoteAsync(GitHeadCache heads, SourceChanges? changes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(heads);
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        var backend = changes?.BackendChecked == true ? null : GraphProvenance.Read(meta, ProvenanceSide.Backend);
        var frontend = changes?.FrontendChecked == true ? null : GraphProvenance.Read(meta, ProvenanceSide.Frontend);

        // One repository, one commit for both producers: a single line names both re-runs.
        bool frontendSameAsBackend = backend is not null && frontend is not null
            && string.Equals(backend.RepoRoot, frontend.RepoRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && backend.SameCommitAs(frontend);

        var lines = new List<string>(2);
        if (backend is not null && await MovedHeadAsync(heads, backend, cancellationToken).ConfigureAwait(false) is { } backendHead)
        {
            string rerun = frontendSameAsBackend ? "'slnmap analyze' and 'slnmap analyze-ts'" : "'slnmap analyze'";
            lines.Add($"Warning: the graph was built at {backend.Describe()}; HEAD is now {backendHead.Describe()} — "
                + $"results may be stale (a missing caller, test or endpoint may just be newer than the graph). Re-run {rerun}.");
        }

        if (frontend is not null && !frontendSameAsBackend
            && await MovedHeadAsync(heads, frontend, cancellationToken).ConfigureAwait(false) is { } frontendHead)
        {
            lines.Add($"Warning: the frontend call sites were extracted at {frontend.Describe()}; that repository's HEAD is now "
                + $"{frontendHead.Describe()} — frontend results may be stale. Re-run 'slnmap analyze-ts'.");
        }

        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    /// <summary>The repository's current HEAD when it differs from <paramref name="recorded"/>; null when it matches or can't be read.</summary>
    private static async Task<GitProvenance?> MovedHeadAsync(GitHeadCache heads, GitProvenance recorded, CancellationToken cancellationToken)
    {
        var now = await heads.GetHeadAsync(recorded.RepoRoot, cancellationToken).ConfigureAwait(false);
        return now is not null && !now.SameCommitAs(recorded) ? now : null;
    }
}
