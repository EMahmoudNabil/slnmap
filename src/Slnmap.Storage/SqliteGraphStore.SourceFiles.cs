using System.Text.Json;
using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Storage;

/// <summary>The line fingerprints of the files the graph was built from (<c>file_lines</c>).</summary>
public sealed partial class SqliteGraphStore
{
    private const string FileLinesTable = "file_lines";

    public async Task<IReadOnlyList<FileRecord>> GetSourceFilesAsync(CancellationToken cancellationToken = default)
    {
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = await HasTableAsync(connection, FileLinesTable, cancellationToken).ConfigureAwait(false)
            ? """
              SELECT path, content_hash FROM files
              UNION ALL
              SELECT path, content_hash FROM file_lines WHERE path NOT IN (SELECT path FROM files);
              """
            : "SELECT path, content_hash FROM files;";
        return await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SymbolNode>> GetNodesInFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return [];
        }

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id, kind, name, fqn, file, span_start, span_end{(hasV2Columns ? ", accessibility, member_flags" : string.Empty)} "
            + "FROM nodes WHERE file IN (SELECT value FROM json_each($paths));";
        command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths));
        var nodes = new List<SymbolNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            nodes.Add(ReadNode(reader, hasV2Columns));
        }

        return nodes;
    }

    public async Task<IReadOnlyList<FileRecord>> GetFileLinesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (paths.Count == 0 || !await HasTableAsync(connection, FileLinesTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, content_hash, lines FROM file_lines WHERE path IN (SELECT value FROM json_each($paths));";
        command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths));
        return await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplaceFrontendFilesAsync(IReadOnlyCollection<FileRecord> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        await using var connection = await OpenForPartialWriteAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginPartialWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM file_lines WHERE path NOT IN (SELECT path FROM files);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertFileLinesAsync(connection, transaction, files, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The frontend records of the database a save is about to replace: a save is given the C# files only,
    /// and carries the frontend's nodes over, so it carries what is known of their files too.
    /// </summary>
    private async Task<IReadOnlyList<FileRecord>> FrontendFilesToKeepAsync(CodeGraph graph, CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath))
        {
            return [];
        }

        try
        {
            await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
            if (!await HasTableAsync(connection, FileLinesTable, cancellationToken).ConfigureAwait(false))
            {
                return [];
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, content_hash, lines FROM file_lines WHERE path NOT IN (SELECT path FROM files);";
            var records = await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
            var used = graph.Nodes.Select(static n => n.FilePath).OfType<string>().ToHashSet(StringComparer.Ordinal);
            return [.. records.Where(r => used.Contains(r.Path))];
        }
        catch (SqliteException)
        {
            // Not a readable graph: the save replaces it, and there is nothing to keep.
            return [];
        }
    }

    private static async Task InsertFileLinesAsync(
        SqliteConnection connection, SqliteTransaction transaction, IEnumerable<FileRecord> files, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO file_lines (path, content_hash, lines) VALUES ($path, $hash, $lines);";
        var path = command.Parameters.Add("$path", SqliteType.Text);
        var hash = command.Parameters.Add("$hash", SqliteType.Text);
        var lines = command.Parameters.Add("$lines", SqliteType.Blob);
        await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
        foreach (var record in files.Where(static f => f.Lines is not null))
        {
            path.Value = record.Path;
            hash.Value = record.ContentHash;
            lines.Value = record.Lines;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<FileRecord>> ReadRecordsAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var records = new List<FileRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new FileRecord(reader.GetString(0), reader.GetString(1), reader.FieldCount > 2 ? reader.GetFieldValue<byte[]>(2) : null));
        }

        return records;
    }
}
