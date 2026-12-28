using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;

namespace Slnmap.Storage;

/// <summary>
/// The <c>mapping_pairs</c> fact table (schema v3): written with the other facts in the save
/// transaction, loaded with them, and queried by source type for impact_analysis/find_usages.
/// </summary>
public sealed partial class SqliteGraphStore
{
    private const string MappingPairsTable = "mapping_pairs";

    /// <summary>Inheritance chains are shallow; the cap only guards the recursive query.</summary>
    private const int MaxDerivedTypeDepth = 10;

    public async Task<IReadOnlyList<MappingPair>> GetMappingPairsFromTypeAsync(string sourceTypeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceTypeId);
        var results = new List<MappingPair>();
        await using var read = await OpenForReadAsync(cancellationToken).ConfigureAwait(false);
        var connection = read.Connection;
        if (!await HasTableAsync(connection, MappingPairsTable, cancellationToken).ConfigureAwait(false))
        {
            return results;
        }

        // The type and everything deriving from it, by node id over the indexed edge table; then
        // the pairs of each by FQN over the indexed source column — no scan of nodes or pairs.
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE derived(id, depth) AS (
                SELECT $type, 0
                UNION
                SELECT e.source_id, d.depth + 1
                FROM edges e
                JOIN derived d ON e.target_id = d.id
                WHERE e.kind = $inherits AND d.depth < $maxDepth
            )
            SELECT DISTINCT m.source_fqn, m.destination_fqn, m.kind, m.caller_id, m.file, m.span_start, m.destination_members, m.configured_members
            FROM derived d
            JOIN nodes n ON n.id = d.id
            JOIN mapping_pairs m ON m.source_fqn = n.fqn
            ORDER BY m.file, m.span_start;
            """;
        command.Parameters.AddWithValue("$type", sourceTypeId);
        command.Parameters.AddWithValue("$inherits", RelationshipKind.Inherits.ToString());
        command.Parameters.AddWithValue("$maxDepth", MaxDerivedTypeDepth);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadMappingPair(reader));
        }

        return results;
    }

    private static async Task InsertMappingPairsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CodeGraph graph,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO mapping_pairs (source_fqn, destination_fqn, kind, caller_id, file, span_start, destination_members, configured_members)
            VALUES ($source, $destination, $kind, $caller, $file, $start, $members, $configured);
            """;
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var destination = command.Parameters.Add("$destination", SqliteType.Text);
        var kind = command.Parameters.Add("$kind", SqliteType.Text);
        var caller = command.Parameters.Add("$caller", SqliteType.Text);
        var file = command.Parameters.Add("$file", SqliteType.Text);
        var start = command.Parameters.Add("$start", SqliteType.Integer);
        var members = command.Parameters.Add("$members", SqliteType.Text);
        var configured = command.Parameters.Add("$configured", SqliteType.Text);
        await command.PrepareAsync(cancellationToken).ConfigureAwait(false);

        foreach (var pair in graph.MappingPairs)
        {
            source.Value = pair.SourceFqn;
            destination.Value = pair.DestinationFqn;
            kind.Value = pair.Kind;
            caller.Value = (object?)pair.CallerId ?? DBNull.Value;
            file.Value = pair.FilePath;
            start.Value = pair.SpanStart;
            members.Value = pair.DestinationMembers;
            configured.Value = (object?)pair.ConfiguredMembers ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Loads the pairs into <paramref name="graph"/>; a database without the table (schema v1/v2) has none.</summary>
    private static async Task LoadMappingPairsAsync(SqliteConnection connection, CodeGraph graph, CancellationToken cancellationToken)
    {
        if (!await HasTableAsync(connection, MappingPairsTable, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT source_fqn, destination_fqn, kind, caller_id, file, span_start, destination_members, configured_members
            FROM mapping_pairs;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            graph.AddMappingPair(ReadMappingPair(reader));
        }
    }

    private static MappingPair ReadMappingPair(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetString(4),
        reader.GetInt32(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7));
}
