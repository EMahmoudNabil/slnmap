using System.Text.Json;
using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Storage;

public sealed partial class SqliteGraphStore : IUpdatableGraphStore
{
    /// <summary>The tables of facts, each row owned by the file it was read from.</summary>
    private static readonly string[] FactTables =
        ["external_calls", "external_bases", "di_registrations", "attribute_usages", "mapping_pairs", "disclosures"];

    private const string LocatedEdge = """
        SELECT e.source_id, e.target_id, e.kind, e.span_start,
               CASE WHEN e.span_start IS NULL THEN NULL ELSE COALESCE(e.file, s.file) END,
               e.is_implicit, e.more_spans
        FROM edges e JOIN nodes s ON s.id = e.source_id
        """;

    public async Task<IReadOnlyList<RelationshipEdge>> GetEdgesOfFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TEMP TABLE w AS SELECT value AS file FROM json_each($paths);
            CREATE TEMP TABLE d AS SELECT id FROM nodes WHERE file IN (SELECT file FROM w);
            {LocatedEdge}
            WHERE e.kind <> 'Contains' AND e.source_id IN (SELECT id FROM d) AND (e.file IS NULL OR e.file IN (SELECT file FROM w))
            UNION ALL
            {LocatedEdge}
            WHERE e.kind <> 'Contains' AND e.file IN (SELECT file FROM w) AND e.source_id NOT IN (SELECT id FROM d)
            UNION ALL
            {LocatedEdge}
            WHERE e.kind = 'Contains' AND e.target_id IN (SELECT id FROM d);
            """;
        command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths));
        var edges = new List<RelationshipEdge>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            edges.Add(new RelationshipEdge(reader.GetString(0), reader.GetString(1), ParseEnum<RelationshipKind>(reader.GetString(2)))
            {
                Location = !reader.IsDBNull(3) && !reader.IsDBNull(4) ? new EdgeLocation(reader.GetString(4), reader.GetInt32(3)) : null,
                IsImplicit = IsImplicit(reader, 5),
                MoreSpans = MoreSpansOf(reader, 6),
            });
        }

        return edges;
    }

    public async Task<IReadOnlyList<(string File, string NodeId)>> GetReferencesToAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (nodeIds.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT COALESCE(e.file, s.file), e.target_id
            FROM edges e JOIN nodes s ON s.id = e.source_id
            WHERE e.kind <> 'Contains' AND e.target_id IN (SELECT value FROM json_each($ids)) AND COALESCE(e.file, s.file) IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(nodeIds));
        var references = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add((reader.GetString(0), reader.GetString(1)));
        }

        return references;
    }

    public async Task<IReadOnlyList<SymbolNode>> GetNodesNamedAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags
            FROM nodes WHERE name IN (SELECT value FROM json_each($names));
            """;
        command.Parameters.AddWithValue("$names", JsonSerializer.Serialize(names));
        var nodes = new List<SymbolNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            nodes.Add(ReadNode(reader, hasV2Columns: true));
        }

        return nodes;
    }

    public async Task<IReadOnlyList<string>> GetFilesCallingLibraryMethodsAsync(IReadOnlySet<string> names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        var targets = new List<long>();
        var files = new List<string>();
        if (names.Count == 0)
        {
            return files;
        }

        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, fqn FROM external_targets;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // "System.Linq.Enumerable.Select<TSource, TResult>(...)" -> "Select"
                string path = reader.GetString(1).Split('(')[0];
                int generic = path.EndsWith('>') ? path.LastIndexOf('<') : -1;
                path = generic < 0 ? path : path[..generic];
                if (names.Contains(path[(path.LastIndexOf('.') + 1)..]))
                {
                    targets.Add(reader.GetInt64(0));
                }
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT DISTINCT file FROM external_calls WHERE target_id IN (SELECT value FROM json_each($targets));";
            command.Parameters.AddWithValue("$targets", JsonSerializer.Serialize(targets));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                files.Add(reader.GetString(0));
            }
        }

        return files;
    }

    public async Task<CodeGraph> GetFactsOfFilesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var graph = new CodeGraph();
        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);

        // The readers of a full load, pointed at the rows of these files: a temp view hides the table of its name.
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TEMP TABLE w AS SELECT value AS file FROM json_each($paths);"
                + string.Concat(FactTables.Select(static t => $"CREATE TEMP VIEW {t} AS SELECT * FROM main.{t} WHERE file IN (SELECT file FROM w);"));
            command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await LoadFactsAsync(connection, graph, cancellationToken).ConfigureAwait(false);
        return graph;
    }

    public async Task<byte[]?> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        if (!await HasTableAsync(connection, "projects", cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content FROM projects WHERE id = 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    public async Task SaveProjectsAsync(byte[] projects, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projects);
        await using var connection = await OpenForPartialWriteAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginPartialWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO projects (id, content) VALUES (1, $content);";
        command.Parameters.AddWithValue("$content", projects);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ApplyAsync(GraphPatch patch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await using var connection = await OpenForPartialWriteAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginPartialWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT value FROM meta WHERE key = $key;";
            command.Parameters.AddWithValue("$key", MetaKeys.LastAnalyzed);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string != patch.LastAnalyzed)
            {
                return false;
            }
        }

        async Task RunAsync<T>(string sql, IEnumerable<T> rows, params (string Name, SqliteType Type, Func<T, object?> Value)[] columns)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            var parameters = columns.Select(c => command.Parameters.Add(c.Name, c.Type)).ToArray();
            foreach (var row in rows)
            {
                for (int i = 0; i < columns.Length; i++)
                {
                    parameters[i].Value = columns[i].Value(row) ?? DBNull.Value;
                }

                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await RunAsync("DELETE FROM edges WHERE source_id = $source AND target_id = $target AND kind = $kind;", patch.RemovedEdges,
            ("$source", SqliteType.Text, static e => e.SourceId), ("$target", SqliteType.Text, static e => e.TargetId), ("$kind", SqliteType.Text, static e => e.Kind.ToString())).ConfigureAwait(false);
        await RunAsync("DELETE FROM nodes WHERE id = $id; DELETE FROM edges WHERE source_id = $id; DELETE FROM edges WHERE target_id = $id;", patch.RemovedNodes,
            ("$id", SqliteType.Text, static id => id)).ConfigureAwait(false);

        // An edge without a file is in its source node's file: when that node moves to another file, the edge stays where it is.
        await RunAsync("""
            UPDATE edges SET file = (SELECT n.file FROM nodes n WHERE n.id = $id)
            WHERE source_id = $id AND file IS NULL AND span_start IS NOT NULL
              AND (SELECT n.file FROM nodes n WHERE n.id = $id) IS NOT $file;
            INSERT OR REPLACE INTO nodes (id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags)
            VALUES ($id, $kind, $name, $fqn, $file, $start, $end, $accessibility, $flags);
            """, patch.Nodes,
            ("$id", SqliteType.Text, static n => n.Id), ("$kind", SqliteType.Text, static n => n.Kind.ToString()), ("$name", SqliteType.Text, static n => n.Name),
            ("$fqn", SqliteType.Text, static n => n.Fqn), ("$file", SqliteType.Text, static n => n.FilePath),
            ("$start", SqliteType.Integer, static n => n.Span?.Start), ("$end", SqliteType.Integer, static n => n.Span?.End),
            ("$accessibility", SqliteType.Text, static n => n.Accessibility), ("$flags", SqliteType.Text, static n => n.MemberFlags)).ConfigureAwait(false);
        await RunAsync("""
            INSERT OR REPLACE INTO edges (source_id, target_id, kind, file, span_start, is_implicit, more_spans)
            SELECT $source, $target, $kind, CASE WHEN $file IS (SELECT n.file FROM nodes n WHERE n.id = $source) THEN NULL ELSE $file END, $start, $implicit, $more
            WHERE EXISTS (SELECT 1 FROM nodes WHERE id = $source) AND EXISTS (SELECT 1 FROM nodes WHERE id = $target);
            """, patch.Edges,
            ("$source", SqliteType.Text, static e => e.SourceId), ("$target", SqliteType.Text, static e => e.TargetId), ("$kind", SqliteType.Text, static e => e.Kind.ToString()),
            ("$file", SqliteType.Text, static e => e.Location?.FilePath), ("$start", SqliteType.Integer, static e => e.Location?.SpanStart),
            ("$implicit", SqliteType.Integer, static e => e.IsImplicit ? 1 : null), ("$more", SqliteType.Text, static e => MoreSpansText(e))).ConfigureAwait(false);

        await RunAsync(string.Concat(FactTables.Select(static t => $"DELETE FROM {t} WHERE file = $file;")), patch.Files.Concat(patch.RemovedFiles),
            ("$file", SqliteType.Text, static f => f)).ConfigureAwait(false);
        await InsertFactsAsync(connection, transaction, patch.Facts, cancellationToken).ConfigureAwait(false);

        await RunAsync("DELETE FROM files WHERE path = $path; DELETE FROM file_lines WHERE path = $path;", patch.RemovedFiles.Concat(patch.Records.Select(static r => r.Path)),
            ("$path", SqliteType.Text, static p => p)).ConfigureAwait(false);
        await RunAsync("INSERT INTO files (path, content_hash) VALUES ($path, $hash);", patch.Records,
            ("$path", SqliteType.Text, static r => r.Path), ("$hash", SqliteType.Text, static r => r.ContentHash)).ConfigureAwait(false);
        await InsertFileLinesAsync(connection, transaction, patch.Records, cancellationToken).ConfigureAwait(false);

        // Bottom up: a namespace is empty when it contains nothing, or only empty namespaces.
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TEMP TABLE IF NOT EXISTS empty_namespaces (id TEXT PRIMARY KEY);
                DELETE FROM empty_namespaces;
                INSERT INTO empty_namespaces SELECT n.id FROM nodes n
                WHERE n.kind = 'Namespace' AND NOT EXISTS (SELECT 1 FROM edges e WHERE e.source_id = n.id AND e.kind = 'Contains');
                DELETE FROM edges WHERE target_id IN (SELECT id FROM empty_namespaces);
                DELETE FROM nodes WHERE id IN (SELECT id FROM empty_namespaces);
                SELECT COUNT(*) FROM empty_namespaces;
                """;
            while (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) > 0)
            {
                // Its parent can be empty now.
            }
        }

        await UpsertMetaAsync(connection, transaction, patch.Meta, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
