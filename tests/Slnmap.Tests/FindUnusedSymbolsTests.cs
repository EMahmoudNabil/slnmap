using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// v0.14.0 Phase 4: find_unused_symbols (docs/EXPANSION-SPECS.md §5; RELEASE-PLAN-v0.14.0.md).
/// Fixture: FixtureLib/UnusedSymbolsFixture.cs — one symbol per rule.
/// </summary>
public sealed class FindUnusedSymbolsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));

    public FindUnusedSymbolsTests() => Directory.CreateDirectory(_root);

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
    public async Task Fixture_ReportsTheUnusedAndExcludesEverythingReachedAnotherWay()
    {
        string output = await RunOnFixtureAsync("FixtureLib", null);

        Assert.StartsWith("CAVEAT: zero static references != dead code.", output, StringComparison.Ordinal);

        // Reported.
        Assert.Contains("[Class] Fixture.Lib.Unused.NeverReferenced —", output, StringComparison.Ordinal);
        Assert.Contains("[Method] Fixture.Lib.Unused.NeverReferenced.NeverCalled() —", output, StringComparison.Ordinal);
        Assert.Contains("[Class] Fixture.Lib.Unused.InternalNeverReferenced —", output, StringComparison.Ordinal);
        Assert.Contains("[Method] Fixture.Lib.Unused.ExtensionCaller.Call() —", output, StringComparison.Ordinal);
        // Its members only use each other: self-references do not make a type used.
        Assert.Contains("[Class] Fixture.Lib.Unused.PrivateOnly —", output, StringComparison.Ordinal);

        // Used through something it contains (the extension method is called).
        Assert.DoesNotContain("Fixture.Lib.Unused.UsedOnlyThroughExtension —", output, StringComparison.Ordinal);
        Assert.DoesNotContain("UsedOnlyThroughExtension.Twice(int)", output, StringComparison.Ordinal);

        // Reached through a base type / interface — excluded and counted.
        Assert.DoesNotContain("UnusedDerived.Hook()", output, StringComparison.Ordinal);
        Assert.DoesNotContain("ExternalInterfaceImplementor.Dispose()", output, StringComparison.Ordinal);
        Assert.Contains("override(s)", output, StringComparison.Ordinal);
        Assert.Contains("interface implementation(s)", output, StringComparison.Ordinal);

        // Framework-shaped type: listed, but in the lower-confidence section, never hidden.
        int lowerConfidence = output.IndexOf("Lower confidence", StringComparison.Ordinal);
        int implementor = output.IndexOf("Fixture.Lib.Unused.ExternalInterfaceImplementor —", StringComparison.Ordinal);
        Assert.True(lowerConfidence > 0 && implementor > lowerConfidence, "framework-shaped type must be listed under 'Lower confidence'");

        // A record is not "framework-derived" just for its synthesized IEquatable<itself>.
        Assert.True(
            output.IndexOf("[Record] Fixture.Lib.Unused.UnusedRecord —", StringComparison.Ordinal) is > 0 and var record
                && (lowerConfidence < 0 || record < lowerConfidence),
            "UnusedRecord must be in the main list, not the lower-confidence section");

        // Private members are never searched.
        Assert.DoesNotContain("PrivateOnly.Hidden()", output, StringComparison.Ordinal);
        Assert.Contains("private and protected members are not", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KindFilter_NarrowsTheResult()
    {
        string output = await RunOnFixtureAsync("FixtureLib", "Method");

        Assert.Contains("NeverReferenced.NeverCalled()", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[Class]", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedInput_GetsSelfCorrectingMessages()
    {
        await using var store = await SeedAsync(new CodeGraph());
        var queries = new SlnmapQueries(store);

        string badKind = await queries.FindUnusedSymbolsAsync("all", "Widget");
        Assert.Contains("Unknown kind 'Widget'", badKind, StringComparison.Ordinal);
        Assert.Contains("Method", badKind, StringComparison.Ordinal);

        // Constructors are never edge targets, so they cannot be judged (QA finding 2).
        Assert.Contains("Unknown kind 'Constructor'", await queries.FindUnusedSymbolsAsync("all", "Constructor"), StringComparison.Ordinal);

        string badScope = await queries.FindUnusedSymbolsAsync("NoSuchProject", null);
        Assert.Contains("Unknown project 'NoSuchProject'", badScope, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyGraph_SaysZero_StillLeadsWithTheCaveat()
    {
        await using var store = await SeedAsync(new CodeGraph());
        string output = await new SlnmapQueries(store).FindUnusedSymbolsAsync("all", null);

        Assert.StartsWith("CAVEAT:", output, StringComparison.Ordinal);
        Assert.Contains("0 public/internal types and members with no incoming references (scope=all).", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task V1Graph_AsksForARebuildInsteadOfAnsweringWrong()
    {
        await using var store = await SeedAsync(new CodeGraph());
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE meta SET value = '1' WHERE key = 'schema_version';";
            await command.ExecuteNonQueryAsync();
        }

        string output = await new SlnmapQueries(store).FindUnusedSymbolsAsync("all", null);
        Assert.Contains("re-run 'slnmap analyze'", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForcedCap_IsDisclosed_AndStaysWithinTheOutputBudget()
    {
        var graph = new CodeGraph();
        var project = SymbolNode.Create(NodeKind.Project, "Big", "Big", Path.Combine(_root, "Big", "Big.csproj"));
        graph.AddNode(project);
        for (int i = 0; i < 300; i++)
        {
            graph.AddNode(SymbolNode.Create(
                NodeKind.Method, $"M{i}", $"Big.Holder.M{i}()", Path.Combine(_root, "Big", "Holder.cs"), new SourceSpan(i, i + 1), "Public"));
        }

        await using var store = await SeedAsync(graph);
        string output = await new SlnmapQueries(store).FindUnusedSymbolsAsync("all", null);

        Assert.Contains("300 public/internal types and members", output, StringComparison.Ordinal);
        Assert.Contains("showing 1-50 of 300", output, StringComparison.Ordinal);
        Assert.True(output.Length <= 12_000, $"output exceeded budget: {output.Length} chars");
    }

    /// <summary>
    /// A property is mostly read by name (a response object, a bound option), so hundreds of them stood before the first
    /// method. They are a number, unless they are asked for.
    /// </summary>
    [Fact]
    public async Task TypesAndMethods_ComeFirst_AndPropertiesAreACount()
    {
        var graph = new CodeGraph();
        string file = Path.Combine(_root, "Shop", "Order.cs");
        graph.AddNode(SymbolNode.Create(NodeKind.Project, "Shop", "Shop", Path.Combine(_root, "Shop", "Shop.csproj")));
        void Add(NodeKind kind, string name, string suffix = "") =>
            graph.AddNode(SymbolNode.Create(kind, name, $"Shop.A.{name}{suffix}", file, new SourceSpan(0, 1), "Public"));
        Add(NodeKind.Field, "Aardvark");
        Add(NodeKind.Property, "Total");
        Add(NodeKind.Property, "Tax");
        Add(NodeKind.Method, "Recount", "()");
        Add(NodeKind.Class, "Zebra");
        await using var store = await SeedAsync(graph);
        var queries = new SlnmapQueries(store);

        string all = await queries.FindUnusedSymbolsAsync("all", null);

        int[] places = [.. new[] { "[Method] Shop.A.Recount", "[Class] Shop.A.Zebra", "[Field] Shop.A.Aardvark" }.Select(r => all.IndexOf(r, StringComparison.Ordinal))];
        Assert.All(places, static p => Assert.True(p > 0));
        Assert.Equal(places.Order(), places);
        Assert.Contains("3 public/internal types and members", all, StringComparison.Ordinal);
        Assert.DoesNotContain("[Property]", all, StringComparison.Ordinal);
        Assert.Contains("2 properties are not listed: most are read by name (serialization, binding, mapping). kind Property lists them.", all, StringComparison.Ordinal);
        Assert.Contains("[Property] Shop.A.Total", await queries.FindUnusedSymbolsAsync("all", "Property"), StringComparison.Ordinal);
    }

    private async Task<string> RunOnFixtureAsync(string scope, string? kind)
    {
        DotNet.Run($"restore \"{TestPaths.FixtureSolution}\"", TestPaths.RepoRoot);
        var snapshot = await new RoslynSolutionAnalyzer().AnalyzeAsync(TestPaths.FixtureSolution);

        // The fixture solution is a test bed full of deliberately unreferenced code, far past the
        // tool's cap; isolate this rule set's file (plus projects/namespaces for attribution and
        // containment), keeping the analyzer's real nodes, flags and edges.
        var isolated = new CodeGraph();
        foreach (var node in snapshot.Graph.Nodes.Where(n =>
            n.Kind is NodeKind.Project or NodeKind.Namespace
            || (n.FilePath?.EndsWith("UnusedSymbolsFixture.cs", StringComparison.Ordinal) ?? false)))
        {
            isolated.AddNode(node);
        }

        foreach (var edge in snapshot.Graph.Edges.Where(e => isolated.ContainsNode(e.SourceId) && isolated.ContainsNode(e.TargetId)))
        {
            isolated.AddEdge(edge);
        }

        await using var store = await SeedAsync(isolated);
        return await new SlnmapQueries(store).FindUnusedSymbolsAsync(scope, kind);
    }

    [Fact]
    public async Task ScopeFilter_CountsSymbolsWithoutASourceFile_InsteadOfDroppingThem()
    {
        // QA #10 (v0.14.1): a node with no FilePath can't be attributed to a project. Under a
        // project scope it used to vanish without a trace; scope 'all' still lists it.
        var graph = new CodeGraph();
        string projectDirectory = Path.Combine(_root, "Lib");
        graph.AddNode(SymbolNode.Create(NodeKind.Project, "Lib", "Lib", Path.Combine(projectDirectory, "Lib.csproj")));
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Located", "Lib.Located", Path.Combine(projectDirectory, "Located.cs"), new SourceSpan(0, 10), "Public"));
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Fileless", "Lib.Fileless", filePath: null, accessibility: "Public"));
        // A linked file outside every project directory (<Compile Include="..\Shared\X.cs">).
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Linked", "Lib.Linked", Path.Combine(_root, "Shared", "Linked.cs"), new SourceSpan(0, 10), "Public"));
        await using var store = await SeedAsync(graph);

        string scoped = await new SlnmapQueries(store).FindUnusedSymbolsAsync("Lib", "Class");
        Assert.Contains("Lib.Located", scoped, StringComparison.Ordinal);
        Assert.DoesNotContain("Lib.Fileless", scoped, StringComparison.Ordinal);
        Assert.DoesNotContain("Lib.Linked", scoped, StringComparison.Ordinal);
        Assert.Contains("Not shown: 2 unreferenced symbol(s) can't be attributed to 'Lib'", scoped, StringComparison.Ordinal);

        string all = await new SlnmapQueries(store).FindUnusedSymbolsAsync("all", "Class");
        Assert.Contains("Lib.Fileless", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Not shown:", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileWithAnAutoGeneratedHeader_IsExcludedAsGenerated_EvenAfterAByteOrderMark()
    {
        // The same classifier find_callers_of_external uses: an EF Core model snapshot is generated
        // by its "// <auto-generated />" first line (after a UTF-8 BOM), not by its name.
        var graph = new CodeGraph();
        string projectDirectory = Path.Combine(_root, "Shop");
        graph.AddNode(SymbolNode.Create(NodeKind.Project, "Shop", "Shop", Path.Combine(projectDirectory, "Shop.csproj")));

        string snapshot = Path.Combine(projectDirectory, "Migrations", "ShopContextModelSnapshot.cs");
        string handWritten = Path.Combine(projectDirectory, "Orders", "OrderArchive.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        Directory.CreateDirectory(Path.GetDirectoryName(handWritten)!);
        var withBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(snapshot, "// <auto-generated />\nnamespace Shop.Migrations;\n\npublic partial class ShopContextModelSnapshot { }\n", withBom);
        await File.WriteAllTextAsync(handWritten, "namespace Shop.Orders;\n\npublic class OrderArchive { }\n", withBom);
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "ShopContextModelSnapshot", "Shop.Migrations.ShopContextModelSnapshot", snapshot, new SourceSpan(0, 10), "Public"));
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "OrderArchive", "Shop.Orders.OrderArchive", handWritten, new SourceSpan(0, 10), "Public"));
        await using var store = await SeedAsync(graph);

        string output = await new SlnmapQueries(store).FindUnusedSymbolsAsync("Shop", "Class");

        Assert.Contains("[Class] Shop.Orders.OrderArchive —", output, StringComparison.Ordinal);
        Assert.DoesNotContain("ShopContextModelSnapshot", output, StringComparison.Ordinal);
        Assert.Contains("Excluded as reached another way: 1 in generated or package-injected files.", output, StringComparison.Ordinal);
    }

    private async Task<SqliteGraphStore> SeedAsync(CodeGraph graph)
    {
        string dbPath = Path.Combine(_root, $"{Guid.NewGuid():N}.db");
        var store = new SqliteGraphStore(dbPath);
        await store.SaveAsync(graph, [], new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" });
        return store;
    }
}
