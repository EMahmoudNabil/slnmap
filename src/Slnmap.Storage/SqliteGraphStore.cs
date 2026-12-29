using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Storage;

/// <summary>
/// SQLite-backed <see cref="IGraphStore"/> using Microsoft.Data.Sqlite and raw SQL (no ORM).
/// See <see cref="SqliteSchema"/> for the schema.
/// </summary>
/// <remarks>
/// Connections are opened per operation with pooling disabled, so no handle lingers to block the
/// atomic file swap in <see cref="SaveAsync"/>. Analysis is run-and-exit, so the per-open cost is
/// negligible; the served read path issues few, small queries. The partial writers
/// (<see cref="ReplaceEdgesAsync"/>, <see cref="ReplaceNodesAsync"/>) update the live file in one
/// transaction instead of rebuilding it: WAL gives every reader the old or the new state, never a mix.
/// </remarks>
public sealed partial class SqliteGraphStore : IGraphStore
{
    private static readonly TimeSpan LongestWaitForReaders = TimeSpan.FromSeconds(30);

    private readonly string _databasePath;

    public SqliteGraphStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
    }

    public string DatabasePath => _databasePath;

    /// <summary>The schema version this binary writes (stored in <c>meta('schema_version')</c>).</summary>
    public static int CurrentSchemaVersion => SqliteSchema.Version;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        EnsureDirectory(_databasePath);
        await using var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        await ApplySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAsync(
        CodeGraph graph,
        IEnumerable<FileRecord> files,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(meta);

        EnsureDirectory(_databasePath);
        string tempPath = _databasePath + ".tmp";
        DeleteDatabaseFiles(tempPath);
        var frontendFiles = await FrontendFilesToKeepAsync(graph, cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var connection = await OpenAsync(tempPath, cancellationToken).ConfigureAwait(false))
            {
                await ApplySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
                await BulkInsertAsync(connection, graph, [.. files], frontendFiles, meta, cancellationToken).ConfigureAwait(false);

                // Fold the WAL back into the main file so the temp database is a single,
                // self-contained file that can be moved without its sidecars.
                await ExecuteAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken).ConfigureAwait(false);
            }

            // The connection is closed and pooling is off, so nothing holds the temp file open.
            // The live database is untouched until this move — an interrupted build above only
            // leaves an orphaned temp file, never a corrupt graph.
            await ReplaceDatabaseAsync(tempPath, _databasePath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            DeleteDatabaseFiles(tempPath);
            throw;
        }
    }

    public async Task ReplaceEdgesAsync(
        RelationshipKind kind,
        IEnumerable<RelationshipEdge> edges,
        IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(meta);

        // One edge per (source, target); a repeat merges as CodeGraph.AddEdge merges it.
        var merged = new Dictionary<(string Source, string Target), RelationshipEdge>();
        foreach (var edge in edges)
        {
            if (edge.Kind != kind)
            {
                throw new ArgumentException($"Every edge must be of kind {kind}; got {edge.Kind}.", nameof(edges));
            }

            var key = (edge.SourceId, edge.TargetId);
            merged[key] = merged.TryGetValue(key, out var kept) ? RelationshipEdge.Merge(kept, edge) : edge;
        }

        string kindName = kind.ToString();
        await using var connection = await OpenForPartialWriteAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginPartialWriteAsync(connection, cancellationToken).ConfigureAwait(false);

        // Only the difference is written: a re-link of an unchanged graph touches no edge row. A
        // stored location is read as GetEdgesAsync reads it (a NULL file is the source node's file),
        // so an edge whose reference moved is rewritten and one that did not is left alone.
        var stored = new Dictionary<(string Source, string Target), RelationshipEdge>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT e.source_id, e.target_id, e.span_start,
                       CASE WHEN e.span_start IS NULL THEN NULL
                            ELSE COALESCE(e.file, (SELECT n.file FROM nodes n WHERE n.id = e.source_id)) END,
                       e.is_implicit, e.more_spans
                FROM edges e WHERE e.kind = $kind;
                """;
            command.Parameters.AddWithValue("$kind", kindName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stored[(reader.GetString(0), reader.GetString(1))] = new RelationshipEdge(reader.GetString(0), reader.GetString(1), kind)
                {
                    Location = !reader.IsDBNull(2) && !reader.IsDBNull(3) ? new EdgeLocation(reader.GetString(3), reader.GetInt32(2)) : null,
                    IsImplicit = IsImplicit(reader, 4),
                    MoreSpans = MoreSpansOf(reader, 5),
                };
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM edges WHERE source_id = $source AND target_id = $target AND kind = $kind;";
            var source = command.Parameters.Add("$source", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Text);
            command.Parameters.AddWithValue("$kind", kindName);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (sourceId, targetId) in stored.Keys.Where(e => !merged.ContainsKey(e)))
            {
                source.Value = sourceId;
                target.Value = targetId;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            // The edges were computed from nodes read before this transaction; one whose endpoint a
            // concurrent writer has since removed is skipped rather than stored as a dangling row.
            // The location is encoded as SaveAsync encodes it: the file only when it differs from
            // the source node's.
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR REPLACE INTO edges (source_id, target_id, kind, file, span_start, is_implicit, more_spans)
                SELECT $source, $target, $kind,
                       CASE WHEN $file IS NULL OR $file = (SELECT n.file FROM nodes n WHERE n.id = $source) THEN NULL
                            ELSE $file END,
                       $start, $implicit, $more
                WHERE EXISTS (SELECT 1 FROM nodes WHERE id = $source)
                  AND EXISTS (SELECT 1 FROM nodes WHERE id = $target);
                """;
            var source = command.Parameters.Add("$source", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Text);
            command.Parameters.AddWithValue("$kind", kindName);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var isImplicit = command.Parameters.Add("$implicit", SqliteType.Integer);
            var more = command.Parameters.Add("$more", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (key, edge) in merged.Where(e => !stored.TryGetValue(e.Key, out var old) || !old.HasSameReferences(e.Value)))
            {
                source.Value = key.Source;
                target.Value = key.Target;
                file.Value = edge.Location is { } at ? at.FilePath : DBNull.Value;
                start.Value = edge.Location is { } at2 ? at2.SpanStart : DBNull.Value;
                isImplicit.Value = ImplicitValue(edge.IsImplicit);
                more.Value = (object?)MoreSpansText(edge) ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await DeleteMetaAsync(connection, transaction, removedMetaKeys, cancellationToken).ConfigureAwait(false);
        await UpsertMetaAsync(connection, transaction, meta, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplaceNodesAsync(
        IReadOnlyCollection<NodeKind> kinds,
        IEnumerable<SymbolNode> nodes,
        IReadOnlyDictionary<string, string> meta,
        IReadOnlyCollection<string>? removedMetaKeys = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(meta);
        if (kinds.Count == 0)
        {
            throw new ArgumentException("At least one node kind is required.", nameof(kinds));
        }

        // First occurrence of an id wins, as in CodeGraph.AddNode.
        var wanted = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!kinds.Contains(node.Kind))
            {
                throw new ArgumentException($"Node '{node.Fqn}' is of kind {node.Kind}, which is not being replaced.", nameof(nodes));
            }

            wanted.TryAdd(node.Id, node);
        }

        await using var connection = await OpenForPartialWriteAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginPartialWriteAsync(connection, cancellationToken).ConfigureAwait(false);

        var stored = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        var kindNames = kinds.Select(static k => k.ToString()).Distinct(StringComparer.Ordinal).ToList();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            string placeholders = string.Join(",", kindNames.Select((_, i) => $"$k{i}"));
            command.CommandText = $"SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes WHERE kind IN ({placeholders});";
            for (int i = 0; i < kindNames.Count; i++)
            {
                command.Parameters.AddWithValue($"$k{i}", kindNames[i]);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var node = ReadNode(reader, hasV2Columns: true);
                stored[node.Id] = node;
            }
        }

        // A removed node takes every edge touching it along; a node that is still present keeps its
        // edges (TsArtifactFacts.MergeIntoGraph's rule, applied to just the rows that change).
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM nodes WHERE id = $id;
                DELETE FROM edges WHERE source_id = $id;
                DELETE FROM edges WHERE target_id = $id;
                """;
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (string removedId in stored.Keys.Where(storedId => !wanted.ContainsKey(storedId)))
            {
                id.Value = removedId;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR REPLACE INTO nodes (id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags)
                VALUES ($id, $kind, $name, $fqn, $file, $start, $end, $accessibility, $memberFlags);
                """;
            var id = command.Parameters.Add("$id", SqliteType.Text);
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var name = command.Parameters.Add("$name", SqliteType.Text);
            var fqn = command.Parameters.Add("$fqn", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var end = command.Parameters.Add("$end", SqliteType.Integer);
            var accessibility = command.Parameters.Add("$accessibility", SqliteType.Text);
            var memberFlags = command.Parameters.Add("$memberFlags", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            // An edge whose location file is NULL means "the source node's file" (BulkInsertAsync).
            // A kept node whose file changes would silently move those locations with it, so they
            // are pinned to the old file first — the in-memory merge keeps the edge's location as
            // it was. With no old file such a location never resolved, so it is dropped as a reader
            // drops it.
            await using var pinLocations = connection.CreateCommand();
            pinLocations.Transaction = transaction;
            pinLocations.CommandText = """
                UPDATE edges
                SET file = $oldFile, span_start = CASE WHEN $oldFile IS NULL THEN NULL ELSE span_start END
                WHERE source_id = $id AND file IS NULL AND span_start IS NOT NULL;
                """;
            var pinnedId = pinLocations.Parameters.Add("$id", SqliteType.Text);
            var oldFile = pinLocations.Parameters.Add("$oldFile", SqliteType.Text);

            // An unchanged node is not rewritten.
            foreach (var node in wanted.Values.Where(n => !stored.TryGetValue(n.Id, out var old) || old != n))
            {
                if (stored.TryGetValue(node.Id, out var previous) && !string.Equals(previous.FilePath, node.FilePath, StringComparison.Ordinal))
                {
                    pinnedId.Value = node.Id;
                    oldFile.Value = (object?)previous.FilePath ?? DBNull.Value;
                    await pinLocations.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                id.Value = node.Id;
                kind.Value = node.Kind.ToString();
                name.Value = node.Name;
                fqn.Value = node.Fqn;
                file.Value = (object?)node.FilePath ?? DBNull.Value;
                start.Value = node.Span is { } span ? span.Start : DBNull.Value;
                end.Value = node.Span is { } span2 ? span2.End : DBNull.Value;
                accessibility.Value = (object?)node.Accessibility ?? DBNull.Value;
                memberFlags.Value = (object?)node.MemberFlags ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await DeleteMetaAsync(connection, transaction, removedMetaKeys, cancellationToken).ConfigureAwait(false);
        await UpsertMetaAsync(connection, transaction, meta, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodeGraph> LoadGraphAsync(CancellationToken cancellationToken = default)
    {
        var graph = new CodeGraph();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;

        // A v1 database (built by an older slnmap, not yet rebuilt) has neither the accessibility
        // column nor the fact tables; read what is there rather than failing the whole load.
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = hasV2Columns
                ? "SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes;"
                : "SELECT id, kind, name, fqn, file, span_start, span_end FROM nodes;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var node = ReadNode(reader);
                if (hasV2Columns)
                {
                    node = node with
                    {
                        Accessibility = reader.IsDBNull(7) ? null : reader.GetString(7),
                        MemberFlags = reader.IsDBNull(8) ? null : reader.GetString(8),
                    };
                }

                graph.AddNode(node);
            }
        }

        await LoadFactsAsync(connection, graph, cancellationToken).ConfigureAwait(false);

        // A v2 database has no edge locations, a v3 one no implicit marks, a v4 one the first reference only; their edges load without.
        bool hasEdgeLocations = await HasColumnAsync(connection, "edges", "span_start", cancellationToken).ConfigureAwait(false);
        bool hasImplicit = await HasColumnAsync(connection, "edges", "is_implicit", cancellationToken).ConfigureAwait(false);
        bool hasMoreSpans = await HasColumnAsync(connection, "edges", "more_spans", cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = hasEdgeLocations
                ? $"SELECT source_id, target_id, kind, file, span_start{(hasImplicit ? ", is_implicit" : string.Empty)}{(hasMoreSpans ? ", more_spans" : string.Empty)} FROM edges;"
                : "SELECT source_id, target_id, kind FROM edges;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var edge = new RelationshipEdge(
                    reader.GetString(0),
                    reader.GetString(1),
                    ParseEnum<RelationshipKind>(reader.GetString(2)))
                {
                    IsImplicit = hasEdgeLocations && hasImplicit && IsImplicit(reader, 5),
                    MoreSpans = hasMoreSpans ? MoreSpansOf(reader, 6) : [],
                };
                if (hasEdgeLocations && !reader.IsDBNull(4))
                {
                    // A NULL file means "the source node's file" (see BulkInsertAsync).
                    string? file = !reader.IsDBNull(3)
                        ? reader.GetString(3)
                        : graph.TryGetNode(edge.SourceId, out var source) ? source.FilePath : null;
                    if (file is not null)
                    {
                        edge = edge with { Location = new EdgeLocation(file, reader.GetInt32(4)) };
                    }
                }

                graph.AddEdge(edge);
            }
        }

        return graph;
    }

    public Task<IReadOnlyList<SymbolNode>> GetNodesByFqnAsync(string fqn, CancellationToken cancellationToken = default) =>
        GetNodesByColumnAsync("fqn", fqn, cancellationToken);

    public Task<IReadOnlyList<SymbolNode>> GetNodesByNameAsync(string name, CancellationToken cancellationToken = default) =>
        GetNodesByColumnAsync("name", name, cancellationToken);

    public Task<IReadOnlyList<SymbolNode>> GetNodesByNameInAnyCaseAsync(string name, CancellationToken cancellationToken = default) =>
        GetNodesByColumnAsync("name COLLATE NOCASE", name, cancellationToken);

    /// <param name="column">A column name written in this class, never user input.</param>
    private async Task<IReadOnlyList<SymbolNode>> GetNodesByColumnAsync(string column, string value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = hasV2Columns
            ? $"SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes WHERE {column} = $value;"
            : $"SELECT id, kind, name, fqn, file, span_start, span_end FROM nodes WHERE {column} = $value;";
        command.Parameters.AddWithValue("$value", value);

        var results = new List<SymbolNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadNode(reader, hasV2Columns));
        }

        return results;
    }

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinct = ids.Distinct(StringComparer.Ordinal).ToList();
        var results = new List<SymbolNode>(distinct.Count);
        if (distinct.Count == 0)
        {
            return results;
        }

        string placeholders = string.Join(",", distinct.Select((_, i) => $"$p{i}"));
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = hasV2Columns
            ? $"SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes WHERE id IN ({placeholders});"
            : $"SELECT id, kind, name, fqn, file, span_start, span_end FROM nodes WHERE id IN ({placeholders});";
        for (int i = 0; i < distinct.Count; i++)
        {
            command.Parameters.AddWithValue($"$p{i}", distinct[i]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadNode(reader, hasV2Columns));
        }

        return results;
    }

    public async Task<IReadOnlyList<SymbolNode>> GetNodesByKindAsync(NodeKind kind, CancellationToken cancellationToken = default)
    {
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = hasV2Columns
            ? "SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes WHERE kind = $kind;"
            : "SELECT id, kind, name, fqn, file, span_start, span_end FROM nodes WHERE kind = $kind;";
        command.Parameters.AddWithValue("$kind", kind.ToString());

        var results = new List<SymbolNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadNode(reader, hasV2Columns));
        }

        return results;
    }

    public async Task<IReadOnlyList<SymbolNode>> FindNodesAsync(
        string pattern,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasV2Columns = await HasColumnAsync(connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // id breaks ties (several nodes can share an FQN), so the order is total and pages are stable.
        command.CommandText = hasV2Columns
            ? """
              SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags
              FROM nodes
              WHERE name LIKE $pattern OR fqn LIKE $pattern
              ORDER BY name LIKE $pattern DESC, length(fqn), fqn, id
              LIMIT $limit OFFSET $offset;
              """
            : """
              SELECT id, kind, name, fqn, file, span_start, span_end
              FROM nodes
              WHERE name LIKE $pattern OR fqn LIKE $pattern
              ORDER BY name LIKE $pattern DESC, length(fqn), fqn, id
              LIMIT $limit OFFSET $offset;
              """;
        command.Parameters.AddWithValue("$pattern", pattern);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);

        var results = new List<SymbolNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadNode(reader, hasV2Columns));
        }

        return results;
    }

    /// <summary>
    /// Holds the container of each node, and reads the two ends of each edge: faster than a temporary table
    /// joined to the edges twice, and it leaves nothing behind on the connection.
    /// </summary>
    public async Task<IReadOnlyDictionary<(string From, string To), int>> CountEdgesBetweenAsync(
        Func<SymbolNode, string?> containerOf,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(containerOf);

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;

        var containers = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, kind, name, fqn, file, span_start, span_end FROM nodes;";
            await using var nodes = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await nodes.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var node = ReadNode(nodes);
                if (containerOf(node) is { } name)
                {
                    containers.Add(node.Id, name);
                }
            }
        }

        var counts = new Dictionary<(string From, string To), int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT source_id, target_id FROM edges WHERE kind NOT IN ($contains, $writes, $names);";
            command.Parameters.AddWithValue("$contains", nameof(RelationshipKind.Contains));
            command.Parameters.AddWithValue("$writes", nameof(RelationshipKind.Writes)); // each is counted as a reference
            command.Parameters.AddWithValue("$names", nameof(RelationshipKind.NamesOnly)); // and so is this
            await using var edges = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await edges.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (containers.TryGetValue(edges.GetString(0), out string? from)
                    && containers.TryGetValue(edges.GetString(1), out string? to)
                    && !string.Equals(from, to, StringComparison.Ordinal))
                {
                    var pair = (from, to);
                    counts[pair] = counts.GetValueOrDefault(pair) + 1;
                }
            }
        }

        return counts;
    }

    public async Task<int> CountNodesAsync(string pattern, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM nodes WHERE name LIKE $pattern OR fqn LIKE $pattern;";
        command.Parameters.AddWithValue("$pattern", pattern);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        string nodeId,
        EdgeDirection direction,
        RelationshipKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        return await ReadEdgesAsync([nodeId], direction, kind, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelationshipEdge>> GetEdgesAsync(
        IReadOnlyCollection<string> nodeIds,
        EdgeDirection direction,
        RelationshipKind kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        return nodeIds.Count == 0 ? [] : await ReadEdgesAsync(nodeIds, direction, kind, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RelationshipEdge>> ReadEdgesAsync(
        IReadOnlyCollection<string> nodeIds,
        EdgeDirection direction,
        RelationshipKind? kind,
        CancellationToken cancellationToken)
    {
        string ids = string.Join(",", nodeIds.Select(static (_, i) => $"$id{i}"));
        string predicate = direction switch
        {
            EdgeDirection.Outgoing => $"e.source_id IN ({ids})",
            EdgeDirection.Incoming => $"e.target_id IN ({ids})",
            EdgeDirection.Both => $"e.source_id IN ({ids}) OR e.target_id IN ({ids})",
            _ => throw new ArgumentOutOfRangeException(nameof(direction)),
        };

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        bool hasEdgeLocations = await HasColumnAsync(connection, "edges", "span_start", cancellationToken).ConfigureAwait(false);
        bool hasImplicit = hasEdgeLocations && await HasColumnAsync(connection, "edges", "is_implicit", cancellationToken).ConfigureAwait(false);
        bool hasMoreSpans = hasImplicit && await HasColumnAsync(connection, "edges", "more_spans", cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // A NULL edges.file means "the source node's file" (see BulkInsertAsync); the node lookup
        // runs only for an edge that has a location at all.
        string columns = hasEdgeLocations
            ? """
              e.source_id, e.target_id, e.kind, e.span_start,
              CASE WHEN e.span_start IS NULL THEN NULL
                   ELSE COALESCE(e.file, (SELECT n.file FROM nodes n WHERE n.id = e.source_id)) END
              """ + (hasImplicit ? ", e.is_implicit" : string.Empty) + (hasMoreSpans ? ", e.more_spans" : string.Empty)
            : "e.source_id, e.target_id, e.kind";
        command.CommandText = $"SELECT {columns} FROM edges e WHERE ({predicate})"
            + (kind is null ? ";" : " AND e.kind = $kind;");
        int next = 0;
        foreach (string id in nodeIds)
        {
            command.Parameters.AddWithValue($"$id{next++}", id);
        }

        if (kind is { } k)
        {
            command.Parameters.AddWithValue("$kind", k.ToString());
        }

        var results = new List<RelationshipEdge>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var edge = new RelationshipEdge(
                reader.GetString(0),
                reader.GetString(1),
                ParseEnum<RelationshipKind>(reader.GetString(2)))
            {
                IsImplicit = hasImplicit && IsImplicit(reader, 5),
                MoreSpans = hasMoreSpans ? MoreSpansOf(reader, 6) : [],
            };
            if (hasEdgeLocations && !reader.IsDBNull(3) && !reader.IsDBNull(4))
            {
                edge = edge with { Location = new EdgeLocation(reader.GetString(4), reader.GetInt32(3)) };
            }

            results.Add(edge);
        }

        return results;
    }

    public async Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        string startId,
        EdgeDirection direction,
        int maxDepth = 5,
        int maxResults = 500,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startId);
        return await TraverseAsync([startId], direction, maxDepth, maxResults, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReachableNode>> TraverseAsync(
        IReadOnlyCollection<string> startIds,
        EdgeDirection direction,
        int maxDepth = 5,
        int maxResults = 500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startIds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        var starts = startIds.Distinct(StringComparer.Ordinal).ToList();
        if (starts.Count == 0)
        {
            return [];
        }

        // Incoming = dependents (walk edges from target back to source); Outgoing = dependencies.
        // `next` is the column we step to; `prev` is the one we match the current frontier against.
        // Structural containment is excluded so traversal follows only real dependency edges.
        var (next, prev) = direction switch
        {
            EdgeDirection.Incoming => ("source_id", "target_id"),
            EdgeDirection.Outgoing => ("target_id", "source_id"),
            _ => throw new ArgumentOutOfRangeException(
                nameof(direction), "Traversal supports Incoming (dependents) or Outgoing (dependencies)."),
        };
        string containment = RelationshipKind.Contains.ToString();
        string placeholders = string.Join(",", starts.Select((_, i) => $"$s{i}"));

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH RECURSIVE reach(id, depth) AS (
                SELECT {next}, 1
                FROM edges
                WHERE {prev} IN ({placeholders}) AND kind <> $containment {(direction == EdgeDirection.Incoming ? string.Empty : "AND kind <> $naming")}
                UNION
                SELECT e.{next}, r.depth + 1
                FROM edges e
                JOIN reach r ON e.{prev} = r.id
                WHERE e.kind <> $containment AND e.kind <> $naming AND r.depth < $maxDepth
            )
            SELECT n.id, n.kind, n.name, n.fqn, n.file, n.span_start, n.span_end, MIN(r.depth) AS depth
            FROM reach r
            JOIN nodes n ON n.id = r.id
            WHERE n.id NOT IN ({placeholders})
            GROUP BY n.id
            ORDER BY depth, n.fqn
            LIMIT $maxResults;
            """;
        for (int i = 0; i < starts.Count; i++)
        {
            command.Parameters.AddWithValue($"$s{i}", starts[i]);
        }

        // "service.save()" names the service only to reach save: a way that leads from one function of
        // the service to the users of another one is none. Who names the service itself is its first step.
        command.Parameters.AddWithValue("$naming", nameof(RelationshipKind.UsesMember));
        command.Parameters.AddWithValue("$containment", containment);
        command.Parameters.AddWithValue("$maxDepth", maxDepth);
        command.Parameters.AddWithValue("$maxResults", maxResults);

        var results = new List<ReachableNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new ReachableNode(ReadNode(reader), reader.GetInt32(7)));
        }

        return results;
    }

    public async Task<GraphStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;

        var nodesByKind = new Dictionary<NodeKind, int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT kind, COUNT(*) FROM nodes GROUP BY kind;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                nodesByKind[ParseEnum<NodeKind>(reader.GetString(0))] = reader.GetInt32(1);
            }
        }

        var edgesByKind = new Dictionary<RelationshipKind, int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT kind, COUNT(*) FROM edges GROUP BY kind;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                edgesByKind[ParseEnum<RelationshipKind>(reader.GetString(0))] = reader.GetInt32(1);
            }
        }

        var projects = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM nodes WHERE kind = $kind ORDER BY name;";
            command.Parameters.AddWithValue("$kind", NodeKind.Project.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                projects.Add(reader.GetString(0));
            }
        }

        return new GraphStatistics(
            nodesByKind.Values.Sum(),
            edgesByKind.Values.Sum(),
            nodesByKind,
            edgesByKind,
            projects);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetMetaAsync(CancellationToken cancellationToken = default) =>
        await ReadPairsAsync("SELECT key, value FROM meta;", cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, string>> GetFileHashesAsync(CancellationToken cancellationToken = default) =>
        await ReadPairsAsync("SELECT path, content_hash FROM files;", cancellationToken).ConfigureAwait(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<IReadOnlyDictionary<string, string>> ReadPairsAsync(string sql, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private static async Task BulkInsertAsync(
        SqliteConnection connection,
        CodeGraph graph,
        IReadOnlyCollection<FileRecord> files,
        IReadOnlyCollection<FileRecord> frontendFiles,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO nodes (id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags)
                VALUES ($id, $kind, $name, $fqn, $file, $start, $end, $accessibility, $memberFlags);
                """;
            var id = command.Parameters.Add("$id", SqliteType.Text);
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var name = command.Parameters.Add("$name", SqliteType.Text);
            var fqn = command.Parameters.Add("$fqn", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var end = command.Parameters.Add("$end", SqliteType.Integer);
            var accessibility = command.Parameters.Add("$accessibility", SqliteType.Text);
            var memberFlags = command.Parameters.Add("$memberFlags", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var node in graph.Nodes)
            {
                id.Value = node.Id;
                kind.Value = node.Kind.ToString();
                name.Value = node.Name;
                fqn.Value = node.Fqn;
                file.Value = (object?)node.FilePath ?? DBNull.Value;
                start.Value = node.Span is { } span ? span.Start : DBNull.Value;
                end.Value = node.Span is { } span2 ? span2.End : DBNull.Value;
                accessibility.Value = (object?)node.Accessibility ?? DBNull.Value;
                memberFlags.Value = (object?)node.MemberFlags ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await InsertFactsAsync(connection, transaction, graph, cancellationToken).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO edges (source_id, target_id, kind, file, span_start, is_implicit, more_spans)
                VALUES ($source, $target, $kind, $file, $start, $implicit, $more);
                """;
            var source = command.Parameters.Add("$source", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Text);
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var isImplicit = command.Parameters.Add("$implicit", SqliteType.Integer);
            var more = command.Parameters.Add("$more", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var edge in graph.Edges)
            {
                source.Value = edge.SourceId;
                target.Value = edge.TargetId;
                kind.Value = edge.Kind.ToString();

                // The reference is nearly always in the file that declares its source member, so
                // the file is stored only when it differs (a partial type's other part, an
                // assembly-level attribute sourced from the project): the location then costs
                // the offset alone, not a path per edge.
                string? sourceFile = graph.TryGetNode(edge.SourceId, out var sourceNode) ? sourceNode.FilePath : null;
                file.Value = edge.Location is { } location && !string.Equals(location.FilePath, sourceFile, StringComparison.Ordinal)
                    ? location.FilePath
                    : DBNull.Value;
                start.Value = edge.Location is { } at ? at.SpanStart : DBNull.Value;
                isImplicit.Value = ImplicitValue(edge.IsImplicit);
                more.Value = (object?)MoreSpansText(edge) ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT OR IGNORE INTO files (path, content_hash) VALUES ($path, $hash);";
            var path = command.Parameters.Add("$path", SqliteType.Text);
            var hash = command.Parameters.Add("$hash", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var record in files)
            {
                path.Value = record.Path;
                hash.Value = record.ContentHash;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await InsertFileLinesAsync(connection, transaction, files.Concat(frontendFiles), cancellationToken).ConfigureAwait(false);
        await UpsertMetaAsync(connection, transaction, meta, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertMetaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value);";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

        foreach (var (metaKey, metaValue) in meta)
        {
            // The schema version describes the file itself, not anything a caller carried forward:
            // callers copy the previous meta table wholesale to keep producer state, which would
            // otherwise overwrite a freshly built file's version with the old one.
            if (metaKey == MetaKeys.SchemaVersion)
            {
                continue;
            }

            key.Value = metaKey;
            value.Value = metaValue;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes the meta rows a partial writer's producer no longer has a value for — a full save
    /// drops them by leaving them out of the rebuilt file, an in-place write has to say so. The
    /// schema version is never deleted, for the same reason it is never upserted.
    /// </summary>
    private static async Task DeleteMetaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<string>? keys,
        CancellationToken cancellationToken)
    {
        if (keys is not { Count: > 0 })
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM meta WHERE key = $key;";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

        foreach (string metaKey in keys)
        {
            if (metaKey == MetaKeys.SchemaVersion)
            {
                continue;
            }

            key.Value = metaKey;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the live database for a partial write. The schema is applied first (idempotent), so a
    /// missing file starts empty, as <see cref="SaveAsync"/> would make it.
    /// </summary>
    private async Task<SqliteConnection> OpenForPartialWriteAsync(CancellationToken cancellationToken)
    {
        EnsureDirectory(_databasePath);
        var connection = await OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        try
        {
            await ApplySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Begins a partial write's transaction. Microsoft.Data.Sqlite begins it IMMEDIATE, so the write
    /// lock is held before the rows to compare are read: no other writer can commit in between
    /// (a concurrent one waits out busy_timeout). A database of another schema version is refused —
    /// a partial write cannot bring its other tables up to date; a full save rebuilds it.
    /// </summary>
    private async Task<SqliteTransaction> BeginPartialWriteAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT value FROM meta WHERE key = $key;";
            command.Parameters.AddWithValue("$key", MetaKeys.SchemaVersion);
            string? stored = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            string current = SqliteSchema.Version.ToString(CultureInfo.InvariantCulture);
            if (stored != current)
            {
                throw new InvalidOperationException(
                    $"The graph at {_databasePath} is schema {stored ?? "(unknown)"}; this version writes {current}. "
                    + "Rebuild it with a full save ('slnmap analyze') before updating it in place.");
            }

            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task InsertFactsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CodeGraph graph,
        CancellationToken cancellationToken)
    {
        await InsertMappingPairsAsync(connection, transaction, graph, cancellationToken).ConfigureAwait(false);

        // External targets are stored once each and referenced by id: the same framework method
        // is called from hundreds of places, and its FQN/namespace/assembly strings dominated the
        // per-call row size (reports/v0140-gate7a-external-calls-budget.md).
        var targetIds = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT fqn, id FROM external_targets;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                targetIds.Add(reader.GetString(0), reader.GetInt64(1));
            }
        }

        long lastTarget = targetIds.Count == 0 ? 0 : targetIds.Values.Max();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO external_targets (id, fqn, namespace, assembly) VALUES ($id, $fqn, $namespace, $assembly);";
            var id = command.Parameters.Add("$id", SqliteType.Integer);
            var fqn = command.Parameters.Add("$fqn", SqliteType.Text);
            var ns = command.Parameters.Add("$namespace", SqliteType.Text);
            var assembly = command.Parameters.Add("$assembly", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            // External base types (schema v3) share the table: an interface such as a package's
            // handler contract is named by hundreds of types, and is often called as well.
            var targets = graph.ExternalCalls.Select(static c => (c.TargetFqn, c.TargetNamespace, c.TargetAssembly))
                .Concat(graph.ExternalBases.Select(static b => (TargetFqn: b.BaseFqn, TargetNamespace: b.BaseNamespace, TargetAssembly: b.BaseAssembly)));
            foreach (var (targetFqn, targetNamespace, targetAssembly) in targets)
            {
                if (targetIds.ContainsKey(targetFqn))
                {
                    continue;
                }

                long next = ++lastTarget;
                targetIds.Add(targetFqn, next);
                id.Value = next;
                fqn.Value = targetFqn;
                ns.Value = targetNamespace;
                assembly.Value = (object?)targetAssembly ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO external_bases (type_id, target_id, kind, file, span_start, constructed_fqn)
                VALUES ($type, $target, $kind, $file, $start, $constructed);
                """;
            var type = command.Parameters.Add("$type", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Integer);
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var constructed = command.Parameters.Add("$constructed", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var externalBase in graph.ExternalBases)
            {
                type.Value = externalBase.TypeId;
                target.Value = targetIds[externalBase.BaseFqn];
                kind.Value = externalBase.Kind;
                file.Value = externalBase.FilePath;
                start.Value = externalBase.SpanStart;
                constructed.Value = (object?)externalBase.ConstructedFqn ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO external_calls (caller_id, target_id, call_count, file, span_start)
                VALUES ($caller, $target, $count, $file, $start);
                """;
            var caller = command.Parameters.Add("$caller", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Integer);
            var count = command.Parameters.Add("$count", SqliteType.Integer);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var call in graph.ExternalCalls)
            {
                caller.Value = call.CallerId;
                target.Value = targetIds[call.TargetFqn];
                count.Value = call.CallCount;
                file.Value = call.FilePath;
                start.Value = call.SpanStart;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO di_registrations (service_fqn, impl_fqn, lifetime, registration_kind, caller_id, file, span_start, project)
                VALUES ($service, $impl, $lifetime, $kind, $caller, $file, $start, $project);
                """;
            var service = command.Parameters.Add("$service", SqliteType.Text);
            var impl = command.Parameters.Add("$impl", SqliteType.Text);
            var lifetime = command.Parameters.Add("$lifetime", SqliteType.Text);
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var caller = command.Parameters.Add("$caller", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var project = command.Parameters.Add("$project", SqliteType.Text);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var registration in graph.DiRegistrations)
            {
                service.Value = registration.ServiceFqn;
                impl.Value = (object?)registration.ImplementationFqn ?? DBNull.Value;
                lifetime.Value = registration.Lifetime;
                kind.Value = registration.RegistrationKind;
                caller.Value = (object?)registration.CallerId ?? DBNull.Value;
                file.Value = registration.FilePath;
                start.Value = registration.SpanStart;
                project.Value = registration.Project;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO attribute_usages (target_id, attribute_fqn, file, span_start)
                VALUES ($target, $attribute, $file, $start);
                """;
            var target = command.Parameters.Add("$target", SqliteType.Text);
            var attribute = command.Parameters.Add("$attribute", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var usage in graph.AttributeUsages)
            {
                target.Value = usage.TargetId;
                attribute.Value = usage.AttributeFqn;
                file.Value = usage.FilePath;
                start.Value = usage.SpanStart;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO disclosures (kind, detail, file, span_start) VALUES ($kind, $detail, $file, $start);";
            var kind = command.Parameters.Add("$kind", SqliteType.Text);
            var detail = command.Parameters.Add("$detail", SqliteType.Text);
            var file = command.Parameters.Add("$file", SqliteType.Text);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

            foreach (var disclosure in graph.Disclosures)
            {
                kind.Value = disclosure.Kind;
                detail.Value = disclosure.Detail;
                file.Value = disclosure.FilePath;
                start.Value = disclosure.SpanStart;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Loads the fact tables into <paramref name="graph"/>; each one absent from a v1 database is skipped.</summary>
    private static async Task LoadFactsAsync(SqliteConnection connection, CodeGraph graph, CancellationToken cancellationToken)
    {
        await LoadMappingPairsAsync(connection, graph, cancellationToken).ConfigureAwait(false);

        if (await HasTableAsync(connection, "external_targets", cancellationToken).ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.caller_id, t.fqn, t.namespace, t.assembly, c.file, c.span_start, c.call_count
                FROM external_calls c JOIN external_targets t ON t.id = c.target_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                graph.AddExternalCall(new ExternalCall(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6)));
            }
        }

        if (await HasTableAsync(connection, "di_registrations", cancellationToken).ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT service_fqn, impl_fqn, lifetime, registration_kind, caller_id, file, span_start, project FROM di_registrations;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                graph.AddDiRegistration(new DiRegistration(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetString(7)));
            }
        }

        if (await HasTableAsync(connection, "attribute_usages", cancellationToken).ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT target_id, attribute_fqn, file, span_start FROM attribute_usages;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                graph.AddAttributeUsage(new AttributeUsage(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3)));
            }
        }

        foreach (var disclosure in await ReadDisclosuresAsync(connection, kind: null, cancellationToken).ConfigureAwait(false))
        {
            graph.AddDisclosure(disclosure);
        }

        foreach (var externalBase in await ReadExternalBasesAsync(connection, where: null, static _ => { }, cancellationToken).ConfigureAwait(false))
        {
            graph.AddExternalBase(externalBase);
        }
    }

    public async Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(string typeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        return await ReadExternalBasesAsync(
            connection,
            static _ => "b.type_id = $type",
            parameters => parameters.AddWithValue("$type", typeId),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExternalBase>> GetExternalBasesAsync(IReadOnlyCollection<string> typeIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeIds);
        if (typeIds.Count == 0)
        {
            return [];
        }

        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        return await ReadExternalBasesAsync(
            connection,
            _ => $"b.type_id IN ({string.Join(",", typeIds.Select(static (_, i) => $"$type{i}"))})",
            parameters =>
            {
                int next = 0;
                foreach (string id in typeIds)
                {
                    parameters.AddWithValue($"$type{next++}", id);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<(string SourceId, string TargetId)>> GetEdgeEndsAsync(
        IReadOnlyCollection<string> nodeIds,
        EdgeDirection direction,
        IReadOnlyCollection<RelationshipKind> kinds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        ArgumentNullException.ThrowIfNull(kinds);
        var ends = new List<(string, string)>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        string column = direction == EdgeDirection.Outgoing ? "source_id" : "target_id";
        string kindList = string.Join(", ", kinds.Select(static k => $"'{k}'"));
        foreach (string[] chunk in nodeIds.Distinct(StringComparer.Ordinal).Chunk(500))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT DISTINCT source_id, target_id FROM edges WHERE {column} IN ({string.Join(", ", chunk.Select(static (_, i) => $"$id{i}"))}) AND kind IN ({kindList});";
            for (int i = 0; i < chunk.Length; i++)
            {
                command.Parameters.AddWithValue($"$id{i}", chunk[i]);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ends.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        return ends;
    }

    public async Task<IReadOnlyList<ExternalBase>> FindExternalBaseUsesAsync(string fqn, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fqn);
        string compact = fqn.Replace(" ", string.Empty, StringComparison.Ordinal);
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;

        // A name without '<' is a definition, generic or not: "Acme.IStep" or "Acme.IStep<" and on. Both are found in
        // the index of the names ('=' comes right after '<'), which matters because one answer asks for several.
        // A constructed form finds just the types that use it, and that needs a look at every row.
        bool bare = !compact.Contains('<', StringComparison.Ordinal);
        return await ReadExternalBasesAsync(
            connection,
            bare
                ? static _ => "b.target_id IN (SELECT id FROM external_targets WHERE fqn = $compact OR (fqn >= $compact || '<' AND fqn < $compact || '='))"
                : static constructed => $"REPLACE(t.fqn, ' ', '') = $compact OR REPLACE({constructed}, ' ', '') = $compact",
            parameters => parameters.AddWithValue("$compact", compact),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads external bases matching <paramref name="where"/>, which is handed the SQL expression of
    /// the constructed form: the <c>constructed_fqn</c> column, or NULL in a schema v3 file written
    /// before that column existed (it reads as "same as the definition").
    /// </summary>
    private static async Task<IReadOnlyList<ExternalBase>> ReadExternalBasesAsync(
        SqliteConnection connection,
        Func<string, string>? where,
        Action<SqliteParameterCollection> bind,
        CancellationToken cancellationToken)
    {
        var results = new List<ExternalBase>();
        if (!await HasTableAsync(connection, "external_bases", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        string constructed = await HasColumnAsync(connection, "external_bases", "constructed_fqn", cancellationToken).ConfigureAwait(false)
            ? "b.constructed_fqn"
            : "NULL";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT b.type_id, t.fqn, t.namespace, t.assembly, b.kind, b.file, b.span_start, {constructed}
            FROM external_bases b JOIN external_targets t ON t.id = b.target_id
            {(where is null ? string.Empty : "WHERE " + where(constructed))}
            ORDER BY b.file, b.span_start;
            """;
        bind(command.Parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new ExternalBase(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6))
            {
                ConstructedFqn = reader.IsDBNull(7) ? null : reader.GetString(7),
            });
        }

        return results;
    }

    public async Task<IReadOnlyList<ExternalCall>> GetExternalCallsAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var results = new List<ExternalCall>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, "external_targets", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.caller_id, t.fqn, t.namespace, t.assembly, c.file, c.span_start, c.call_count
            FROM external_calls c JOIN external_targets t ON t.id = c.target_id
            WHERE t.namespace = $prefix COLLATE NOCASE
               OR t.namespace LIKE $like ESCAPE '\'
               OR t.assembly = $prefix COLLATE NOCASE
               OR t.fqn = $prefix COLLATE NOCASE
               OR t.fqn LIKE $like ESCAPE '\'
               OR t.fqn LIKE $generic ESCAPE '\'
               OR t.fqn LIKE $overloads ESCAPE '\'
            ORDER BY c.file, c.span_start;
            """;
        string escaped = prefix.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
        command.Parameters.AddWithValue("$prefix", prefix);
        command.Parameters.AddWithValue("$like", escaped + ".%");
        command.Parameters.AddWithValue("$generic", escaped + "<%");
        command.Parameters.AddWithValue("$overloads", escaped + "(%");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new ExternalCall(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6)));
        }

        return results;
    }

    public async Task<IReadOnlyList<(string Namespace, int Pairs)>> GetExternalNamespacesAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<(string, int)>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, "external_targets", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.namespace, COUNT(*) FROM external_calls c JOIN external_targets t ON t.id = c.target_id
            GROUP BY t.namespace ORDER BY COUNT(*) DESC;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return results;
    }

    public async Task<IReadOnlyList<DiRegistration>> GetDiRegistrationsAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<DiRegistration>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, "di_registrations", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT service_fqn, impl_fqn, lifetime, registration_kind, caller_id, file, span_start, project
            FROM di_registrations
            ORDER BY project, file, span_start;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new DiRegistration(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetString(7)));
        }

        return results;
    }

    public async Task<IReadOnlyList<(string AttributeFqn, int Count)>> GetAttributeSummaryAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<(string, int)>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, "attribute_usages", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attribute_fqn, COUNT(*) FROM attribute_usages GROUP BY attribute_fqn ORDER BY attribute_fqn;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return results;
    }

    public async Task<IReadOnlyList<AttributeUsage>> GetAttributeUsagesAsync(string attributeFqn, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attributeFqn);
        var results = new List<AttributeUsage>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, "attribute_usages", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT target_id, attribute_fqn, file, span_start FROM attribute_usages
            WHERE attribute_fqn = $fqn
            ORDER BY file, span_start;
            """;
        command.Parameters.AddWithValue("$fqn", attributeFqn);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new AttributeUsage(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        }

        return results;
    }

    public async Task<IReadOnlyList<SymbolNode>> GetUnreferencedNodesAsync(
        IReadOnlyCollection<NodeKind> kinds,
        IReadOnlyCollection<string> accessibilities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(accessibilities);
        if (kinds.Count == 0 || accessibilities.Count == 0)
        {
            return [];
        }

        await using (var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await HasColumnAsync(read.Connection, "nodes", "member_flags", cancellationToken).ConfigureAwait(false))
            {
                return [];
            }
        }

        var kindNames = kinds.Select(static k => k.ToString()).ToHashSet(StringComparer.Ordinal);
        var accessNames = accessibilities.ToHashSet(StringComparer.Ordinal);

        // Candidates: the requested kinds and accessibilities.
        var candidates = new List<SymbolNode>();
        var readCandidates = ReadRowsAsync(
            "SELECT id, kind, name, fqn, file, span_start, span_end, accessibility, member_flags FROM nodes WHERE accessibility IS NOT NULL;",
            reader =>
            {
                if (kindNames.Contains(reader.GetString(1)) && accessNames.Contains(reader.GetString(7)))
                {
                    candidates.Add(ReadNode(reader, hasV2Columns: true));
                }
            },
            cancellationToken);

        // A node is used when it, or anything it transitively contains, is depended on from
        // OUTSIDE that subtree: a static class whose extension methods are called is never named
        // itself, a type that only groups nested types is used through them — but a type whose
        // members only call each other, or a recursive method, is not used by anything.
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var readChildren = ReadRowsAsync(
            "SELECT source_id, target_id FROM edges WHERE kind = 'Contains';",
            reader => AddTo(children, reader.GetString(0), reader.GetString(1)),
            cancellationToken);

        // Two of the nodes that depend on it are enough for nearly every node: one of them is outside.
        var dependents = new Dictionary<string, (string First, string Last, int Count)>(StringComparer.Ordinal);
        var readDependents = ReadRowsAsync(
            "SELECT target_id, MIN(source_id), MAX(source_id), COUNT(*) FROM edges INDEXED BY idx_edges_target WHERE kind <> 'Contains' GROUP BY target_id;",
            reader => dependents.Add(reader.GetString(0), (reader.GetString(1), reader.GetString(2), reader.GetInt32(3))),
            cancellationToken);
        await Task.WhenAll(readCandidates, readChildren, readDependents).ConfigureAwait(false);

        var unused = new List<(SymbolNode Node, HashSet<string> Subtree)>();
        var toLookAt = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates.OrderBy(static n => n.Fqn, StringComparer.Ordinal))
        {
            var subtree = new HashSet<string>(StringComparer.Ordinal) { candidate.Id };
            var stack = new Stack<string>();
            stack.Push(candidate.Id);
            while (stack.Count > 0)
            {
                if (children.TryGetValue(stack.Pop(), out var kids))
                {
                    foreach (string kid in kids)
                    {
                        if (subtree.Add(kid))
                        {
                            stack.Push(kid);
                        }
                    }
                }
            }

            if (!subtree.Any(id => dependents.TryGetValue(id, out var by) && !(subtree.Contains(by.First) && subtree.Contains(by.Last))))
            {
                unused.Add((candidate, subtree));
                toLookAt.UnionWith(subtree.Where(id => dependents.TryGetValue(id, out var by) && by.Count > 2));
            }
        }

        // The rest, for those whose first and last are inside.
        var others = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (toLookAt.Count > 0)
        {
            await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
            await using var command = read.Connection.CreateCommand();
            command.CommandText = """
                SELECT target_id, source_id FROM edges
                WHERE target_id IN (SELECT value FROM json_each($ids)) AND kind <> 'Contains';
                """;
            command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(toLookAt));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                AddTo(others, reader.GetString(0), reader.GetString(1));
            }
        }

        return [.. unused
            .Where(u => !u.Subtree.Any(id => others.TryGetValue(id, out var sources) && sources.Any(source => !u.Subtree.Contains(source))))
            .Select(static u => u.Node)];
    }

    private static void AddTo(Dictionary<string, List<string>> lists, string key, string value)
    {
        if (!lists.TryGetValue(key, out var list))
        {
            lists.Add(key, list = []);
        }

        list.Add(value);
    }

    /// <summary>
    /// Reads many rows on a thread and a connection of its own, so that reads which do not need each other
    /// can run at the same time: SQLite works on the thread that asks.
    /// </summary>
    private Task ReadRowsAsync(string sql, Action<SqliteDataReader> take, CancellationToken cancellationToken) =>
        Task.Run(
            async () =>
            {
                await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
                await using var command = read.Connection.CreateCommand();
                command.CommandText = sql;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    take(reader);
                }
            },
            cancellationToken);

    public async Task<IReadOnlyList<Disclosure>> GetDisclosuresAsync(string kind, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        return await ReadDisclosuresAsync(connection, kind, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Disclosure>> ReadDisclosuresAsync(
        SqliteConnection connection, string? kind, CancellationToken cancellationToken)
    {
        var results = new List<Disclosure>();
        if (!await HasTableAsync(connection, "disclosures", cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = kind is null
            ? "SELECT kind, detail, file, span_start FROM disclosures ORDER BY file, span_start;"
            : "SELECT kind, detail, file, span_start FROM disclosures WHERE kind = $kind ORDER BY file, span_start;";
        if (kind is not null)
        {
            command.Parameters.AddWithValue("$kind", kind);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new Disclosure(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        }

        return results;
    }

    private static async Task<bool> HasTableAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $column;";
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$column", column);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task ApplySchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, SqliteSchema.Ddl, cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO meta (key, value) VALUES ($key, $value);";
        command.Parameters.AddWithValue("$key", MetaKeys.SchemaVersion);
        command.Parameters.AddWithValue("$value", SqliteSchema.Version.ToString(CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SqliteConnection> OpenAsync(string path, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString();

        // A concurrent analysis replaces the database file with an atomic swap. A reader that opens
        // during that instant can transiently fail (file briefly missing / locked); reopen a few
        // times so a running server survives a re-analysis between (or during) queries. Lock waits
        // once open are absorbed by busy_timeout below.
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            var connection = new SqliteConnection(connectionString);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch (Exception e) when (attempt < maxAttempts && IsTransient(e))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(30 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>Errors that a database file swap can cause transiently: SQLite BUSY/LOCKED/CANTOPEN, or an OS file race.</summary>
    private static bool IsTransient(Exception e) =>
        e is SqliteException { SqliteErrorCode: 5 or 6 or 14 } or IOException or FileNotFoundException;

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the first 7 positional columns every node query selects (id, kind, name, fqn, file,
    /// span_start, span_end). Pass <paramref name="hasV2Columns"/> = true when the query also
    /// selected accessibility (index 7) and member_flags (index 8) — e.g. GetNodesByFqnAsync,
    /// GetNodesByKindAsync — so schema-v2 facts survive the read instead of silently coming back
    /// null on every path except the few that patch them in after the fact with a `with` expression.
    /// </summary>
    private static SymbolNode ReadNode(SqliteDataReader reader, bool hasV2Columns = false)
    {
        string? file = reader.IsDBNull(4) ? null : reader.GetString(4);
        SourceSpan? span = reader.IsDBNull(5) || reader.IsDBNull(6)
            ? null
            : new SourceSpan(reader.GetInt32(5), reader.GetInt32(6));
        string? accessibility = hasV2Columns && !reader.IsDBNull(7) ? reader.GetString(7) : null;
        string? memberFlags = hasV2Columns && !reader.IsDBNull(8) ? reader.GetString(8) : null;
        return new SymbolNode(
            reader.GetString(0),
            ParseEnum<NodeKind>(reader.GetString(1)),
            reader.GetString(2),
            reader.GetString(3),
            file,
            span,
            accessibility,
            memberFlags);
    }

    /// <summary>
    /// <c>edges.is_implicit</c> (schema v4) is 1 for an implicit-only edge and NULL otherwise, so
    /// the common edge stores nothing.
    /// </summary>
    private static object ImplicitValue(bool isImplicit) => isImplicit ? 1 : DBNull.Value;

    private static bool IsImplicit(SqliteDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetInt64(ordinal) != 0;

    /// <summary><c>edges.more_spans</c> (schema v5): "120,344", NULL for an edge with one reference.</summary>
    private static string? MoreSpansText(RelationshipEdge edge) => edge.MoreSpans.Count == 0 ? null : string.Join(',', edge.MoreSpans);

    private static IReadOnlyList<int> MoreSpansOf(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? [] : [.. reader.GetString(ordinal).Split(',').Select(static at => int.Parse(at, CultureInfo.InvariantCulture))];

    /// <summary>
    /// Kind names are written by whichever slnmap version built the database; a NEWER version may
    /// have appended members this binary does not know (Endpoint was the first, v0.7.0). A bare
    /// Enum.Parse would crash every read path on such rows — map them onto the enum's Unknown
    /// member instead (NodeKind.Unknown / RelationshipKind.Unknown) and warn once per unknown name,
    /// so an older binary (or a long-running older MCP server) degrades gracefully.
    /// </summary>
    private static TEnum ParseEnum<TEnum>(string value) where TEnum : struct, Enum
    {
        if (Enum.TryParse(value, ignoreCase: false, out TEnum parsed))
        {
            return parsed;
        }

        if (WarnedUnknownKinds.TryAdd($"{typeof(TEnum).Name}:{value}", true))
        {
            Console.Error.WriteLine(
                $"warning: unknown {typeof(TEnum).Name} '{value}' in the graph database — written by a newer slnmap version? " +
                "Treating it as Unknown; re-run 'slnmap analyze' with this version to rebuild.");
        }

        return Enum.TryParse("Unknown", ignoreCase: false, out TEnum unknown) ? unknown : default;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> WarnedUnknownKinds = new(StringComparer.Ordinal);

    private static void EnsureDirectory(string databasePath)
    {
        string? directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// Windows refuses to replace a file that somebody has open, and a server keeps the database open while it
    /// answers (<see cref="KeepOpen"/>): seconds at most, so wait for it instead of throwing an analysis away.
    /// </summary>
    private static async Task ReplaceDatabaseAsync(string tempPath, string mainPath, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            // Sidecars belonging to the OLD main database must not survive next to the NEW file,
            // or the next open would read a WAL that no longer matches.
            DeleteSidecars(mainPath);
            try
            {
                File.Move(tempPath, mainPath, overwrite: true);
                break;
            }
            catch (Exception e) when (e is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException)
                && waited.Elapsed < LongestWaitForReaders)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }

        DeleteSidecars(tempPath);
    }

    private static void DeleteDatabaseFiles(string path)
    {
        TryDelete(path);
        DeleteSidecars(path);
    }

    private static void DeleteSidecars(string path)
    {
        TryDelete(path + "-wal");
        TryDelete(path + "-shm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a temp/sidecar file; never mask the real error behind it.
        }
    }
}
