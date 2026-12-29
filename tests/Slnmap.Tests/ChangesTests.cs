using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// `changes`: from the lines git says are different to the symbols they belong to, and from those to the
/// endpoints, the route pages and the test files. On a real repository, with a graph that has the symbols where
/// the files have them.
/// </summary>
public sealed class ChangesTests : IDisposable
{
    private const string Orders = """
        namespace Shop;

        public interface IOrders
        {
            int Load(int id);
        }

        /// <summary>Reads orders.</summary>
        [Audited(
            Level = 1,
            Reason = "orders [all]")]
        public class Orders : IOrders
        {
            private readonly int _limit = 10;

            /// <summary>Reads one.</summary>
            [Cached]
            public int Load(int id)
            {
                // the store is slow
                return Read(id);
            }

            private int Read(int id) => id;

            public int Alone() => 3;
        }

        """;

    private const string Rules = """
        namespace Shop;

        public class OrderRules
        {
            public OrderRules()
            {
                Limits.Check(1);
            }
        }

        """;

    private const string Limits = "namespace Shop;\n\npublic static class Limits\n{\n    public static void Check(int count) { }\n}\n";

    private const string Endpoints = """
        namespace Shop;

        public static class Endpoints
        {
            public static void Map(App app)
            {
                app.MapGet("/api/orders/{id}", Get)
                    .RequireAuthorization("orders");
            }

            private static int Get(int id, IOrders orders) => orders.Load(id);
        }

        """;

    private const string Tests = """
        namespace Shop.Tests;

        public class OrdersTests
        {
            [Fact]
            public void Loads() => Shared.Make().Load(1);
        }

        """;

    private const string Shared = "namespace Shop.Tests;\n\npublic static class Shared\n{\n    public static Orders Make() => new();\n}\n";

    private const string RulesTests = "namespace Shop.Tests;\n\npublic class RulesTests\n{\n    [Fact]\n    public void Holds() => new OrderRules();\n}\n";

    private const string List = "import { useOrders } from './useOrders'\n\nconst cache = new Map()\nexport const OrderList = () => {\n  return useOrders()\n}\n";

    private readonly GitSandbox _repo = new GitSandbox().Init();

    public ChangesTests()
    {
        _repo.Write("api/Shop/Orders.cs", Orders);
        _repo.Write("api/Shop/Rules.cs", Rules);
        _repo.Write("api/Shop/Limits.cs", Limits);
        _repo.Write("api/Shop/Endpoints.cs", Endpoints);
        _repo.Write("api/Shop/appsettings.json", "{}\n");
        _repo.Write("api/Shop.Tests/OrdersTests.cs", Tests);
        _repo.Write("api/Shop.Tests/Shared.cs", Shared);
        _repo.Write("api/Shop.Tests/RulesTests.cs", RulesTests);
        _repo.Write("web/src/orders/useOrders.ts", "export const useOrders = () => {\n  return api.get('/api/orders/1')\n}\n");
        _repo.Write("web/src/orders/OrderList.tsx", List);
        _repo.Write("web/src/app/orders/page.tsx", "export default function Page() {\n  return <OrderList />\n}\n");
        _repo.Write("web/src/orders/__tests__/OrderList.test.tsx", "const order = anOrder()\nit('shows', () => {\n  render(<OrderList />)\n})\n");
        _repo.Write("web/src/orders/__tests__/anOrder.ts", "export const anOrder = () => {\n  return 1\n}\n");
        _repo.Write(".gitignore", "*.db*\n");
        _repo.Commit();
    }

    public void Dispose() => _repo.Dispose();

    // ---- which symbol a changed line belongs to -------------------------------------------------

