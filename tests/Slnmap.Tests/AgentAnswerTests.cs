using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The answers written for an agent: a row carries the line of code, tests are kept apart, and
/// <c>explain</c> returns the whole chain behind an endpoint in one answer.
/// </summary>
public sealed class AgentAnswerTests : IDisposable
{
    private const string Orders = """
        namespace App;
        [Authorize(Permissions = "orders.write")]
        public record CreateOrder(int Id) : IRequest<int>;
        public class CreateOrderValidator : AbstractValidator<CreateOrder>
        {
            public CreateOrderValidator() => RuleFor(x => x.Id).GreaterThan(0);
        }
        public class CreateOrderHandler : IRequestHandler<CreateOrder, int>
        {
            /// <summary>Not needed to understand the code.</summary>
            public Task<int> Handle(CreateOrder request)
            {
                return _repo.SaveAsync(request.Id, new List<System.String>());
            }
        }
        public interface IRepo
        {
            Task<int> SaveAsync(int id);
        }
        public class Repo : IRepo
        {
            public Task<int> SaveAsync(int id) => Task.FromResult(id);
        }
        public class OrderEndpoints
        {
            public void Map() => app.MapPost("/api/orders", Create);
            public Task<int> Create(ISender sender, CreateOrder command) => sender.Send(command);
        }
        public static class Limits
        {
            public const string Folder =
                "orders";
            private int _count;
        }
        """;

