using Microsoft.Data.Sqlite;

namespace Slnmap.Storage;

/// <summary>
/// One connection for the reads of one answer. A connection starts with an empty page cache, and an answer
/// can take hundreds of small reads: opened for each, most of the time went into reading the same pages again.
/// It is closed with the answer, not kept for the next one, because an analysis replaces the file and Windows
/// refuses that while the file is open.
/// </summary>
public sealed partial class SqliteGraphStore
{
    /// <summary>In KiB. SQLite takes it page by page as an answer needs it, and gives it back with the connection.</summary>
    private const int KeptCacheSize = 64 * 1024;

    private readonly AsyncLocal<KeptOpen?> _kept = new();
    private int _connectionsOpened;

    /// <summary>How many connections the reads of this store have opened.</summary>
    internal int ConnectionsOpened => _connectionsOpened;

    /// <inheritdoc/>
    /// <remarks>Not async: what an async method sets in an <see cref="AsyncLocal{T}"/> is gone when it returns.</remarks>
    public IDisposable KeepOpen()
    {
        var kept = new KeptOpen(this, _kept.Value);
        if (kept.Outer is null)
        {
            _kept.Value = kept;
        }

        return kept;
    }

    /// <summary>A connection to read with: the one that is kept open, or one of its own.</summary>
    private async Task<ReadConnection> OpenForReadAsync(CancellationToken cancellationToken)
    {
        var kept = _kept.Value;
        if (kept?.Take() is { } idle)
        {
            return new ReadConnection(idle, kept);
        }

        var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _connectionsOpened);
        if (kept is not null)
        {
            await ExecuteAsync(connection, $"PRAGMA cache_size = -{KeptCacheSize};", cancellationToken).ConfigureAwait(false);
        }

        return new ReadConnection(connection, kept);
    }

    /// <summary>A connection for as long as one read takes; it goes back to where it came from.</summary>
    private readonly struct ReadConnection(SqliteConnection connection, KeptOpen? kept) : IAsyncDisposable
    {
        public SqliteConnection Connection { get; } = connection;

        public ValueTask DisposeAsync() =>
            kept?.GiveBack(Connection) == true ? ValueTask.CompletedTask : Connection.DisposeAsync();
    }

    /// <summary>
    /// The connections one answer has opened and does not use at the moment: one, or as many as it reads with at
    /// the same time. Work that was started during the answer and goes on after it finds this closed, and opens
    /// its own.
    /// </summary>
    private sealed class KeptOpen(SqliteGraphStore store, KeptOpen? current) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Stack<SqliteConnection> _idle = new();
        private bool _closed;

        /// <summary>The answer this one is part of; its connections are used, and closed with it.</summary>
        public KeptOpen? Outer { get; } = current is { _closed: false } ? current : null;

        public SqliteConnection? Take()
        {
            lock (_gate)
            {
                return _closed || !_idle.TryPop(out var connection) ? null : connection;
            }
        }

        /// <summary>False when the answer is over: the caller closes the connection.</summary>
        public bool GiveBack(SqliteConnection connection)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return false;
                }

                _idle.Push(connection);
                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                while (_idle.TryPop(out var connection))
                {
                    connection.Dispose();
                }
            }

            if (ReferenceEquals(store._kept.Value, this))
            {
                store._kept.Value = null;
            }
        }
    }
}
