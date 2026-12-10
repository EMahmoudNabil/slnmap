using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// S-030: find_usages marks a member that uses a type without ever writing its name — through
/// <c>var</c> or a target-typed <c>new()</c> — as <c>[implicit]</c>, and keeps it listed. When the
/// member also writes the name, that reference is the line printed and the row is not marked.
/// Fixture: FixtureLib/OrderingUsages.cs (OrderTotals); lines are found by their text.
/// </summary>
public sealed class ImplicitUsageTests : IClassFixture<AnalyzedFixtureGraphStore>
{
    private const string Ns = "Fixture.Lib.Ordering";

    private readonly SlnmapQueries _queries;

    public ImplicitUsageTests(AnalyzedFixtureGraphStore fixture) => _queries = new SlnmapQueries(fixture.Store);

    private static int LineOf(string marker) => FindUsagesLineTests.LineOf(FindUsagesLineTests.FixtureFile("OrderingUsages.cs"), marker);

    private static string Row(string result, string memberFqn) =>
        Assert.Single(
            result.Split('\n').Select(static l => l.TrimEnd('\r')),
            l => l.Contains($"] {memberFqn} —", StringComparison.Ordinal));

    [Fact]
    public async Task VarOnly_IsListed_MarkedImplicit_AtTheVarLine()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.Order");

        Assert.EndsWith(
            $"OrderingUsages.cs:{LineOf("var first = context.Orders[0];")} [implicit]",
            Row(result, $"{Ns}.OrderTotals.FirstTotal({Ns}.IAppDbContext)"),
            StringComparison.Ordinal);

        // A foreach variable reached through a collection's element type.
        Assert.EndsWith(
            $"OrderingUsages.cs:{LineOf("foreach (var order in context.Orders)")} [implicit]",
            Row(result, $"{Ns}.OrderTotals.Ids({Ns}.IAppDbContext)"),
            StringComparison.Ordinal);

