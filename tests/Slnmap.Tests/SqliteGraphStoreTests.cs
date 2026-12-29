using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>Storage-layer tests: round-trip persistence, queries, the recursive traversal, and crash safety.</summary>
public sealed class SqliteGraphStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "slnmap-store-tests", Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_directory, "graph.db");

    private static readonly IReadOnlyDictionary<string, string> NoMeta = new Dictionary<string, string>();

    private SqliteGraphStore NewStore() => new(DbPath);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp cleaner will get it eventually.
        }
    }

    private static SymbolNode Type(string name, NodeKind kind = NodeKind.Class) =>
        SymbolNode.Create(kind, name, $"N.{name}", $"{name}.cs", new SourceSpan(0, 1));

    [Fact]
    public async Task Initialize_CreatesEmptyGraphWithSchemaVersion()
    {
        await using var store = NewStore();
        await store.InitializeAsync();

        var stats = await store.GetStatisticsAsync();
        Assert.Equal(0, stats.NodeCount);
        Assert.Equal(0, stats.EdgeCount);

        var meta = await store.GetMetaAsync();
        Assert.Equal("5", meta[MetaKeys.SchemaVersion]); // schema v5: every place of an edge
    }

    [Fact]
    public async Task EdgeEnds_GiveEachPairOnce_LikeTheEdgesThemselves()
    {
        var graph = new CodeGraph();
        var all = Enumerable.Range(0, 1200).Select(static i => Type($"T{i}")).ToList();
        all.ForEach(n => graph.AddNode(n));
        for (int i = 1; i < all.Count; i++)
        {
            graph.AddEdge(new RelationshipEdge(all[i].Id, all[i / 2].Id, RelationshipKind.Calls));
            graph.AddEdge(new RelationshipEdge(all[i].Id, all[i / 2].Id, RelationshipKind.References));
            graph.AddEdge(new RelationshipEdge(all[i].Id, all[i / 3].Id, RelationshipKind.Implements));
        }

        await using var sqlite = NewStore();
        await sqlite.SaveAsync(graph, [], NoMeta);
        IGraphStore store = sqlite;

        // More nodes than one statement takes, some of them twice.
        string[] ids = [.. all.Select(static n => n.Id), .. all.Take(10).Select(static n => n.Id)];
        RelationshipKind[] kinds = [RelationshipKind.Calls, RelationshipKind.References];
        foreach (var direction in new[] { EdgeDirection.Incoming, EdgeDirection.Outgoing })
        {
            var ends = await store.GetEdgeEndsAsync(ids, direction, kinds);
            Assert.Equal(1199, ends.Count);
            var expected = new HashSet<(string, string)>();
            foreach (var kind in kinds)
            {
                expected.UnionWith((await store.GetEdgesAsync(ids, direction, kind)).Select(static e => (e.SourceId, e.TargetId)));
            }

            Assert.True(expected.SetEquals(ends));
        }

        Assert.Empty(await store.GetEdgeEndsAsync([], EdgeDirection.Incoming, kinds));
    }

    [Fact]
    public async Task Save_RoundTripsNodesEdgesFilesAndMeta()
    {
        var graph = new CodeGraph();
        var contract = SymbolNode.Create(NodeKind.Interface, "IShape", "Lib.IShape", "Shapes.cs", new SourceSpan(10, 40));
        var circle = SymbolNode.Create(NodeKind.Class, "Circle", "Lib.Circle", "Shapes.cs", new SourceSpan(50, 120));
        var ns = SymbolNode.Create(NodeKind.Namespace, "Lib", "Lib"); // no file / span
        graph.AddNode(contract);
        graph.AddNode(circle);
        graph.AddNode(ns);
        graph.AddEdge(new RelationshipEdge(circle.Id, contract.Id, RelationshipKind.Implements));
        graph.AddEdge(new RelationshipEdge(ns.Id, circle.Id, RelationshipKind.Contains));

        var meta = new Dictionary<string, string> { [MetaKeys.SolutionPath] = "X.sln" };

        await using var store = NewStore();
        await store.SaveAsync(graph, [new FileRecord("Shapes.cs", "hash123")], meta);

        var loaded = await store.LoadGraphAsync();
        Assert.Equal(3, loaded.NodeCount);
        Assert.Equal(2, loaded.EdgeCount);

        Assert.True(loaded.TryGetNode(contract.Id, out var loadedContract));
        Assert.Equal(NodeKind.Interface, loadedContract!.Kind);
        Assert.Equal("Lib.IShape", loadedContract.Fqn);
        Assert.Equal("Shapes.cs", loadedContract.FilePath);
        Assert.Equal(new SourceSpan(10, 40), loadedContract.Span);

        // Symbols without a single location (namespaces) round-trip with null file/span.
        Assert.True(loaded.TryGetNode(ns.Id, out var loadedNs));
        Assert.Null(loadedNs!.FilePath);
        Assert.Null(loadedNs.Span);

        var hashes = await store.GetFileHashesAsync();
        Assert.Equal("hash123", hashes["Shapes.cs"]);

        var readMeta = await store.GetMetaAsync();
        Assert.Equal("X.sln", readMeta[MetaKeys.SolutionPath]);
        Assert.Equal("5", readMeta[MetaKeys.SchemaVersion]); // schema v5: every place of an edge
    }

    [Fact]
    public async Task UnknownKindNames_DegradeToUnknown_InsteadOfCrashing()
    {
        // Forward compatibility (endpoint-nodes design §2.1): a database written by a NEWER slnmap
        // may contain kind names this binary's enums lack — Endpoint/HandledBy were the first ever.
        // Every read path must degrade to the Unknown member, not crash in Enum.Parse.
        var a = Type("A");
        var b = Type("B");
        var graph = new CodeGraph();
        graph.AddNode(a);
        graph.AddNode(b);
        graph.AddEdge(new RelationshipEdge(a.Id, b.Id, RelationshipKind.Calls));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        // Simulate the newer writer: rewrite one node kind and one edge kind to future names.
        var connectionString = new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE nodes SET kind = 'HologramProjector' WHERE id = $a;
                UPDATE edges SET kind = 'Teleports';
                """;
            command.Parameters.AddWithValue("$a", a.Id);
            await command.ExecuteNonQueryAsync();
        }

        var loaded = await store.LoadGraphAsync();
        Assert.True(loaded.TryGetNode(a.Id, out var futureNode));
        Assert.Equal(NodeKind.Unknown, futureNode!.Kind);
        Assert.True(loaded.TryGetNode(b.Id, out var intactNode));
        Assert.Equal(NodeKind.Class, intactNode!.Kind);
        Assert.Equal(RelationshipKind.Unknown, Assert.Single(loaded.Edges).Kind);

        // The aggregating paths must survive too.
        var stats = await store.GetStatisticsAsync();
        Assert.Equal(1, stats.NodesByKind[NodeKind.Unknown]);
        Assert.Equal(1, stats.EdgesByKind[RelationshipKind.Unknown]);

        var byIds = await store.GetNodesByIdsAsync([a.Id]);
        Assert.Equal(NodeKind.Unknown, Assert.Single(byIds).Kind);
    }

    [Fact]
    public async Task FindNodes_MatchesNameOrFqn_AndRespectsLimit()
    {
        var graph = new CodeGraph();
        for (int i = 0; i < 5; i++)
        {
            graph.AddNode(Type($"Widget{i}"));
        }

        graph.AddNode(Type("Gadget"));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        var widgets = await store.FindNodesAsync("Widget%");
        Assert.Equal(5, widgets.Count);
        Assert.All(widgets, n => Assert.StartsWith("Widget", n.Name));

        var limited = await store.FindNodesAsync("%", limit: 2);
        Assert.Equal(2, limited.Count);

        // No wildcards: matches the fully qualified name exactly (name alone is just "Gadget").
        var byFqn = await store.FindNodesAsync("N.Gadget");
        Assert.Single(byFqn);
        Assert.Equal("Gadget", byFqn[0].Name);
    }

    [Fact]
    public async Task FindNodes_OffsetPagesThroughEveryMatchOnce_AndCountNodesGivesTheTotal()
    {
        var graph = new CodeGraph();
        for (int i = 0; i < 5; i++)
        {
            graph.AddNode(Type($"Widget{i}"));
        }

        // Two nodes sharing one FQN: only the id tie-break keeps the order total, so no page repeats one.
        graph.AddNode(Type("WidgetTwin"));
        graph.AddNode(Type("WidgetTwin", NodeKind.Interface));
        graph.AddNode(Type("Gadget"));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        Assert.Equal(7, await store.CountNodesAsync("Widget%"));
        Assert.Equal(0, await store.CountNodesAsync("Nothing%"));

        var all = await store.FindNodesAsync("Widget%", limit: 50);
        var paged = new List<SymbolNode>();
        for (int offset = 0; offset < 7; offset += 2)
        {
            paged.AddRange(await store.FindNodesAsync("Widget%", limit: 2, offset: offset));
        }

        Assert.Equal(all.Select(static n => n.Id), paged.Select(static n => n.Id));
        Assert.Equal(7, paged.Select(static n => n.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(await store.FindNodesAsync("Widget%", limit: 2, offset: 7));
    }

    [Fact]
    public async Task GetEdges_FiltersByDirectionAndKind()
    {
        var a = Type("A");
        var b = Type("B");
        var c = Type("I", NodeKind.Interface);
        var graph = new CodeGraph();
        graph.AddNode(a);
        graph.AddNode(b);
        graph.AddNode(c);
        graph.AddEdge(new RelationshipEdge(a.Id, b.Id, RelationshipKind.Calls));
        graph.AddEdge(new RelationshipEdge(a.Id, c.Id, RelationshipKind.Implements));
        graph.AddEdge(new RelationshipEdge(b.Id, a.Id, RelationshipKind.Calls));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        Assert.Equal(2, (await store.GetEdgesAsync(a.Id, EdgeDirection.Outgoing)).Count);

        var incoming = await store.GetEdgesAsync(a.Id, EdgeDirection.Incoming);
        Assert.Single(incoming);
        Assert.Equal(b.Id, incoming[0].SourceId);

        var calls = await store.GetEdgesAsync(a.Id, EdgeDirection.Outgoing, RelationshipKind.Calls);
        Assert.Single(calls);
        Assert.Equal(b.Id, calls[0].TargetId);

        Assert.Equal(3, (await store.GetEdgesAsync(a.Id, EdgeDirection.Both)).Count);
    }

    [Fact]
    public async Task Traverse_TagsDepth_RespectsCaps_ExcludesContainment()
    {
        // Call chain M0 -> M1 -> ... -> M10 (each calls the next).
        var graph = new CodeGraph();
        var chain = new List<SymbolNode>();
        for (int i = 0; i <= 10; i++)
        {
            var node = SymbolNode.Create(NodeKind.Method, $"M{i}", $"N.M{i:D2}()", "m.cs", new SourceSpan(i, i + 1));
            chain.Add(node);
            graph.AddNode(node);
        }

        for (int i = 0; i < 10; i++)
        {
            graph.AddEdge(new RelationshipEdge(chain[i].Id, chain[i + 1].Id, RelationshipKind.Calls));
        }

        // A containment edge into the tail must NOT be traversed.
        var host = SymbolNode.Create(NodeKind.Class, "Host", "N.Host", "h.cs", new SourceSpan(0, 1));
        graph.AddNode(host);
        graph.AddEdge(new RelationshipEdge(host.Id, chain[10].Id, RelationshipKind.Contains));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        // Dependents of the tail, depth-capped at 5: M9(d1), M8(d2), M7(d3), M6(d4), M5(d5).
        var dependents = await store.TraverseAsync(chain[10].Id, EdgeDirection.Incoming, maxDepth: 5, maxResults: 500);
        Assert.Equal(5, dependents.Count);
        Assert.Equal(chain[9].Id, dependents[0].Node.Id);
        Assert.Equal(1, dependents[0].Depth);
        Assert.Equal(5, dependents[^1].Depth);
        Assert.DoesNotContain(dependents, r => r.Node.Id == host.Id);

        // Result cap is honored independently of depth.
        var capped = await store.TraverseAsync(chain[10].Id, EdgeDirection.Incoming, maxDepth: 100, maxResults: 3);
        Assert.Equal(3, capped.Count);

        // Outgoing dependencies from the head, depth-capped at 4: M1..M4.
        var dependencies = await store.TraverseAsync(chain[0].Id, EdgeDirection.Outgoing, maxDepth: 4, maxResults: 500);
        Assert.Equal(4, dependencies.Count);
        Assert.Equal(chain[1].Id, dependencies[0].Node.Id);

        // Several starts in one walk: each node at its shortest depth from ANY start, and no start
        // is returned — M8 is a start, so M7 is 1 hop away (not 3 from M10) and M8 is not listed.
        // "service.save()" names the service only to reach save: the first step of a walk, never a later one.
        var service = SymbolNode.Create(NodeKind.FrontendValue, "service", "s.ts#service");
        var save = SymbolNode.Create(NodeKind.FrontendFunction, "save", "s.ts#save");
        var other = SymbolNode.Create(NodeKind.FrontendFunction, "other", "o.ts#other");
        var naming = new CodeGraph();
        foreach (var node in new[] { service, save, other })
        {
            naming.AddNode(node);
        }

        naming.AddEdge(new RelationshipEdge(service.Id, save.Id, RelationshipKind.Uses));
        naming.AddEdge(new RelationshipEdge(other.Id, service.Id, RelationshipKind.UsesMember));
        await using (var held = await TestGraph.CreateAsync(naming))
        {
            Assert.Equal([service.Id], (await held.Store.TraverseAsync(save.Id, EdgeDirection.Incoming)).Select(static r => r.Node.Id));
            Assert.Equal([other.Id], (await held.Store.TraverseAsync(service.Id, EdgeDirection.Incoming)).Select(static r => r.Node.Id));
            Assert.Empty(await held.Store.TraverseAsync(other.Id, EdgeDirection.Outgoing));
        }

        var fromMany = await store.TraverseAsync([chain[10].Id, chain[8].Id], EdgeDirection.Incoming, maxDepth: 2, maxResults: 500);
        Assert.Equal(
            new[] { (chain[7].Id, 1), (chain[9].Id, 1), (chain[6].Id, 2) },
            fromMany.Select(static r => (r.Node.Id, r.Depth)).ToList());
        Assert.Empty(await store.TraverseAsync(Array.Empty<string>(), EdgeDirection.Incoming));
    }

    [Fact]
    public async Task Save_FailingMidWrite_LeavesPreviousGraphIntact()
    {
        var keep = Type("Keep");
        var v1 = new CodeGraph();
        v1.AddNode(keep);

        await using var store = NewStore();
        await store.SaveAsync(v1, [], NoMeta);

        // The file records are enumerated during the write transaction, after nodes and edges have
        // gone into the temp database but before it is committed and swapped in. Throwing partway
        // through deterministically interrupts the write mid-flight — no timing races.
        var v2 = new CodeGraph();
        v2.AddNode(Type("New"));
        string tempPath = store.DatabasePath + ".tmp";

        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(v2, FailPartwayThrough(), NoMeta));

        // The live graph is untouched and the partial temp database was cleaned up.
        var loaded = await store.LoadGraphAsync();
        Assert.Equal(1, loaded.NodeCount);
        Assert.True(loaded.ContainsNode(keep.Id));
        Assert.False(File.Exists(tempPath));

        static IEnumerable<FileRecord> FailPartwayThrough()
        {
            yield return new FileRecord("first.cs", "hash");
            throw new IOException("simulated failure mid-write");
        }
    }

    [Fact]
    public async Task Save_ReplacesLeftoverTempFromCrashedRun_WithoutReadingIt()
    {
        var keep = Type("Keep");
        var v1 = new CodeGraph();
        v1.AddNode(keep);

        await using var store = NewStore();
        await store.SaveAsync(v1, [], NoMeta);

        // Simulate a crashed prior run: a stale temp file left next to the live database.
        await File.WriteAllTextAsync(store.DatabasePath + ".tmp", "garbage-not-a-database");

        // The live graph is authoritative regardless of the stale temp...
        Assert.Equal(1, (await store.LoadGraphAsync()).NodeCount);

        // ...and the next save cleans the temp up and succeeds.
        var v2 = new CodeGraph();
        v2.AddNode(keep);
        v2.AddNode(Type("Add"));
        await store.SaveAsync(v2, [], NoMeta);

        Assert.Equal(2, (await store.LoadGraphAsync()).NodeCount);
        Assert.False(File.Exists(store.DatabasePath + ".tmp"));
    }

    [Fact]
    public async Task Save_ReflectsIncrementalChanges_AddedRemovedPreserved()
    {
        var keep = Type("Keep");
        var drop = Type("Drop");
        var v1 = new CodeGraph();
        v1.AddNode(keep);
        v1.AddNode(drop);

        await using var store = NewStore();
        await store.SaveAsync(v1, [new FileRecord("Keep.cs", "h1"), new FileRecord("Drop.cs", "h1")], NoMeta);

        // Incremental result: Drop removed, Add introduced, Keep preserved.
        var add = Type("Add");
        var v2 = new CodeGraph();
        v2.AddNode(keep);
        v2.AddNode(add);
        await store.SaveAsync(v2, [new FileRecord("Keep.cs", "h1"), new FileRecord("Add.cs", "h2")], NoMeta);

        var loaded = await store.LoadGraphAsync();
        Assert.True(loaded.ContainsNode(keep.Id));
        Assert.True(loaded.ContainsNode(add.Id));
        Assert.False(loaded.ContainsNode(drop.Id));

        var hashes = await store.GetFileHashesAsync();
        Assert.Equal(new[] { "Add.cs", "Keep.cs" }, hashes.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("h2", hashes["Add.cs"]);
    }

    [Fact]
    public async Task WalMode_AllowsConcurrentReadDuringWrite()
    {
        var graph = new CodeGraph();
        graph.AddNode(Type("A"));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Pooling = false,
        }.ToString();

        await using var writer = new SqliteConnection(connectionString);
        await writer.OpenAsync();

        await using (var pragma = writer.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode;";
            string mode = (string)(await pragma.ExecuteScalarAsync())!;
            Assert.Equal("wal", mode.ToLowerInvariant());
        }

        await using var transaction = (SqliteTransaction)await writer.BeginTransactionAsync();
        await using (var insert = writer.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES('probe', '1');";
            await insert.ExecuteNonQueryAsync();
        }

        // A separate reader queries the committed snapshot while the write is open — WAL means no lock error.
        await using var reader = new SqliteConnection(connectionString);
        await reader.OpenAsync();
        await using var read = reader.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM nodes;";
        Assert.Equal(1, Convert.ToInt32(await read.ExecuteScalarAsync()));

        await transaction.RollbackAsync();
    }

    private static SymbolNode Endpoint(string route) =>
        SymbolNode.Create(NodeKind.Endpoint, route, $"GET {route}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode CallSite(string route, int line) =>
        SymbolNode.Create(NodeKind.FrontendCallSite, route, $"GET src/orders.ts:{line}:1", "/abs/src/orders.ts", new SourceSpan(line, line + 1));

    private static RelationshipEdge Linked(SymbolNode callSite, SymbolNode endpoint) =>
        new(callSite.Id, endpoint.Id, RelationshipKind.CallsEndpoint);

    private async Task<long> ExecutePragmaAsync(string sql)
    {
        string connectionString = new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() is long value ? value : 0;
    }

    /// <summary>A marker a full rebuild would lose: SaveAsync builds a fresh file, whose user_version is 0.</summary>
    private Task SetMarkerAsync() => ExecutePragmaAsync("PRAGMA user_version = 7;");

    private Task<long> MarkerAsync() => ExecutePragmaAsync("PRAGMA user_version;");

    [Fact]
    public async Task ReplaceEdges_ReplacesOnlyThatKind_InPlace_AndKeepsEverythingElse()
    {
        // `link` used to load the whole graph and rewrite the whole file (a full-size temp
        // copy plus its WAL) to change only its CallsEndpoint edges.
        var orders = Endpoint("/api/orders");
        var customers = Endpoint("/api/customers");
        var listOrders = CallSite("/orders", 1);
        var listCustomers = CallSite("/customers", 2);
        var handler = Type("OrdersHandler");
        var graph = new CodeGraph();
        foreach (var node in new[] { orders, customers, listOrders, listCustomers, handler })
        {
            graph.AddNode(node);
        }

        graph.AddEdge(new RelationshipEdge(orders.Id, handler.Id, RelationshipKind.HandledBy));
        graph.AddEdge(Linked(listOrders, orders));
        graph.AddEdge(Linked(listCustomers, orders)); // stale: must go
        graph.AddExternalCall(new ExternalCall(handler.Id, "Ext.Api.Call()", "Ext.Api", "Ext", "OrdersHandler.cs", 5, 1));

        await using var store = NewStore();
        await store.SaveAsync(
            graph,
            [new FileRecord("OrdersHandler.cs", "h1")],
            new Dictionary<string, string> { [MetaKeys.SolutionPath] = "Shop.sln", [MetaKeys.LinkerLastRun] = "old" });
        await SetMarkerAsync();

        await store.ReplaceEdgesAsync(
            RelationshipKind.CallsEndpoint,
            [Linked(listOrders, orders), Linked(listCustomers, customers)],
            new Dictionary<string, string> { [MetaKeys.LinkerLastRun] = "new", [MetaKeys.SchemaVersion] = "999" });

        Assert.Equal(7, await MarkerAsync()); // the file was updated, not rebuilt
        Assert.False(File.Exists(DbPath + ".tmp"));

        var loaded = await store.LoadGraphAsync();
        var linked = loaded.Edges.Where(e => e.Kind == RelationshipKind.CallsEndpoint).ToHashSet();
        Assert.True(linked.SetEquals([Linked(listOrders, orders), Linked(listCustomers, customers)]));
        Assert.Contains(new RelationshipEdge(orders.Id, handler.Id, RelationshipKind.HandledBy), loaded.Edges);
        Assert.Equal(3, loaded.EdgeCount);
        Assert.Equal(5, loaded.NodeCount);
        Assert.Single(loaded.ExternalCalls);

        var meta = await store.GetMetaAsync();
        Assert.Equal("new", meta[MetaKeys.LinkerLastRun]);
        Assert.Equal("Shop.sln", meta[MetaKeys.SolutionPath]);
        Assert.Equal("5", meta[MetaKeys.SchemaVersion]); // never overwritten by a caller
        Assert.Equal("h1", (await store.GetFileHashesAsync())["OrdersHandler.cs"]);
    }

    [Fact]
    public async Task ReplaceEdges_SkipsAnEdgeWhoseNodeIsGone_AndRejectsAnotherKind()
    {
        var orders = Endpoint("/api/orders");
        var listOrders = CallSite("/orders", 1);
        var graph = new CodeGraph();
        graph.AddNode(orders);
        graph.AddNode(listOrders);
        graph.AddEdge(Linked(listOrders, orders));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        // Computed from a call site a concurrent analyze-ts has since removed: never stored dangling.
        var removed = CallSite("/gone", 9);
        await store.ReplaceEdgesAsync(RelationshipKind.CallsEndpoint, [Linked(listOrders, orders), Linked(removed, orders)], NoMeta);
        Assert.Equal(Linked(listOrders, orders), Assert.Single((await store.LoadGraphAsync()).Edges));

        await Assert.ThrowsAsync<ArgumentException>(() => store.ReplaceEdgesAsync(
            RelationshipKind.CallsEndpoint, [new RelationshipEdge(listOrders.Id, orders.Id, RelationshipKind.Calls)], NoMeta));
        Assert.Equal(Linked(listOrders, orders), Assert.Single((await store.LoadGraphAsync()).Edges));
    }

    [Fact]
    public async Task ReplaceEdges_FailingMidWrite_RollsBackEveryChange()
    {
        var orders = Endpoint("/api/orders");
        var customers = Endpoint("/api/customers");
        var listOrders = CallSite("/orders", 1);
        var graph = new CodeGraph();
        graph.AddNode(orders);
        graph.AddNode(customers);
        graph.AddNode(listOrders);
        graph.AddEdge(Linked(listOrders, orders));

        await using var store = NewStore();
        await store.SaveAsync(
            graph,
            [],
            new Dictionary<string, string> { [MetaKeys.LinkerLastRun] = "old", [MetaKeys.LinkerBasePathPrefix] = "/api" });

        // The meta is written last, after the edge rows and the removed meta keys have changed;
        // failing there must undo them all.
        await Assert.ThrowsAsync<IOException>(() => store.ReplaceEdgesAsync(
            RelationshipKind.CallsEndpoint, [Linked(listOrders, customers)], new FailingMeta(), [MetaKeys.LinkerBasePathPrefix]));

        Assert.Equal(Linked(listOrders, orders), Assert.Single((await store.LoadGraphAsync()).Edges));
        var meta = await store.GetMetaAsync();
        Assert.Equal("old", meta[MetaKeys.LinkerLastRun]);
        Assert.Equal("/api", meta[MetaKeys.LinkerBasePathPrefix]);
    }

    [Fact]
    public async Task PartialWrites_RemoveTheGivenMetaKeys_InTheSameWrite_ButNeverTheSchemaVersion()
    {
        // A partial write updates the meta table in place, so a producer's key that has no value
        // this run (no git, nothing excluded) must be removed explicitly — a full save drops it by
        // leaving it out of the rebuilt table.
        var orders = Endpoint("/api/orders");
        var listOrders = CallSite("/orders", 1);
        var graph = new CodeGraph();
        graph.AddNode(orders);
        graph.AddNode(listOrders);

        await using var store = NewStore();
        await store.SaveAsync(graph, [], new Dictionary<string, string>
        {
            [MetaKeys.SolutionPath] = "Shop.sln",
            [MetaKeys.FrontendGitCommit] = "1111111111111111111111111111111111111111",
            [MetaKeys.FrontendExcludePatterns] = "e2e",
            [MetaKeys.FrontendExcludedFiles] = "3",
            [MetaKeys.LinkerBasePathPrefix] = "/api",
        });
        string schemaVersion = (await store.GetMetaAsync())[MetaKeys.SchemaVersion];

        await store.ReplaceNodesAsync(
            Slnmap.Analysis.TsArtifactFacts.NodeKinds,
            [listOrders],
            new Dictionary<string, string> { [MetaKeys.FrontendLastAnalyzed] = "now", [MetaKeys.FrontendExcludePatterns] = "src/legacy/**" },
            [MetaKeys.FrontendGitCommit, MetaKeys.FrontendExcludedFiles, MetaKeys.FrontendExcludePatterns, MetaKeys.SchemaVersion, "never_written"]);

        var meta = await store.GetMetaAsync();
        Assert.False(meta.ContainsKey(MetaKeys.FrontendGitCommit));
        Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludedFiles));
        Assert.Equal("src/legacy/**", meta[MetaKeys.FrontendExcludePatterns]); // in both: removed first, so the new value stands
        Assert.Equal("now", meta[MetaKeys.FrontendLastAnalyzed]);
        Assert.Equal("Shop.sln", meta[MetaKeys.SolutionPath]);
        Assert.Equal(schemaVersion, meta[MetaKeys.SchemaVersion]);

        await store.ReplaceEdgesAsync(
            RelationshipKind.CallsEndpoint, [Linked(listOrders, orders)], NoMeta, [MetaKeys.LinkerBasePathPrefix, MetaKeys.SchemaVersion]);

        meta = await store.GetMetaAsync();
        Assert.False(meta.ContainsKey(MetaKeys.LinkerBasePathPrefix));
        Assert.Equal(schemaVersion, meta[MetaKeys.SchemaVersion]); // so the next partial write is not refused
        Assert.Equal("Shop.sln", meta[MetaKeys.SolutionPath]);
        Assert.Equal(Linked(listOrders, orders), Assert.Single((await store.LoadGraphAsync()).Edges));
    }

    [Fact]
    public async Task PartialWrites_RefuseADatabaseOfAnotherSchemaVersion()
    {
        await using var store = NewStore();
        await store.SaveAsync(new CodeGraph(), [], NoMeta);
        await ExecutePragmaAsync("UPDATE meta SET value = '1' WHERE key = 'schema_version';");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReplaceEdgesAsync(RelationshipKind.CallsEndpoint, [], NoMeta));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReplaceNodesAsync([NodeKind.FrontendCallSite], [], NoMeta));
    }

    [Fact]
    public async Task ReplaceNodes_InPlace_MatchesTheInMemoryMergeRule()
    {
        // analyze-ts had the same full load + full rewrite as link. Its in-place replacement must
        // give exactly what TsArtifactFacts.MergeIntoGraph gives in memory.
        var orders = Endpoint("/api/orders");
        var handler = Type("OrdersHandler");
        var kept = CallSite("/orders", 1);          // still extracted: keeps its edge
        var renamed = CallSite("/orders/{x}", 2);   // same position, new template: updated, keeps its edge
        var gone = CallSite("/customers", 3);       // no longer extracted: removed with its edges
        var unresolved = SymbolNode.Create(
            NodeKind.UnresolvedCallSite, "dynamic-base-url: env", "GET dynamic-base-url src/a.ts:4:1", "/abs/src/a.ts", new SourceSpan(4, 5));
        var existing = new CodeGraph();
        foreach (var node in new[] { orders, handler, kept, renamed, gone, unresolved })
        {
            existing.AddNode(node);
        }

        existing.AddEdge(new RelationshipEdge(orders.Id, handler.Id, RelationshipKind.HandledBy));
        existing.AddEdge(Linked(kept, orders));
        existing.AddEdge(Linked(renamed, orders));
        existing.AddEdge(Linked(gone, orders));
        existing.AddEdge(new RelationshipEdge(handler.Id, gone.Id, RelationshipKind.References));
        existing.AddDisclosure(new Disclosure(DisclosureKinds.RouteConvention, "X", "Program.cs", 1));

        var added = CallSite("/invoices", 5);
        SymbolNode[] newNodes = [kept, renamed with { Name = "/orders/{id}" }, added, added with { Name = "/duplicate" }];

        await using var store = NewStore();
        await store.SaveAsync(existing, [new FileRecord("a.cs", "h")], new Dictionary<string, string> { [MetaKeys.SolutionPath] = "Shop.sln" });
        await SetMarkerAsync();

        await store.ReplaceNodesAsync(
            Slnmap.Analysis.TsArtifactFacts.NodeKinds,
            newNodes,
            new Dictionary<string, string> { [MetaKeys.FrontendLastAnalyzed] = "now" });

        var expected = Slnmap.Analysis.TsArtifactFacts.MergeIntoGraph(existing, newNodes);
        var loaded = await store.LoadGraphAsync();
        Assert.True(expected.Nodes.ToHashSet().SetEquals(loaded.Nodes));
        Assert.True(expected.Edges.ToHashSet().SetEquals(loaded.Edges));
        Assert.True(expected.FactsEqual(loaded));
        Assert.Equal(5, loaded.NodeCount);
        Assert.Equal(3, loaded.EdgeCount);
        Assert.Equal(7, await MarkerAsync());

        var meta = await store.GetMetaAsync();
        Assert.Equal("now", meta[MetaKeys.FrontendLastAnalyzed]);
        Assert.Equal("Shop.sln", meta[MetaKeys.SolutionPath]);
        Assert.Equal("h", (await store.GetFileHashesAsync())["a.cs"]);

        // A node of a kind that is not being replaced is refused, and nothing changes.
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReplaceNodesAsync(Slnmap.Analysis.TsArtifactFacts.NodeKinds, [handler], NoMeta));
        Assert.True(expected.Nodes.ToHashSet().SetEquals((await store.LoadGraphAsync()).Nodes));
    }

    [Fact]
    public async Task ReplaceEdges_StoresAndComparesLocations_AsAFullSaveDoes()
    {
        // Schema v3 edges carry where their first reference is written. An in-place replacement
        // stores it as SaveAsync does (the file only when it is not the source node's), rewrites an
        // edge whose reference moved, and leaves other kinds' locations alone.
        var place = SymbolNode.Create(NodeKind.Method, "Place", "Shop.Orders.Place()", "Orders.cs", new SourceSpan(10, 200));
        var audit = SymbolNode.Create(NodeKind.Method, "Audit", "Shop.Orders.Audit()", "Orders.cs", new SourceSpan(210, 400));
        var save = SymbolNode.Create(NodeKind.Method, "Save", "Shop.Repo.Save()", "Repo.cs", new SourceSpan(0, 50));
        var referenced = new RelationshipEdge(audit.Id, save.Id, RelationshipKind.References) { Location = new EdgeLocation("OrdersPart.cs", 7) };
        var graph = new CodeGraph();
        foreach (var node in new[] { place, audit, save })
        {
            graph.AddNode(node);
        }

        graph.AddEdge(new RelationshipEdge(place.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("Orders.cs", 40) });
        graph.AddEdge(referenced);
        graph.AddExternalBase(new ExternalBase(place.Id, "Acme.Pipeline.IStep", "Acme.Pipeline", "Acme.Pipeline", ExternalBaseKinds.Interface, "Orders.cs", 5));
        graph.AddMappingPair(new MappingPair(
            "Shop.Order", "Shop.OrderSummaryDto", MappingPairKinds.MapsterNewConfig, place.Id, "Orders.cs", 60, "Id,ContactEmail", null));

        await using var store = NewStore();
        await store.SaveAsync(graph, [], NoMeta);

        await store.ReplaceEdgesAsync(
            RelationshipKind.Calls,
            [
                new RelationshipEdge(place.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("OrdersPart.cs", 12) }, // moved to the other part
                new RelationshipEdge(audit.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("Orders.cs", 300) },
                new RelationshipEdge(audit.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("Orders.cs", 250) }, // the earliest comes first
            ],
            NoMeta);

        var expected = new CodeGraph();
        foreach (var node in new[] { place, audit, save })
        {
            expected.AddNode(node);
        }

        expected.AddEdge(new RelationshipEdge(place.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("OrdersPart.cs", 12) });
        expected.AddEdge(new RelationshipEdge(audit.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("Orders.cs", 250), MoreSpans = [300] });
        expected.AddEdge(referenced);
        var loaded = await store.LoadGraphAsync();
        Assert.True(expected.EdgesEqual(loaded));
        Assert.True(graph.FactsEqual(loaded)); // facts are not an edge replacement's to touch
        Assert.Equal(1, await ExecutePragmaAsync($"SELECT COUNT(*) FROM edges WHERE kind = 'Calls' AND source_id = '{audit.Id}' AND file IS NULL AND span_start = 250 AND more_spans = '300';"));
        Assert.Equal(1, await ExecutePragmaAsync($"SELECT COUNT(*) FROM edges WHERE kind = 'Calls' AND source_id = '{place.Id}' AND file = 'OrdersPart.cs' AND span_start = 12;"));

        // A location that goes away is cleared, not kept from the previous run.
        await store.ReplaceEdgesAsync(RelationshipKind.Calls, [new RelationshipEdge(place.Id, save.Id, RelationshipKind.Calls)], NoMeta);

        var call = Assert.Single(await store.GetEdgesAsync(save.Id, EdgeDirection.Incoming, RelationshipKind.Calls));
        Assert.Equal(place.Id, call.SourceId);
        Assert.Null(call.Location);
        Assert.Equal(referenced.Location, Assert.Single(await store.GetEdgesAsync(save.Id, EdgeDirection.Incoming, RelationshipKind.References)).Location);
    }

    [Fact]
    public async Task ReplaceNodes_KeepsEdgeLocationsAndFacts_EvenWhenAKeptNodesFileMoves()
    {
        // A stored edge's file is NULL when it is the source node's own, so a kept node that moves
        // to another file must not take its edges' locations along: the in-memory merge keeps them
        // where they were. File-owned facts (external bases, mapping pairs) are not the replaced
        // kinds' and stay, exactly as MergeIntoGraph carries them — also when a node is removed.
        var order = SymbolNode.Create(NodeKind.Class, "Order", "Shop.Order", "Order.cs", new SourceSpan(0, 100));
        var handler = SymbolNode.Create(NodeKind.Class, "OrdersHandler", "Shop.OrdersHandler", "OrdersHandler.cs", new SourceSpan(0, 100));
        var save = SymbolNode.Create(NodeKind.Method, "Save", "Shop.Repo.Save()", "Repo.cs", new SourceSpan(0, 50));
        var site = CallSite("/orders", 1);
        var gone = CallSite("/customers", 2);
        var existing = new CodeGraph();
        foreach (var node in new[] { order, handler, save, site, gone })
        {
            existing.AddNode(node);
        }

        existing.AddEdge(new RelationshipEdge(handler.Id, save.Id, RelationshipKind.Calls) { Location = new EdgeLocation("OrdersHandler.cs", 42) });
        existing.AddEdge(new RelationshipEdge(site.Id, save.Id, RelationshipKind.References) { Location = new EdgeLocation("/abs/src/orders.ts", 3) });
        existing.AddEdge(new RelationshipEdge(gone.Id, save.Id, RelationshipKind.References) { Location = new EdgeLocation("/abs/src/orders.ts", 9) });
        existing.AddExternalBase(new ExternalBase(
            handler.Id, "Acme.Pipeline.IStep<TIn, TOut>", "Acme.Pipeline", "Acme.Pipeline", ExternalBaseKinds.Interface, "OrdersHandler.cs", 20));
        existing.AddMappingPair(new MappingPair(
            "Shop.Order", "Shop.OrderSummaryDto", MappingPairKinds.MapsterNewConfig, save.Id, "Mappings.cs", 31, "Id,ContactEmail", null));
        SymbolNode[] newNodes = [site with { FilePath = "/moved/src/orders.ts" }];

        await using var store = NewStore();
        await store.SaveAsync(existing, [], NoMeta);
        await store.ReplaceNodesAsync(Slnmap.Analysis.TsArtifactFacts.NodeKinds, newNodes, NoMeta);

        var expected = Slnmap.Analysis.TsArtifactFacts.MergeIntoGraph(existing, newNodes);
        var loaded = await store.LoadGraphAsync();
        Assert.True(expected.Nodes.ToHashSet().SetEquals(loaded.Nodes));
        Assert.True(expected.EdgesEqual(loaded));
        Assert.True(expected.FactsEqual(loaded));
        Assert.Equal(expected.FactCount, loaded.FactCount);
        Assert.False(loaded.ContainsNode(gone.Id));
        Assert.Equal(new EdgeLocation("/abs/src/orders.ts", 3), loaded.Edges.Single(e => e.SourceId == site.Id).Location);
        Assert.Single(await store.GetExternalBasesAsync(handler.Id));
        Assert.Single(await store.GetMappingPairsFromTypeAsync(order.Id));
    }

    private sealed class FailingMeta : IReadOnlyDictionary<string, string>
    {
        public string this[string key] => throw new KeyNotFoundException(key);

        public IEnumerable<string> Keys => [];

        public IEnumerable<string> Values => [];

        public int Count => 1;

        public bool ContainsKey(string key) => false;

        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
        {
            value = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            yield return new KeyValuePair<string, string>(MetaKeys.LinkerLastRun, "new");
            throw new IOException("simulated failure mid-write");
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