    [Theory]
    [InlineData("return Read(id);", "return Read(id + 1);", "Orders.Load")] // in a body: the member, not the type around it
    [InlineData("private int Read(int id) => id;", "private int Read(int id) => id + 1;", "Orders.Read")]
    [InlineData("    [Cached]\n", "    [Cached(5)]\n", "Orders.Load")]
    [InlineData("    [Cached]\n", "", "Orders.Load")] // a removed attribute changes what it stood on
    [InlineData("Level = 1,", "Level = 2,", "Orders")] // an attribute over several lines
    [InlineData("[Audited(\n", "[Audited(1,\n", "Orders")]
    [InlineData("    Level = 1,\n", "", "Orders")]
    [InlineData("    public int Alone() => 3;\n", "    // gone\n", "Orders")] // a member that made way for a comment
    [InlineData("    private readonly int _limit = 10;\n", "", "Orders")]
    public async Task AChangedLine_IsOfTheSymbolItIsWrittenFor(string from, string to, string symbol)
    {
        // The graph is of the code as it is after the change, as when someone asks about a branch.
        _repo.Edit("api/Shop/Orders.cs", from, to);
        var impact = await AskAsync();
        Assert.Equal([symbol], impact.Symbols.Select(static s => s.Name));
        Assert.Empty(impact.NotFollowed);
    }

    [Theory]
    [InlineData("// the store is slow", "// the store is fast")]
    [InlineData("/// <summary>Reads one.</summary>", "/// <summary>Reads one order.</summary>")]
    [InlineData("        // the store is slow\n", "")]
    [InlineData("        // the store is slow\n", "        /* the store\n           is slow */\n")]
    [InlineData("namespace Shop;\n", "using System;\n\nnamespace Shop;\n")]
    public async Task CommentsAndUsings_ChangeNoSymbol_AndTheFileIsSaidNotToBeFollowed(string from, string to)
    {
        _repo.Edit("api/Shop/Orders.cs", from, to);
        var impact = await AskAsync();
        Assert.Empty(impact.Symbols);
        Assert.Contains("outside every symbol", Assert.Single(impact.NotFollowed).Reason, StringComparison.Ordinal);
    }

    /// <summary>What is chained to a registration decides who may call the endpoint.</summary>
    [Fact]
    public async Task WhatIsChainedToARegistration_IsOfTheEndpoint()
    {
        _repo.Edit("api/Shop/Endpoints.cs", ".RequireAuthorization(\"orders\")", ".AllowAnonymous()");
        var impact = await AskAsync();
        Assert.Equal(["Endpoint"], impact.Symbols.Select(static s => s.Kind));
        Assert.Equal(["GET /api/orders/{id}"], impact.Endpoints);
    }

    /// <summary>Statements of the frontend need no semicolon, so the line before a component is not taken for a part of it.</summary>
    [Theory]
    [InlineData("new Map()", "new Set()")]
    [InlineData("const cache = new Map()\n", "")]
    [InlineData("return useOrders()", "return useOrders().all", "OrderList")]
    public async Task InTheFrontend_TheStatementBeforeASymbol_IsNotOfIt(string from, string to, params string[] symbols)
    {
        _repo.Edit("web/src/orders/OrderList.tsx", from, to);
        Assert.Equal(symbols, (await AskAsync()).Symbols.Select(static s => s.Name));
    }

    // ---- what they reach -------------------------------------------------------------------------

    [Fact]
    public async Task ACallee_ReachesThroughTheInterface_TheEndpointThePageAndTheTests()
    {
        _repo.Edit("api/Shop/Orders.cs", "=> id;", "=> id + 1;");
        var impact = await AskAsync();

        Assert.Equal(["GET /api/orders/{id}"], impact.Endpoints);
        Assert.Single(impact.FrontendCalls);
        Assert.Equal(["src/app/orders/page.tsx"], impact.Pages);
        Assert.Equal(["OrdersTests.cs"], impact.Tests.Where(static t => t.File.EndsWith(".cs", StringComparison.Ordinal)).Select(static t => Path.GetFileName(t.File)));
        var test = impact.Tests[0];
        Assert.Equal((2, false), (test.Hops, test.Changed));
        Assert.Equal(["OrdersTests.Loads"], test.Tests);
        Assert.True(impact.Complete);
    }