        Assert.Contains("\n[implicit] = the member never writes the name", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetTypedNewOnly_IsListed_MarkedImplicit()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.Order");

        Assert.EndsWith(
            $"OrderingUsages.cs:{LineOf("KeepBlank() => Keep(new());")} [implicit]",
            Row(result, $"{Ns}.OrderTotals.KeepBlank()"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrittenNameAfterAnImplicitReference_IsTheLinePrinted_AndTheRowIsNotMarked()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.Order");

        string latest = Row(result, $"{Ns}.OrderTotals.Latest({Ns}.IAppDbContext)");
        Assert.EndsWith($"OrderingUsages.cs:{LineOf("Order copy = latest;")}", latest, StringComparison.Ordinal);
        Assert.True(LineOf("var latest = context.Orders[^1];") < LineOf("Order copy = latest;"));

        // new() inside a member whose signature writes the name.
        Assert.DoesNotContain("[implicit]", Row(result, $"{Ns}.OrderTotals.Blank()"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoImplicitRow_NoLegend()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.IClock");

        Assert.DoesNotContain("[implicit]", result, StringComparison.Ordinal);
    }
}

/// <summary>
/// Schema v4 plumbing for S-030: the implicit mark merges (implicit only when every reference is),
/// round-trips through storage, and a v3 database reads as "nothing implicit".
/// </summary>
public sealed class SchemaV4Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));

    public SchemaV4Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp cleaner will get it eventually.
        }
    }

    [Fact]
    public void SchemaVersion_Is4()
    {
        Assert.Equal(4, SqliteGraphStore.CurrentSchemaVersion);
    }

    [Fact]
    public void AddEdge_PrefersTheWrittenName_WhateverTheOrder_AndIsImplicitOnlyWhenEveryReferenceIs()
    {
        var implicitEarly = new RelationshipEdge("s", "t", RelationshipKind.References) { Location = new EdgeLocation("A.cs", 10), IsImplicit = true };
        var implicitLate = implicitEarly with { Location = new EdgeLocation("A.cs", 90) };
        var writtenLate = implicitEarly with { Location = new EdgeLocation("A.cs", 50), IsImplicit = false };

        foreach (var order in new[] { new[] { implicitEarly, writtenLate }, new[] { writtenLate, implicitEarly } })
        {
            var graph = new CodeGraph();
            foreach (var edge in order)
            {
                graph.AddEdge(edge);
            }

            var merged = Assert.Single(graph.Edges);
            Assert.False(merged.IsImplicit);
            Assert.Equal(new EdgeLocation("A.cs", 50), merged.Location);
            Assert.Same(merged, Assert.Single(graph.OutgoingEdges("s")));
            Assert.Same(merged, Assert.Single(graph.IncomingEdges("t")));
        }

        var implicitOnly = new CodeGraph();
        implicitOnly.AddEdge(implicitLate);
        implicitOnly.AddEdge(implicitEarly);
        var single = Assert.Single(implicitOnly.Edges);
        Assert.True(single.IsImplicit);
        Assert.Equal(new EdgeLocation("A.cs", 10), single.Location);
    }

    [Fact]
    public void Merge_AnUnlocatedWrittenReference_StillClearsTheMark()
    {
        // An edge whose location was dropped (its other file is being re-walked) may still stand
        // for a written reference: the mark is never claimed on its behalf.
        var unlocated = new RelationshipEdge("s", "t", RelationshipKind.References);
        var implicitLocated = unlocated with { Location = new EdgeLocation("A.cs", 10), IsImplicit = true };

        var merged = RelationshipEdge.Merge(unlocated, implicitLocated);

        Assert.Equal(new EdgeLocation("A.cs", 10), merged.Location);
        Assert.False(merged.IsImplicit);
    }

    [Fact]
    public void EdgesEqual_SeesAnImplicitOnlyDifference()
    {
        var a = new CodeGraph();
        var b = new CodeGraph();
        a.AddEdge(new RelationshipEdge("s", "t", RelationshipKind.References) { Location = new EdgeLocation("A.cs", 1) });
        b.AddEdge(new RelationshipEdge("s", "t", RelationshipKind.References) { Location = new EdgeLocation("A.cs", 1), IsImplicit = true });

        Assert.False(a.EdgesEqual(b));
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsTheImplicitMark_StoringNullWhenNotImplicit()
    {
        var method = SymbolNode.Create(NodeKind.Method, "First", "Demo.Totals.First()", "Totals.cs", new SourceSpan(20, 90));
        var other = SymbolNode.Create(NodeKind.Method, "Copy", "Demo.Totals.Copy()", "Totals.cs", new SourceSpan(100, 190));
        var target = SymbolNode.Create(NodeKind.Class, "Order", "Demo.Order", "Order.cs", new SourceSpan(0, 5));
        var graph = new CodeGraph();
        graph.AddNode(method);
        graph.AddNode(other);
        graph.AddNode(target);
        graph.AddEdge(new RelationshipEdge(method.Id, target.Id, RelationshipKind.References) { Location = new EdgeLocation("Totals.cs", 40), IsImplicit = true });
        graph.AddEdge(new RelationshipEdge(other.Id, target.Id, RelationshipKind.References) { Location = new EdgeLocation("Totals.cs", 120) });

        string dbPath = Path.Combine(_root, "graph.db");
        await using (var store = new SqliteGraphStore(dbPath))
        {
            await store.SaveAsync(graph, [], new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var stored = new Dictionary<string, long?>(StringComparer.Ordinal);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT source_id, is_implicit FROM edges;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }

        Assert.Equal(1L, stored[method.Id]);
        Assert.Null(stored[other.Id]);

        await using var store2 = new SqliteGraphStore(dbPath);
        Assert.True((await store2.LoadGraphAsync()).EdgesEqual(graph));
        var incoming = await store2.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.References);
        Assert.True(Assert.Single(incoming, e => e.SourceId == method.Id).IsImplicit);
        Assert.False(Assert.Single(incoming, e => e.SourceId == other.Id).IsImplicit);
    }

    [Fact]
    public async Task ReplaceEdges_WritesTheImplicitMark()
    {
        var method = SymbolNode.Create(NodeKind.Method, "First", "Demo.Totals.First()", "Totals.cs", new SourceSpan(20, 90));
        var target = SymbolNode.Create(NodeKind.Class, "Order", "Demo.Order", "Order.cs", new SourceSpan(0, 5));
        var graph = new CodeGraph();
        graph.AddNode(method);
        graph.AddNode(target);
        await using var test = await TestGraph.CreateAsync(graph);

        var edge = new RelationshipEdge(method.Id, target.Id, RelationshipKind.References) { Location = new EdgeLocation("Totals.cs", 40), IsImplicit = true };
        await test.Store.ReplaceEdgesAsync(RelationshipKind.References, [edge], new Dictionary<string, string>(StringComparer.Ordinal));

        Assert.True(Assert.Single(await test.Store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.References)).IsImplicit);

        // A written reference replaces it: the mark goes.
        await test.Store.ReplaceEdgesAsync(RelationshipKind.References, [edge with { IsImplicit = false }], new Dictionary<string, string>(StringComparer.Ordinal));
        Assert.False(Assert.Single(await test.Store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.References)).IsImplicit);
    }

    [Fact]
    public async Task AV3Database_LoadsAndQueriesEdges_WithNothingImplicit()
    {
        string dbPath = Path.Combine(_root, "v3.db");
        var method = SymbolNode.Create(NodeKind.Method, "First", "Demo.Totals.First()", "Totals.cs", new SourceSpan(20, 90));
        var target = SymbolNode.Create(NodeKind.Class, "Order", "Demo.Order", "Order.cs", new SourceSpan(0, 5));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE nodes (id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, fqn TEXT NOT NULL,
                                    file TEXT NULL, span_start INTEGER NULL, span_end INTEGER NULL,
                                    accessibility TEXT NULL, member_flags TEXT NULL);
                CREATE TABLE edges (source_id TEXT NOT NULL, target_id TEXT NOT NULL, kind TEXT NOT NULL,
                                    file TEXT NULL, span_start INTEGER NULL,
                                    PRIMARY KEY (source_id, target_id, kind)) WITHOUT ROWID;
                CREATE TABLE files (path TEXT PRIMARY KEY, content_hash TEXT NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schema_version', '3');
                INSERT INTO nodes VALUES ('{method.Id}', 'Method', 'First', 'Demo.Totals.First()', 'Totals.cs', 20, 90, 'Public', NULL);
                INSERT INTO nodes VALUES ('{target.Id}', 'Class', 'Order', 'Demo.Order', 'Order.cs', 0, 5, 'Public', NULL);
                INSERT INTO edges VALUES ('{method.Id}', '{target.Id}', 'References', NULL, 40);
                """;
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new SqliteGraphStore(dbPath);
        var loaded = Assert.Single((await store.LoadGraphAsync()).Edges);
        Assert.False(loaded.IsImplicit);
        Assert.Equal(new EdgeLocation("Totals.cs", 40), loaded.Location);

        var queried = Assert.Single(await store.GetEdgesAsync(target.Id, EdgeDirection.Incoming));
        Assert.False(queried.IsImplicit);
        Assert.Equal(new EdgeLocation("Totals.cs", 40), queried.Location);
    }
}
