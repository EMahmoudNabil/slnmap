using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Schema v3 plumbing: an edge carries where its first reference is written, and a type's
/// external base types and interfaces are stored by FQN. Pins the in-memory merge rule,
/// the storage round trip (including the "file only when it differs" encoding) and pre-v3 tolerance.
/// </summary>
public sealed class SchemaV3Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));

    public SchemaV3Tests() => Directory.CreateDirectory(_root);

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
    public void EdgeEquality_IgnoresLocation()
    {
        var a = new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 10) };
        var b = new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 99) };
        var none = new RelationshipEdge("s", "t", RelationshipKind.Calls);

        Assert.Equal(a, b);
        Assert.Equal(a, none);
        Assert.Equal(a.GetHashCode(), none.GetHashCode());
        Assert.NotEqual(a, new RelationshipEdge("s", "t", RelationshipKind.References));
    }

    [Fact]
    public void AddEdge_KeepsTheEarliestLocation_WhateverTheInsertionOrder()
    {
        // A fluent chain is walked outermost call first, so the later reference arrives first.
        var later = new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 80) };
        var earlier = later with { Location = new EdgeLocation("A.cs", 40) };
        var unlocated = later with { Location = null };

        var graph = new CodeGraph();
        Assert.True(graph.AddEdge(unlocated));
        Assert.False(graph.AddEdge(later));
        Assert.False(graph.AddEdge(earlier));
        Assert.False(graph.AddEdge(later));

        Assert.Equal(1, graph.EdgeCount);
        Assert.Equal(new EdgeLocation("A.cs", 40), Assert.Single(graph.Edges).Location);
        Assert.Equal(new EdgeLocation("A.cs", 40), Assert.Single(graph.OutgoingEdges("s")).Location);
        Assert.Equal(new EdgeLocation("A.cs", 40), Assert.Single(graph.IncomingEdges("t")).Location);
    }

    [Fact]
    public void EdgesEqual_SeesALocationOnlyDifference()
    {
        // watch skips the save on an equal graph; a moved reference must not count as equal.
        var a = new CodeGraph();
        var b = new CodeGraph();
        a.AddEdge(new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 1) });
        b.AddEdge(new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 1) });
        Assert.True(a.EdgesEqual(b));

        var c = new CodeGraph();
        c.AddEdge(new RelationshipEdge("s", "t", RelationshipKind.Calls) { Location = new EdgeLocation("A.cs", 2) });
        Assert.False(a.EdgesEqual(c));
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsEdgeLocations_StoringTheFileOnlyWhenItDiffers()
    {
        var type = SymbolNode.Create(NodeKind.Class, "Ledger", "Demo.Ledger", "Ledger.cs", new SourceSpan(0, 10));
        var method = SymbolNode.Create(NodeKind.Method, "Post", "Demo.Ledger.Post()", "Ledger.cs", new SourceSpan(20, 90));
        var target = SymbolNode.Create(NodeKind.Interface, "ITotals", "Demo.ITotals", "ITotals.cs", new SourceSpan(0, 5));
        var graph = new CodeGraph();
        graph.AddNode(type);
        graph.AddNode(method);
        graph.AddNode(target);
        graph.AddEdge(new RelationshipEdge(type.Id, method.Id, RelationshipKind.Contains));
        var sameFile = new RelationshipEdge(method.Id, target.Id, RelationshipKind.References) { Location = new EdgeLocation("Ledger.cs", 57) };
        var otherPart = new RelationshipEdge(type.Id, target.Id, RelationshipKind.References) { Location = new EdgeLocation("Ledger.Part.cs", 12) };
        graph.AddEdge(sameFile);
        graph.AddEdge(otherPart);

        string dbPath = Path.Combine(_root, "graph.db");
        await using (var store = new SqliteGraphStore(dbPath))
        {
            await store.SaveAsync(graph, [], new Dictionary<string, string>(StringComparer.Ordinal));
        }

        // The encoding: NULL file = the source node's file; a path only for the other part.
        var stored = new Dictionary<string, (string? File, long? Start)>(StringComparer.Ordinal);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT source_id, kind, file, span_start FROM edges;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored[$"{reader.GetString(0)}|{reader.GetString(1)}"] = (
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3));
            }
        }

        Assert.Equal((null, 57L), stored[$"{method.Id}|References"]);
        Assert.Equal(("Ledger.Part.cs", 12L), stored[$"{type.Id}|References"]);
        Assert.Equal((null, (long?)null), stored[$"{type.Id}|Contains"]);

        await using var reader2 = new SqliteGraphStore(dbPath);
        var loaded = await reader2.LoadGraphAsync();
        Assert.True(loaded.EdgesEqual(graph));

        var incoming = await reader2.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.References);
        Assert.Equal(new EdgeLocation("Ledger.cs", 57), Assert.Single(incoming, e => e.SourceId == method.Id).Location);
        Assert.Equal(new EdgeLocation("Ledger.Part.cs", 12), Assert.Single(incoming, e => e.SourceId == type.Id).Location);
        Assert.Null(Assert.Single(await reader2.GetEdgesAsync(type.Id, EdgeDirection.Outgoing, RelationshipKind.Contains)).Location);
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsExternalBases_SharingExternalTargetsWithCalls()
    {
        var type = SymbolNode.Create(NodeKind.Class, "Writer", "Demo.Writer", "Writer.cs", new SourceSpan(0, 10));
        var method = SymbolNode.Create(NodeKind.Method, "Dispose", "Demo.Writer.Dispose()", "Writer.cs", new SourceSpan(20, 30));
        var graph = new CodeGraph();
        graph.AddNode(type);
        graph.AddNode(method);
        graph.AddExternalCall(new ExternalCall(method.Id, "System.IDisposable", "System", "System.Runtime", "Writer.cs", 25));
        var iface = new ExternalBase(type.Id, "System.IDisposable", "System", "System.Runtime", ExternalBaseKinds.Interface, "Writer.cs", 14);
        var baseClass = new ExternalBase(type.Id, "System.IO.TextWriter", "System.IO", "System.Runtime", ExternalBaseKinds.BaseClass, "Writer.cs", 8);
        var unresolved = new ExternalBase(type.Id, "unresolved:IStep<int>", string.Empty, null, ExternalBaseKinds.Unresolved, "Writer.cs", 30);
        graph.AddExternalBase(iface);
        graph.AddExternalBase(baseClass);
        graph.AddExternalBase(unresolved);

        string dbPath = Path.Combine(_root, "graph.db");
        await using (var store = new SqliteGraphStore(dbPath))
        {
            await store.SaveAsync(graph, [], new Dictionary<string, string>(StringComparer.Ordinal));
        }

        await using var reader = new SqliteGraphStore(dbPath);
        var loaded = await reader.LoadGraphAsync();
        Assert.Equal(4, loaded.FactCount);
        Assert.True(loaded.FactsEqual(graph));

        // Ordered by position: base class, interface, unresolved.
        Assert.Equal([baseClass, iface, unresolved], await reader.GetExternalBasesAsync(type.Id));
        Assert.Empty(await reader.GetExternalBasesAsync(method.Id));

        // One external_targets row per FQN, whether it is called, a base, or both.
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM external_targets WHERE fqn = 'System.IDisposable';";
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task FindExternalBaseUses_MatchesExactIgnoringSpaces_OrByTheBareGenericName()
    {
        var type = SymbolNode.Create(NodeKind.Class, "Step", "Demo.Step", "Step.cs", new SourceSpan(0, 10));
        var other = SymbolNode.Create(NodeKind.Class, "Other", "Demo.Other", "Other.cs", new SourceSpan(0, 10));
        var graph = new CodeGraph();
        graph.AddNode(type);
        graph.AddNode(other);
        graph.AddExternalBase(new ExternalBase(type.Id, "Acme.Pipeline.IStep<TIn, TOut>", "Acme.Pipeline", "Acme", ExternalBaseKinds.Interface, "Step.cs", 5));
        graph.AddExternalBase(new ExternalBase(other.Id, "Acme.Pipeline.IStepper", "Acme.Pipeline", "Acme", ExternalBaseKinds.Interface, "Other.cs", 5));
        await using var test = await TestGraph.CreateAsync(graph);

        Assert.Equal(type.Id, Assert.Single(await test.Store.FindExternalBaseUsesAsync("Acme.Pipeline.IStep<TIn, TOut>")).TypeId);
        Assert.Equal(type.Id, Assert.Single(await test.Store.FindExternalBaseUsesAsync("Acme.Pipeline.IStep<TIn,TOut>")).TypeId);
        Assert.Equal(type.Id, Assert.Single(await test.Store.FindExternalBaseUsesAsync("Acme.Pipeline.IStep")).TypeId);
        Assert.Empty(await test.Store.FindExternalBaseUsesAsync("Acme.Pipeline.IStep<T>"));
        Assert.Empty(await test.Store.FindExternalBaseUsesAsync("Acme.Pipeline"));
    }

    [Fact]
    public async Task ExternalBases_KeepTheConstructedFormForDisplay_AndTheDefinitionForLookup()
    {
        // Two types implementing the same generic interface over different arguments: one
        // definition (the lookup key, one external_targets row), two constructed forms.
        var order = SymbolNode.Create(NodeKind.Class, "Order", "Demo.Order", "Order.cs", new SourceSpan(0, 10));
        var invoice = SymbolNode.Create(NodeKind.Class, "Invoice", "Demo.Invoice", "Invoice.cs", new SourceSpan(0, 10));
        var orderBase = new ExternalBase(order.Id, "System.IComparable<T>", "System", "System.Runtime", ExternalBaseKinds.Interface, "Order.cs", 5)
        {
            ConstructedFqn = "System.IComparable<Demo.Order>",
        };
        var invoiceBase = new ExternalBase(invoice.Id, "System.IComparable<T>", "System", "System.Runtime", ExternalBaseKinds.Interface, "Invoice.cs", 5)
        {
            ConstructedFqn = "System.IComparable<Demo.Invoice>",
        };
        var graph = new CodeGraph();
        graph.AddNode(order);
        graph.AddNode(invoice);
        graph.AddExternalBase(orderBase);
        graph.AddExternalBase(invoiceBase);
        await using var test = await TestGraph.CreateAsync(graph);

        Assert.True((await test.Store.LoadGraphAsync()).FactsEqual(graph));
        Assert.Equal("System.IComparable<Demo.Order>", Assert.Single(await test.Store.GetExternalBasesAsync(order.Id)).DisplayFqn);

        // By the definition, or its bare name: both types. By a constructed form: only its user.
        Assert.Equal(2, (await test.Store.FindExternalBaseUsesAsync("System.IComparable<T>")).Count);
        Assert.Equal(2, (await test.Store.FindExternalBaseUsesAsync("System.IComparable")).Count);
        Assert.Equal(order.Id, Assert.Single(await test.Store.FindExternalBaseUsesAsync("System.IComparable< Demo.Order >")).TypeId);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = test.Store.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM external_targets WHERE fqn = 'System.IComparable<T>';";
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task AV2Database_LoadsAndQueriesEdges_WithoutLocations_AndHasNoExternalBases()
    {
        // A running server can be pointed at a graph a v0.14-0.16 slnmap built: edges without the
        // location columns, no external_bases table. Reads degrade, never throw.
        string dbPath = Path.Combine(_root, "v2.db");
        var method = SymbolNode.Create(NodeKind.Method, "Run", "Demo.Widget.Run()", "Widget.cs", new SourceSpan(20, 30));
        var target = SymbolNode.Create(NodeKind.Method, "Go", "Demo.Widget.Go()", "Widget.cs", new SourceSpan(40, 50));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE nodes (id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, fqn TEXT NOT NULL,
                                    file TEXT NULL, span_start INTEGER NULL, span_end INTEGER NULL,
                                    accessibility TEXT NULL, member_flags TEXT NULL);
                CREATE TABLE edges (source_id TEXT NOT NULL, target_id TEXT NOT NULL, kind TEXT NOT NULL,
                                    PRIMARY KEY (source_id, target_id, kind)) WITHOUT ROWID;
                CREATE TABLE files (path TEXT PRIMARY KEY, content_hash TEXT NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schema_version', '2');
                INSERT INTO nodes VALUES ('{method.Id}', 'Method', 'Run', 'Demo.Widget.Run()', 'Widget.cs', 20, 30, 'Public', NULL);
                INSERT INTO nodes VALUES ('{target.Id}', 'Method', 'Go', 'Demo.Widget.Go()', 'Widget.cs', 40, 50, 'Public', NULL);
                INSERT INTO edges VALUES ('{method.Id}', '{target.Id}', 'Calls');
                """;
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new SqliteGraphStore(dbPath);
        var loaded = await store.LoadGraphAsync();
        Assert.Null(Assert.Single(loaded.Edges).Location);
        Assert.Null(Assert.Single(await store.GetEdgesAsync(target.Id, EdgeDirection.Incoming)).Location);
        Assert.Empty(await store.GetExternalBasesAsync(method.Id));
        Assert.Empty(await store.FindExternalBaseUsesAsync("System.IDisposable"));

        // serve's InitializeAsync must not stamp it v3.
        await store.InitializeAsync();
        Assert.Equal("2", (await store.GetMetaAsync())[MetaKeys.SchemaVersion]);
        Assert.Null(Assert.Single(await store.GetEdgesAsync(target.Id, EdgeDirection.Incoming)).Location);
    }

    [Fact]
    public async Task TypeHierarchy_Up_ShowsAnUnresolvedBase_WithoutClaimingClassOrInterface()
    {
        var graph = new CodeGraph();
        var project = Build.Node(NodeKind.Project, "Lib", "C:/repo/Lib/Lib.csproj");
        var step = Build.Node(NodeKind.Class, "Demo.OrderStep", "C:/repo/Lib/OrderStep.cs", memberFlags: "external-base");
        graph.AddNode(project);
        graph.AddNode(step);
        graph.AddExternalBase(new ExternalBase(step.Id, "unresolved:IStep<Order>", string.Empty, null, ExternalBaseKinds.Unresolved, "C:/repo/Lib/OrderStep.cs", 30));
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.GetTypeHierarchyAsync("Demo.OrderStep", "up", 5);

        Assert.Contains("  [unresolved] IStep<Order>", result, StringComparison.Ordinal);
        Assert.Contains("[unresolved] = a base-list entry that does not bind", result, StringComparison.Ordinal);
        Assert.DoesNotContain("[external]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("(no first-party base types", result, StringComparison.Ordinal);
    }
}