    /// <summary>"new OrderRules()" names the type: what its constructor calls would otherwise be used by nobody.</summary>
    [Theory]
    [InlineData("api/Shop/Rules.cs", "Limits.Check(1);", "Limits.Check(2);")]
    [InlineData("api/Shop/Limits.cs", "Check(int count) { }", "Check(int count) { _ = count; }")]
    public async Task AConstructor_StandsForItsType(string file, string from, string to)
    {
        _repo.Edit(file, from, to);
        Assert.Equal(["RulesTests.cs"], (await AskAsync()).Tests.Select(static t => Path.GetFileName(t.File)));
    }

    [Fact]
    public async Task AChangedTest_IsMarked_AndSoIsWhatHasNoWayToTheCode()
    {
        _repo.Edit("api/Shop.Tests/OrdersTests.cs", "Load(1)", "Load(2)");
        var impact = await AskAsync();
        var test = Assert.Single(impact.Tests);
        Assert.Equal((null, true), (test.Hops, test.Changed));
        Assert.Empty(impact.Endpoints);
        Assert.Contains("OrdersTests.cs (no way from it to the changed code) [changed]", impact.Describe(null), StringComparison.Ordinal);
    }

    /// <summary>What tests share is not run by itself: the tests that use it are.</summary>
    [Theory]
    [InlineData("web/src/orders/__tests__/anOrder.ts", "return 1", "return 2", "OrderList.test.tsx")]
    [InlineData("api/Shop.Tests/Shared.cs", "=> new();", "=> new Orders();", "OrdersTests.cs")]
    public async Task AChangedHelperOfTheTests_GivesTheTestsThatUseIt(string file, string from, string to, string test)
    {
        _repo.Edit(file, from, to);
        var found = Assert.Single((await AskAsync()).Tests);
        Assert.Equal(test, Path.GetFileName(found.File));
        Assert.False(found.Changed);
    }

    /// <summary>The tests of the frontend stand in no function, so there is no symbol to name, but the file is the answer.</summary>
    [Fact]
    public async Task AChangedFrontendTest_IsListedAsATest_NotAsAFileThatWasNotFollowed()
    {
        _repo.Edit("web/src/orders/__tests__/OrderList.test.tsx", "'shows'", "'shows all'");
        var impact = await AskAsync();
        Assert.True(Assert.Single(impact.Tests).Changed);
        Assert.Empty(impact.NotFollowed);
    }

    // ---- files the graph cannot follow -----------------------------------------------------------

    [Fact]
    public async Task ASymbolRemovedAfterTheGraphWasBuilt_IsFollowedFromWhereItWas()
    {
        await using var store = await StoreAsync();
        _repo.Edit("api/Shop/Orders.cs", "    private int Read(int id) => id;\n", string.Empty);
        File.Delete(_repo.At("api/Shop/Limits.cs"));
        var impact = await AskAsync(store);

        Assert.Contains(impact.Symbols, static s => s is { Name: "Orders.Read", Removed: true, Line: null });
        Assert.Contains(impact.Symbols, static s => s is { Name: "Limits.Check", Removed: true });
        Assert.Equal(["GET /api/orders/{id}"], impact.Endpoints);
        Assert.Contains(impact.Tests, static t => t.File.EndsWith("RulesTests.cs", StringComparison.Ordinal));
        Assert.Contains("Limits.Check (removed)", impact.Describe(null), StringComparison.Ordinal);
        Assert.NotNull(impact.Note);
    }

    [Fact]
    public async Task EveryFileThatIsNotFollowed_IsNamedWithTheReason()
    {
        await using var store = await StoreAsync();
        _repo.Write("api/Shop/appsettings.json", "{ \"a\": 1 }\n");
        _repo.Write("api/Shop/New.cs", "namespace Shop;\n");
        var reasons = (await AskAsync(store)).NotFollowed.ToDictionary(static f => Path.GetFileName(f.File), static f => f.Reason);
        Assert.Equal(2, reasons.Count);
        Assert.Equal("not source code", reasons["appsettings.json"]);
        Assert.Contains("not in the graph", reasons["New.cs"], StringComparison.Ordinal);
    }

    // ---- the repositories ------------------------------------------------------------------------