    private const string OrderTests = """
        namespace App.Tests;
        public class RepoTests
        {
            public void Saves() => _repo.SaveAsync(1);
        }
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-agent-answers", Guid.NewGuid().ToString("N"));

    private string AppFile => Path.Combine(_directory, "App", "Orders.cs").Replace('\\', '/');

    private string TestFile => Path.Combine(_directory, "App.Tests", "RepoTests.cs").Replace('\\', '/');

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task FindUsages_WithCode_ShowsTheLineAndKeepsTestsApart()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.IRepo.SaveAsync(int)");

        Assert.Contains($"  {AppFile}:13 CreateOrderHandler.Handle | return _repo.SaveAsync(request.Id, new List<System.String>());", result, StringComparison.Ordinal);
        Assert.Contains("In tests (1): RepoTests.Saves", result, StringComparison.Ordinal);
        Assert.Contains("Complete for the C# code: ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("_repo.SaveAsync(1)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_WithContext_ShowsTheMemberAroundTheUsageAndItsConstants()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.IRepo.SaveAsync(int)", includeImplementations: false, context: 1);

        string expected = string.Join(Environment.NewLine,
            $"  {AppFile}:13 CreateOrderHandler.Handle",
            "  11 | public Task<int> Handle(CreateOrder request)",
            "  12 | {",
            "  13 |     return _repo.SaveAsync(request.Id, new List<System.String>());",
            "  14 | }");
        Assert.Contains(expected, result, StringComparison.Ordinal);
        Assert.DoesNotContain("Limits.Folder", result, StringComparison.Ordinal); // not named in the lines shown
        Assert.Contains("In tests (1): RepoTests.Saves", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImpactOfAComponent_ShowsTheWayFromEachRoutePage()
    {
        var graph = new CodeGraph();
        SymbolNode Component(string fqn)
        {
            var node = SymbolNode.Create(NodeKind.FrontendComponent, fqn[(fqn.LastIndexOf('#') + 1)..], fqn, "C:/web/" + fqn.Split('#')[0], new SourceSpan(0, 1));
            graph.AddNode(node);
            return node;
        }

        var banner = Component("src/ui/Banner.tsx#Banner");
        var table = Component("src/orders/Table.tsx#Table");
        var orders = Component("src/orders/Orders.tsx#Orders");
        var page = Component("src/app/orders/page.tsx#Page");
        Build.Edge(graph, table, banner, RelationshipKind.Renders);
        Build.Edge(graph, orders, table, RelationshipKind.Renders);
        Build.Edge(graph, page, orders, RelationshipKind.Renders);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).ImpactAnalysisAsync(banner.Fqn);

        Assert.Contains("  src/app/orders/page.tsx > Orders > Table" + Environment.NewLine, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_DoesNotClaimToBeComplete_WhenRazorMarkupWasLeftOut()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph(), (MetaKeys.RazorFilesDetected, "3"));

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.IRepo.SaveAsync(int)");

        Assert.DoesNotContain("Complete", result, StringComparison.Ordinal);
        Assert.Contains("Razor markup is not analyzed", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_WithoutCode_KeepsTheRowsScriptsRead()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await test.Queries.FindUsagesAsync("App.IRepo.SaveAsync(int)");

        Assert.Contains($"  [Method] App.CreateOrderHandler.Handle(App.CreateOrder) — {AppFile}:13", result, StringComparison.Ordinal);
        Assert.Contains("[Method] App.Tests.RepoTests.Saves()", result, StringComparison.Ordinal);
        Assert.DoesNotContain(" | ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImpactAnalysis_WithCode_NamesTheEndpointsAndOnlyCountsTests()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).ImpactAnalysisAsync("App.IRepo.SaveAsync(int)");

        Assert.Contains("Endpoints reached (1):", result, StringComparison.Ordinal);
        Assert.Contains($"  POST /api/orders — {AppFile}:26", result, StringComparison.Ordinal);
        Assert.Contains($"  {AppFile}:13 CreateOrderHandler.Handle | return _repo.SaveAsync(", result, StringComparison.Ordinal);
        Assert.Contains("Test code that depends on it: 1 symbol(s)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("RepoTests", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST /api/orders")]
    [InlineData("/api/orders")]
    [InlineData("App.CreateOrder")]
    [InlineData("App.CreateOrderHandler")]
    [InlineData("App.CreateOrderHandler.Handle(App.CreateOrder)")]
    [InlineData("App.CreateOrderValidator")]
    [InlineData("App.OrderEndpoints.Create(App.CreateOrder)")]
    public async Task Explain_AnyNameOfTheChain_ReturnsTheWholeChain(string target)
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await test.Queries.ExplainAsync(target);

        Assert.StartsWith($"POST /api/orders — {AppFile}:26 | public void Map() => app.MapPost(\"/api/orders\", Create);", result, StringComparison.Ordinal);
        Assert.Contains("2 | [Authorize(Permissions = \"orders.write\")]", result, StringComparison.Ordinal);
        Assert.Contains("RuleFor(x => x.Id).GreaterThan(0);", result, StringComparison.Ordinal);
        Assert.Contains("return _repo.SaveAsync(request.Id", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Not needed to understand the code", result, StringComparison.Ordinal);
        Assert.Contains($"Calls Repo.SaveAsync — {AppFile}:22", result, StringComparison.Ordinal);
        Assert.Contains("22 | public Task<int> SaveAsync(int id) => Task.FromResult(id);", result, StringComparison.Ordinal);
        Assert.Contains("Constants it uses (1):", result, StringComparison.Ordinal);
        Assert.Contains($"  Limits.Folder — {AppFile}:31 | public const string Folder = \"orders\";", result, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOutline_LeavesOutTheCode_AndKeepsWhatFindsIt()
    {
        string answer = string.Join('\n',
            "PUT /api/orders/{id} — Orders.cs:9 | group.MapPut(Save, \"{id}\");",
            "Request SaveOrder — SaveOrder.cs:3",
            "3 | [Authorize(\"orders.edit\")]",
            "4 | public record SaveOrder(int Id);",
            "Handler SaveOrderHandler.Handle — SaveOrder.cs:8",
            "8 | public Task Handle(SaveOrder request)",
            "9 | {",
            "10 |     return Store(request);",
            "... goes on to line 90.",
            "Constants it uses (2):",
            "  Keys.cs:",
            "    3 Keys.Required | \"required\"",
            "Tests that use it directly (1): SaveOrderTests.Saves");

        Assert.Equal(
            string.Join(Environment.NewLine,
                "PUT /api/orders/{id} — Orders.cs:9 | group.MapPut(Save, \"{id}\");",
                "Request SaveOrder — SaveOrder.cs:3 (2 lines)",
                "3 | [Authorize(\"orders.edit\")]",
                "Handler SaveOrderHandler.Handle — SaveOrder.cs:8 (3 lines)",
                "... goes on to line 90.",
                "Constants it uses (2):",
                "Tests that use it directly (1): SaveOrderTests.Saves",
                "An outline: 5 lines of code are left out. get_symbol_source shows one of these, explain without \"code\": false all of them."),
            SlnmapQueries.Outline(answer));
    }

    [Fact]
    public void AnOutline_OfAnAnswerWithoutCode_IsThatAnswer() =>
        Assert.Equal("No symbol matches 'X'.", SlnmapQueries.Outline("No symbol matches 'X'."));

    [Fact]
    public async Task NameOfSeveralOverloads_AnswersEachOnItsOwn_ButNotForScripts()
    {
        var graph = OrderGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Method, "SaveAsync", "App.IRepo.SaveAsync(int, bool)", AppFile, new SourceSpan(0, 1)));
        await using var test = await TestGraph.CreateAsync(graph);
        var agent = new SlnmapQueries(test.Store, AnswerStyle.WithCode);

        string usages = await agent.FindUsagesAsync("IRepo.SaveAsync");
        Assert.StartsWith("2 overloads, each on its own:", usages, StringComparison.Ordinal);
        Assert.Contains("2 usage(s) of App.IRepo.SaveAsync(int);", usages, StringComparison.Ordinal);
        Assert.Contains("No usages found for App.IRepo.SaveAsync(int, bool)", usages, StringComparison.Ordinal);
        Assert.StartsWith("2 overloads, each on its own:", await agent.ImpactAnalysisAsync("IRepo.SaveAsync"), StringComparison.Ordinal);
        Assert.StartsWith("2 overloads, each on its own:", await agent.ExplainAsync("IRepo.SaveAsync"), StringComparison.Ordinal);

        // "SaveAsync" alone also fits App.Repo's: different members are still for the caller to choose from.
        Assert.Contains("matches 3 symbols - call again", await agent.FindUsagesAsync("SaveAsync"), StringComparison.Ordinal);
        Assert.Contains("matches 2 symbols - call again", await test.Queries.FindUsagesAsync("IRepo.SaveAsync"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explain_InterfaceMember_ShowsTheCodeThatRuns()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        string result = await test.Queries.ExplainAsync("IRepo.SaveAsync");

        Assert.Contains($"Implementation Repo.SaveAsync — {AppFile}:22", result, StringComparison.Ordinal);
        Assert.Contains("Task.FromResult(id)", result, StringComparison.Ordinal);
        Assert.Contains("Tests that use it directly (1): RepoTests.Saves", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FrontendCall_ComesWithItsCodeAndTheFunctionAroundIt()
    {
        var graph = OrderGraph();
        string file = Path.Combine(_directory, "web", "orderService.ts").Replace('\\', '/');
        const string text = "export async function createOrder(order: Order) {\n  try {\n    return await http.post('/api/orders', order)\n  } catch { return null }\n}\n";
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        int at = text.IndexOf("http.post", StringComparison.Ordinal);
        var call = SymbolNode.Create(NodeKind.FrontendCallSite, "/orders", "POST web/orderService.ts:3:18", file, new SourceSpan(at, at + 9));
        graph.AddNode(call);
        Build.Edge(graph, call, graph.Nodes.Single(static n => n.Fqn == "POST /api/orders"), RelationshipKind.CallsEndpoint);
        await using var test = await TestGraph.CreateAsync(graph);
        const string row = "POST web/orderService.ts:3:18 | return await http.post('/api/orders', order)  (inside: export async function createOrder(order: Order) {)";

        Assert.Contains(row, await test.Queries.ExplainAsync("POST /api/orders"), StringComparison.Ordinal);
        Assert.Contains(row, await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindEndpointAsync("/api/orders", null), StringComparison.Ordinal);
        Assert.Contains("Called from the frontend by: POST web/orderService.ts:3:18", await test.Queries.FindEndpointAsync("/api/orders", null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explain_UnknownRoute_AnswersLikeFindEndpoint()
    {
        await using var test = await TestGraph.CreateAsync(OrderGraph());

        Assert.Equal(await test.Queries.FindEndpointAsync("/api/order", "POST"), await test.Queries.ExplainAsync("POST /api/order"));
        Assert.Equal(await test.Queries.GetSymbolSourceAsync("Nope", 0), await test.Queries.ExplainAsync("Nope"));
    }

    [Fact]
    public async Task Explain_RouteWithSeveralVerbs_AsksWhichOne()
    {
        var graph = OrderGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, "/api/orders", "GET /api/orders", AppFile, new SourceSpan(0, 1)));
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("/api/orders");

        Assert.Contains("2 endpoints match '/api/orders'", result, StringComparison.Ordinal);
        Assert.Contains("  GET /api/orders", result, StringComparison.Ordinal);
        Assert.Contains("  POST /api/orders", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Compactor_LeavesTheCodeOfARowAsWritten()
    {
        string answer = "2 usage(s):\n  C:/r/A.cs:1 A.Run(System.Int32) | Get(System.String)\n  C:/r/B.cs:2 B.Run | x\n";

        string compact = AnswerCompactor.Compact(answer, "find_usages", "C:/r/App.sln");

        Assert.Contains("  A.cs:1 A.Run(Int32) | Get(System.String)", compact, StringComparison.Ordinal);
    }

    private CodeGraph OrderGraph()
    {
        foreach (var (file, text) in new[] { (AppFile, Orders), (TestFile, OrderTests) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        var graph = new CodeGraph();
        foreach (string file in new[] { AppFile, TestFile })
        {
            string project = Path.GetFileName(Path.GetDirectoryName(file)!);
            graph.AddNode(SymbolNode.Create(NodeKind.Project, project, project, Path.Combine(Path.GetDirectoryName(file)!, project + ".csproj").Replace('\\', '/')));
        }

        var request = Add(graph, NodeKind.Record, "App.CreateOrder", "public record CreateOrder(int Id) : IRequest<int>;");
        var validator = Add(graph, NodeKind.Class, "App.CreateOrderValidator", Slice("public class CreateOrderValidator", "\npublic class CreateOrderHandler"));
        var handler = Add(graph, NodeKind.Class, "App.CreateOrderHandler", Slice("public class CreateOrderHandler", "\npublic interface IRepo"));
        var handle = Add(graph, NodeKind.Method, "App.CreateOrderHandler.Handle(App.CreateOrder)", Slice("public Task<int> Handle(", "\n}\npublic interface"));
        var contract = Add(graph, NodeKind.Interface, "App.IRepo", Slice("public interface IRepo", "\npublic class Repo"));
        var save = Add(graph, NodeKind.Method, "App.IRepo.SaveAsync(int)", "Task<int> SaveAsync(int id);");
        var repo = Add(graph, NodeKind.Class, "App.Repo", Slice("public class Repo ", "\npublic class OrderEndpoints"));
        var repoSave = Add(graph, NodeKind.Method, "App.Repo.SaveAsync(int)", "public Task<int> SaveAsync(int id) => Task.FromResult(id);");
        var endpoints = Add(graph, NodeKind.Class, "App.OrderEndpoints", Slice("public class OrderEndpoints", "\npublic static class Limits"));
        var create = Add(graph, NodeKind.Method, "App.OrderEndpoints.Create(App.CreateOrder)", "public Task<int> Create(ISender sender, CreateOrder command) => sender.Send(command);");
        var endpoint = SymbolNode.Create(NodeKind.Endpoint, "/api/orders", "POST /api/orders", AppFile, SpanOf("app.MapPost("));
        graph.AddNode(endpoint);
        var testType = Add(graph, NodeKind.Class, "App.Tests.RepoTests", "public class RepoTests");
        var saves = Add(graph, NodeKind.Method, "App.Tests.RepoTests.Saves()", "public void Saves() => _repo.SaveAsync(1);");

        foreach (var (owner, member) in new[] { (handler, handle), (contract, save), (repo, repoSave), (endpoints, create), (testType, saves) })
        {
            Build.Edge(graph, owner, member, RelationshipKind.Contains);
        }

        var folder = Add(graph, NodeKind.Field, "App.Limits.Folder", AsCheckedOut("Folder =\n        \"orders\""));
        var count = Add(graph, NodeKind.Field, "App.Limits._count", "_count");
        Build.Edge(graph, handle, folder, RelationshipKind.References);
        Build.Edge(graph, handle, count, RelationshipKind.References);
        Build.Edge(graph, repo, contract, RelationshipKind.Implements);
        Build.Edge(graph, validator, request, RelationshipKind.References);
        Build.Edge(graph, handle, request, RelationshipKind.References);
        Build.Edge(graph, create, request, RelationshipKind.References);
        Build.Edge(graph, endpoint, create, RelationshipKind.HandledBy);
        graph.AddEdge(new RelationshipEdge(handle.Id, save.Id, RelationshipKind.Calls) { Location = At("SaveAsync(request.Id") });
        graph.AddEdge(new RelationshipEdge(saves.Id, save.Id, RelationshipKind.Calls) { Location = At("SaveAsync(1)") });
        graph.AddExternalBase(new ExternalBase(handler.Id, "Mediator.IRequestHandler<TRequest, TResponse>", "Mediator", "Mediator", ExternalBaseKinds.Interface, AppFile, 1)
        {
            ConstructedFqn = "Mediator.IRequestHandler<App.CreateOrder, int>",
        });
        graph.AddExternalBase(new ExternalBase(validator.Id, "FluentValidation.AbstractValidator<T>", "FluentValidation", "FluentValidation", ExternalBaseKinds.BaseClass, AppFile, 1)
        {
            ConstructedFqn = "FluentValidation.AbstractValidator<App.CreateOrder>",
        });
        return graph;
    }

    private SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string declaration)
    {
        string beforeParameters = fqn.Split('(')[0];
        var node = SymbolNode.Create(kind, beforeParameters[(beforeParameters.LastIndexOf('.') + 1)..], fqn, FileOf(declaration), SpanOf(declaration));
        graph.AddNode(node);
        return node;
    }

    /// <summary>
    /// The sources above have the line endings this file was checked out with: CRLF on Windows, LF elsewhere.
    /// They are kept, so that both are tested; only what is looked for in them follows.
    /// </summary>
    private static string AsCheckedOut(string code) => code.ReplaceLineEndings(Orders.Contains('\r') ? "\r\n" : "\n");

    private static string Slice(string from, string to)
    {
        string text = Orders;
        int start = text.IndexOf(from, StringComparison.Ordinal);
        return text[start..text.IndexOf(AsCheckedOut(to), start, StringComparison.Ordinal)];
    }

    private string FileOf(string code) => Orders.Contains(code, StringComparison.Ordinal) ? AppFile : TestFile;

    private static SourceSpan SpanOf(string code)
    {
        string text = Orders.Contains(code, StringComparison.Ordinal) ? Orders : OrderTests;
        int start = text.IndexOf(code, StringComparison.Ordinal);
        Assert.True(start >= 0, $"not in the sources: {code}");
        return new SourceSpan(start, start + code.Length);
    }

    private EdgeLocation At(string code) => new(FileOf(code), SpanOf(code).Start);
}
