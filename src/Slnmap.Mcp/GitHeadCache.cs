using Slnmap.Core.Provenance;

namespace Slnmap.Mcp;

/// <summary>
/// The current HEAD of a repository, re-read at most once per <see cref="DefaultDuration"/>: the
/// stale-graph check runs on every tool call, and a git process per call would cost more than the
/// query itself. One instance is shared by every tool of a server. Concurrent callers share one
/// in-flight read; a failed read (<see langword="null"/>) is cached for the same time.
/// </summary>
public sealed class GitHeadCache
{
    /// <summary>How long a HEAD read is reused: short enough that a checkout shows within seconds.</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(5);

    private readonly IGitReader _reader;
    private readonly TimeProvider _time;
    private readonly TimeSpan _duration;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset ReadAt, Lazy<Task<GitProvenance?>> Head)> _entries = new(StringComparer.Ordinal);

    public GitHeadCache(IGitReader reader, TimeProvider? time = null, TimeSpan? duration = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _reader = reader;
        _time = time ?? TimeProvider.System;
        _duration = duration ?? DefaultDuration;
    }

    /// <summary>HEAD (commit and branch, no dirty flag) of the repository at <paramref name="repoRoot"/>, or <see langword="null"/> when git can't tell.</summary>
    public Task<GitProvenance?> GetHeadAsync(string repoRoot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repoRoot);
        Lazy<Task<GitProvenance?>> head;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_entries.TryGetValue(repoRoot, out var entry) || now - entry.ReadAt >= _duration)
            {
                // Not tied to one caller's token: the read is shared, and bounded by its own timeout.
                entry = (now, new Lazy<Task<GitProvenance?>>(() => _reader.ReadAsync(repoRoot, includeDirty: false, CancellationToken.None)));
                _entries[repoRoot] = entry;
            }

            head = entry.Head;
        }

        return head.Value.WaitAsync(cancellationToken);
    }
}