    [Fact]
    public async Task NothingChanged_SaysHowToAskAboutABranch()
    {
        string answer = await TextAsync(null);
        Assert.Contains("0 file(s)", answer, StringComparison.Ordinal);
        Assert.Contains("(base)", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithABase_CommittedAndUncommittedChanges_AreOneAnswer()
    {
        _repo.Git("switch", "--quiet", "--create", "feature");
        _repo.Edit("api/Shop/Limits.cs", "Check(int count) { }", "Check(int count) { _ = count; }");
        _repo.Commit();
        _repo.Edit("web/src/orders/OrderList.tsx", "return useOrders()", "return useOrders().all");

        string answer = await TextAsync("main");
        Assert.Contains("since the branch left 'main'", answer, StringComparison.Ordinal);
        Assert.Contains("2 file(s), 2 symbol(s)", answer, StringComparison.Ordinal);
        Assert.Contains("  api/Shop/Limits.cs:5 Limits.Check\n", answer.ReplaceLineEndings("\n"), StringComparison.Ordinal); // from the root of the repository
        Assert.Contains("1 file(s), 1 symbol(s)", await TextAsync(null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoRepositories_AreComparedApart_AndTheOneWithoutTheBaseIsNamed()
    {
        using var web = new GitSandbox("storefront").Init();
        web.Write("src/orders/OrderList.tsx", List);
        web.Commit();
        web.Git("branch", "base");
        web.Edit("src/orders/OrderList.tsx", "return useOrders()", "return useOrders().all");

        string answer = await TextAsync("base", web);
        Assert.Contains("  src/orders/OrderList.tsx:4 OrderList", answer, StringComparison.Ordinal);
        Assert.Contains("Not compared: there is no commit 'base'", answer, StringComparison.Ordinal);

        _repo.Git("branch", "base");
        answer = await TextAsync("base", web);
        Assert.Contains("  storefront/src/orders/OrderList.tsx:4 OrderList", answer, StringComparison.Ordinal); // two of them: which one
        Assert.DoesNotContain("Not compared", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABaseNobodyHas_IsAProblem_AndAnEmptyGraphToo()
    {
        Assert.StartsWith("Cannot tell what changed: there is no commit 'nope'", await TextAsync("nope"), StringComparison.Ordinal);
        await using var empty = await TestGraph.CreateAsync(new CodeGraph());
        Assert.Null((await empty.Queries.ReadChangeImpactAsync(new GitCommandReader())).Impact);
    }

    /// <summary>The list for a script is whole; the one for a reader is cut, and says so.</summary>
    [Fact]
    public async Task LongLists_AreCutInTheText_AndWholeInTheJson()
    {
        for (int i = 0; i < 35; i++)
        {
            _repo.Write($"notes/{i}.cs", "x\n");
        }

        var impact = await AskAsync() with { Endpoints = [.. Enumerable.Range(0, 35).Select(static i => $"GET /api/{i}")] };
        Assert.Contains("...and 5 more ('slnmap changes --json' has them all)", impact.Describe(null), StringComparison.Ordinal);
        using var json = System.Text.Json.JsonDocument.Parse(impact.ToJson());
        Assert.Equal(35, json.RootElement.GetProperty("endpoints").GetArrayLength());
        Assert.Equal(35, json.RootElement.GetProperty("notFollowed").GetArrayLength());
    }

    // ---- the graph -------------------------------------------------------------------------------

    private async Task<ChangeImpact> AskAsync(string? baseRef = null)
    {
        await using var store = await StoreAsync();
        return await AskAsync(store, baseRef);
    }

    private static async Task<ChangeImpact> AskAsync(LiveGraphStore store, string? baseRef = null)
    {
        await store.RefreshAsync();
        var (impact, problem) = await new SlnmapQueries(store).ReadChangeImpactAsync(new GitCommandReader(), baseRef);
        Assert.Null(problem);
        return impact!;
    }

    private async Task<string> TextAsync(string? baseRef, GitSandbox? web = null)
    {
        await using var store = await StoreAsync(web);
        return await new SlnmapQueries(store).ChangesAsync(new GitCommandReader(), baseRef);
    }

    private async Task<LiveGraphStore> StoreAsync(GitSandbox? web = null)
    {
        var live = new LiveGraphStore(await SaveGraphAsync(_repo, web));
        await live.RefreshAsync();
        return live;
    }

    /// <summary>The graph `analyze`, `analyze-ts` and `link` would make of the files as they are now.</summary>
    internal static async Task<SqliteGraphStore> SaveGraphAsync(GitSandbox repo, GitSandbox? web = null)
    {
        var graph = new CodeGraph();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        string WebAt(string path) => web is null ? repo.At("web/" + path) : web.At(path);
        SymbolNode? Add(NodeKind kind, string fqn, string file, string at, string end)
        {
            files[file] = File.Exists(file) ? File.ReadAllText(file) : string.Empty;
            int start = files[file].IndexOf(at, StringComparison.Ordinal);
            if (start < 0)
            {
                return null;
            }

            var node = SymbolNode.Create(kind, fqn.Split('(')[0].Split('.', '#')[^1], fqn, file, new SourceSpan(start, files[file].IndexOf(end, start, StringComparison.Ordinal) + end.Length), "public");
            graph.AddNode(node);
            return node;
        }

        void Edge(SymbolNode? from, SymbolNode? to, RelationshipKind kind)
        {
            if (from is not null && to is not null)
            {
                graph.AddEdge(new RelationshipEdge(from.Id, to.Id, kind));
            }
        }

        foreach (string project in new[] { "Shop", "Shop.Tests" })
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Project, project, project, repo.At($"api/{project}/{project}.csproj")));
        }

        string orders = repo.At("api/Shop/Orders.cs"), rules = repo.At("api/Shop/Rules.cs"), limits = repo.At("api/Shop/Limits.cs"), endpoints = repo.At("api/Shop/Endpoints.cs");
        var contract = Add(NodeKind.Interface, "Shop.IOrders", orders, "public interface", "\n}");
        var contractLoad = Add(NodeKind.Method, "Shop.IOrders.Load(int)", orders, "int Load(int id);", ";");
        var type = Add(NodeKind.Class, "Shop.Orders", orders, "public class Orders", "\n}");
        var limit = Add(NodeKind.Field, "Shop.Orders._limit", orders, "_limit", ";");
        var load = Add(NodeKind.Method, "Shop.Orders.Load(int)", orders, "public int Load", "\n    }");
        var read = Add(NodeKind.Method, "Shop.Orders.Read(int)", orders, "private int Read", ";");
        var alone = Add(NodeKind.Method, "Shop.Orders.Alone()", orders, "public int Alone", ";");
        var ruleType = Add(NodeKind.Class, "Shop.OrderRules", rules, "public class", "\n}");
        var ruleConstructor = Add(NodeKind.Constructor, "Shop.OrderRules.OrderRules()", rules, "public OrderRules()", "\n    }");
        var limitType = Add(NodeKind.Class, "Shop.Limits", limits, "public static class", "\n}");
        var check = Add(NodeKind.Method, "Shop.Limits.Check(int)", limits, "public static void Check", "}");
        var map = Add(NodeKind.Method, "Shop.Endpoints.Map(App)", endpoints, "public static void Map", "\n    }");
        var endpoint = Add(NodeKind.Endpoint, "GET /api/orders/{id}", endpoints, "app.MapGet(", "Get)");
        var get = Add(NodeKind.Method, "Shop.Endpoints.Get(int, IOrders)", endpoints, "private static int Get", ";");
        var tests = Add(NodeKind.Class, "Shop.Tests.OrdersTests", repo.At("api/Shop.Tests/OrdersTests.cs"), "public class", "\n}");
        var loads = Add(NodeKind.Method, "Shop.Tests.OrdersTests.Loads()", repo.At("api/Shop.Tests/OrdersTests.cs"), "public void Loads", ";");
        var make = Add(NodeKind.Method, "Shop.Tests.Shared.Make()", repo.At("api/Shop.Tests/Shared.cs"), "public static Orders Make", ";");
        var holds = Add(NodeKind.Method, "Shop.Tests.RulesTests.Holds()", repo.At("api/Shop.Tests/RulesTests.cs"), "public void Holds", ";");
        foreach (var (parent, child) in new[]
        {
            (contract, contractLoad), (type, limit), (type, load), (type, read), (type, alone), (ruleType, ruleConstructor), (limitType, check), (tests, loads),
        })
        {
            Edge(parent, child, RelationshipKind.Contains);
        }

        Edge(type, contract, RelationshipKind.Implements);
        Edge(load, contractLoad, RelationshipKind.Implements);
        Edge(load, read, RelationshipKind.Calls);
        Edge(ruleConstructor, check, RelationshipKind.Calls);
        Edge(get, contractLoad, RelationshipKind.Calls);
        Edge(endpoint, get, RelationshipKind.HandledBy);
        Edge(map, get, RelationshipKind.References);
        Edge(loads, load, RelationshipKind.Calls);
        Edge(loads, make, RelationshipKind.Calls);
        Edge(holds, ruleType, RelationshipKind.References);
        foreach (var test in new[] { loads, holds }.OfType<SymbolNode>())
        {
            graph.AddAttributeUsage(new AttributeUsage(test.Id, "Xunit.FactAttribute", test.FilePath!, test.Span!.Value.Start));
        }

        SymbolNode? Module(string path)
        {
            files[WebAt(path)] = File.Exists(WebAt(path)) ? File.ReadAllText(WebAt(path)) : string.Empty;
            var module = SymbolNode.Create(NodeKind.FrontendModule, Path.GetFileName(path), path, WebAt(path));
            graph.AddNode(module);
            return module;
        }

        string[] modules = web is null
            ? ["src/orders/useOrders.ts", "src/orders/OrderList.tsx", "src/app/orders/page.tsx", "src/orders/__tests__/OrderList.test.tsx", "src/orders/__tests__/anOrder.ts"]
            : ["src/orders/OrderList.tsx"];
        var module = modules.ToDictionary(static m => m, Module);
        var list = Add(NodeKind.FrontendComponent, "src/orders/OrderList.tsx#OrderList", WebAt("src/orders/OrderList.tsx"), "OrderList =", "\n}");
        if (web is null)
        {
            var hook = Add(NodeKind.FrontendHook, "src/orders/useOrders.ts#useOrders", WebAt("src/orders/useOrders.ts"), "useOrders =", "\n}");
            var call = Add(NodeKind.FrontendCallSite, "GET src/orders/useOrders.ts:2:10", WebAt("src/orders/useOrders.ts"), "api.get", ")");
            var page = Add(NodeKind.FrontendComponent, "src/app/orders/page.tsx#Page", WebAt("src/app/orders/page.tsx"), "Page()", "\n}");
            var anOrder = Add(NodeKind.FrontendFunction, "src/orders/__tests__/anOrder.ts#anOrder", WebAt("src/orders/__tests__/anOrder.ts"), "anOrder =", "\n}");
            var test = module["src/orders/__tests__/OrderList.test.tsx"];
            Edge(call, endpoint, RelationshipKind.CallsEndpoint);
            Edge(hook, call, RelationshipKind.Uses);
            Edge(list, hook, RelationshipKind.UsesHook);
            Edge(page, list, RelationshipKind.Renders);
            Edge(test, list, RelationshipKind.Renders);
            Edge(test, anOrder, RelationshipKind.Uses);
            Edge(test, module["src/orders/__tests__/anOrder.ts"], RelationshipKind.Imports);
        }

        string now = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O");
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.SolutionPath] = repo.At("api/Shop.sln"),
            [MetaKeys.LastAnalyzed] = now,
            [MetaKeys.SourcesReadAt] = now,
            [MetaKeys.FrontendLastAnalyzed] = now,
            [MetaKeys.FrontendSourcesReadAt] = now,
        };
        var store = new SqliteGraphStore(repo.At("graph.db"));
        var records = files.Keys.Where(File.Exists).Select(static f => SourceFile.Read(f)!).ToLookup(static r => r.Path.EndsWith(".cs", StringComparison.Ordinal));
        await store.SaveAsync(graph, records[true], meta);
        await store.ReplaceFrontendFilesAsync([.. records[false]]);
        return store;
    }
}
