using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// 0.20.0: answers that were wrong without saying so, or that cost a second call, found by asking
/// every tool about a large private solution and checking the answers against its source.
/// </summary>
public sealed class KnownIssues020Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-020", Guid.NewGuid().ToString("N"));

    public KnownIssues020Tests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    // ---------------------------------------------------------------- names

    [Theory]
    [InlineData("Fixture.Lib.Circle.Area")] // no parameter list
    [InlineData("Circle.Area")] // no namespace either
    [InlineData("Circle.Area()")]
    public async Task ANameThatCanOnlyMeanOneSymbol_IsAccepted(string name)
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        Assert.Contains("Fixture.Lib.Circle.Area()", await graph.Queries.GetDependenciesAsync(name, "incoming", 1), StringComparison.Ordinal);
        Assert.StartsWith("Impact of changing Method Fixture.Lib.Circle.Area()", await graph.Queries.ImpactAnalysisAsync(name), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAmbiguousName_ListsTheCandidates_AndPicksNone()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        string result = await graph.Queries.FindUsagesAsync("Area");

        Assert.StartsWith("'Area' matches 4 symbols - call again with one of these names:", result, StringComparison.Ordinal);
        Assert.Contains("[Method] Fixture.Lib.Square.Area()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("usage(s)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overloads_AreToldApartByShortParameterTypes()
    {
        var graph = new CodeGraph();
        var type = Add(graph, NodeKind.Class, "App.Repo");
        Member(graph, type, NodeKind.Method, "App.Repo.Get(App.Order, System.Threading.CancellationToken)");
        Member(graph, type, NodeKind.Method, "App.Repo.Get(App.Cart, System.Threading.CancellationToken)");
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.StartsWith("'Repo.Get' matches 2 symbols", await db.Queries.FindUsagesAsync("Repo.Get"), StringComparison.Ordinal);
        Assert.StartsWith(
            "No usages found for App.Repo.Get(App.Cart, System.Threading.CancellationToken)",
            await db.Queries.FindUsagesAsync("App.Repo.Get(Cart, CancellationToken)"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATypeWinsOverAMemberOfTheSameName_AndGenericsNeedNoTypeArguments()
    {
        var graph = new CodeGraph();
        var order = Add(graph, NodeKind.Class, "App.Order");
        var cart = Add(graph, NodeKind.Class, "App.Cart");
        Member(graph, cart, NodeKind.Property, "App.Cart.Order");
        Add(graph, NodeKind.Class, "App.Repo<T>", name: "Repo");
        Build.Edge(graph, cart, order, RelationshipKind.References);
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.StartsWith("1 usage(s) of App.Order (", await db.Queries.FindUsagesAsync("Order"), StringComparison.Ordinal);
        Assert.StartsWith("No usages found for App.Repo<T>", await db.Queries.FindUsagesAsync("Repo"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWrongName_IsStillRefused()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        Assert.StartsWith("No symbol with FQN 'Other.Circle.Area()'", await graph.Queries.FindUsagesAsync("Other.Circle.Area()"), StringComparison.Ordinal);
        Assert.StartsWith("No symbol with FQN 'Circle.Area(int)'", await graph.Queries.FindUsagesAsync("Circle.Area(int)"), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- behind an interface or a base

    [Fact]
    public async Task FindUsages_OfAnImplementation_CountsTheCallersThatHoldTheInterface()
    {
        var graph = ServiceBehindAnInterface(out var implementation);
        await using var db = await TestGraph.CreateAsync(graph);

        string result = await db.Queries.FindUsagesAsync(implementation.Fqn);

        Assert.StartsWith("1 usage(s) of App.Mailer.Send(string) (by containing member, up to 50; 1 through App.IMailer.Send(string)):", result, StringComparison.Ordinal);
        Assert.Contains("App.Caller.Run() — C:/repo/App/App.cs:? [via interface]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_OfAnOverride_CountsTheCallersThatHoldTheBase_ButNotOfAHiddenMember()
    {
        var graph = new CodeGraph();
        var baseType = Add(graph, NodeKind.Class, "App.Job");
        var baseRun = Member(graph, baseType, NodeKind.Method, "App.Job.Run()");
        var baseName = Member(graph, baseType, NodeKind.Method, "App.Job.Name()");
        var type = Add(graph, NodeKind.Class, "App.MailJob");
        Member(graph, type, NodeKind.Method, "App.MailJob.Run()", flags: "override");
        Member(graph, type, NodeKind.Method, "App.MailJob.Name()"); // `new`, not an override
        Build.Edge(graph, type, baseType, RelationshipKind.Inherits);
        var caller = Member(graph, Add(graph, NodeKind.Class, "App.Scheduler"), NodeKind.Method, "App.Scheduler.Tick()");
        Build.Edge(graph, caller, baseRun, RelationshipKind.Calls);
        Build.Edge(graph, caller, baseName, RelationshipKind.Calls);
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.Contains("[via base]", await db.Queries.FindUsagesAsync("App.MailJob.Run()"), StringComparison.Ordinal);
        Assert.StartsWith("No usages found for App.MailJob.Name().", await db.Queries.FindUsagesAsync("App.MailJob.Name()"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_ThroughAGenericInterface_MatchesByNameAndParameterCount()
    {
        var graph = new CodeGraph();
        var contract = Add(graph, NodeKind.Interface, "App.IRepo<T>", name: "IRepo");
        var get = Member(graph, contract, NodeKind.Method, "App.IRepo<T>.Save(T, int)");
        Member(graph, contract, NodeKind.Method, "App.IRepo<T>.Save(T)");
        var type = Add(graph, NodeKind.Class, "App.OrderRepo");
        Member(graph, type, NodeKind.Method, "App.OrderRepo.Save(App.Order, int)", flags: "interface-impl");
        Build.Edge(graph, type, contract, RelationshipKind.Implements);
        var caller = Member(graph, Add(graph, NodeKind.Class, "App.Caller"), NodeKind.Method, "App.Caller.Run()");
        Build.Edge(graph, caller, get, RelationshipKind.Calls);
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.Contains("App.Caller.Run()", await db.Queries.FindUsagesAsync("OrderRepo.Save"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_OfAMediatorHandler_SaysWhereToLook()
    {
        var graph = new CodeGraph();
        var handler = Add(graph, NodeKind.Class, "App.CreateOrderHandler", flags: "external-base");
        Member(graph, handler, NodeKind.Method, "App.CreateOrderHandler.Handle(App.CreateOrder)", flags: "interface-impl");
        graph.AddExternalBase(new ExternalBase(
            handler.Id, "MediatR.IRequestHandler<TRequest>", "MediatR", "MediatR", ExternalBaseKinds.Interface, App, 0)
        {
            ConstructedFqn = "MediatR.IRequestHandler<App.CreateOrder>",
        });
        await using var db = await TestGraph.CreateAsync(graph);

        string result = await db.Queries.FindUsagesAsync("CreateOrderHandler.Handle");

        Assert.Contains("A mediator calls it: for who sends the request, use find_usages on App.CreateOrder.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImpactOfAClass_IncludesTheCallersOfItsMembers_DirectAndThroughTheInterface()
    {
        var graph = ServiceBehindAnInterface(out _);
        var extensions = Add(graph, NodeKind.Class, "App.MailExtensions");
        var extension = Member(graph, extensions, NodeKind.Method, "App.MailExtensions.Clean(string)");
        Build.Edge(graph, Find(graph, "App.Caller.Run()"), extension, RelationshipKind.Calls); // never names the static class
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.Contains("App.Caller.Run() @depth 1", await db.Queries.ImpactAnalysisAsync("App.Mailer"), StringComparison.Ordinal);
        Assert.Contains("App.Caller.Run() @depth 1", await db.Queries.ImpactAnalysisAsync("App.MailExtensions"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DependenciesOfAType_AreThoseOfItsMembers_WithoutItself()
    {
        var graph = ServiceBehindAnInterface(out _);
        var caller = Find(graph, "App.Caller");
        var helper = Member(graph, caller, NodeKind.Method, "App.Caller.Helper()");
        Build.Edge(graph, Find(graph, "App.Caller.Run()"), helper, RelationshipKind.Calls);
        await using var db = await TestGraph.CreateAsync(graph);

        string result = await db.Queries.GetDependenciesAsync("App.Caller", "outgoing", 1);

        Assert.StartsWith("Dependencies of Class App.Caller — outgoing (depends on), depth 1, including its 2 member(s):", result, StringComparison.Ordinal);
        Assert.Contains("Calls (1):", result, StringComparison.Ordinal);
        Assert.Contains("App.IMailer.Send(string)", result, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- external code

    [Fact]
    public async Task CallersOfExternal_AcceptsATypeAndAMember()
    {
        var graph = new CodeGraph();
        var caller = Member(graph, Add(graph, NodeKind.Class, "App.Files"), NodeKind.Method, "App.Files.Clean()");
        graph.AddExternalCall(new ExternalCall(caller.Id, "System.IO.File.Delete(string)", "System.IO", "System.Runtime", App, 0, 2));
        graph.AddExternalCall(new ExternalCall(caller.Id, "System.IO.FileInfo.Delete()", "System.IO", "System.Runtime", App, 5, 1));
        graph.AddExternalCall(new ExternalCall(caller.Id, "System.Collections.Generic.List<T>.List()", "System.Collections.Generic", "System.Runtime", App, 9, 1));
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.StartsWith("2 call site(s) into 'System.IO.File.Delete'", await db.Queries.FindCallersOfExternalAsync("System.IO.File.Delete", null), StringComparison.Ordinal);
        Assert.StartsWith("2 call site(s) into 'System.IO.File'", await db.Queries.FindCallersOfExternalAsync("System.IO.File", null), StringComparison.Ordinal);
        Assert.StartsWith("1 call site(s) into 'System.Collections.Generic.List'", await db.Queries.FindCallersOfExternalAsync("System.Collections.Generic.List", null), StringComparison.Ordinal);
        Assert.StartsWith("3 call site(s) into 'System.IO'", await db.Queries.FindCallersOfExternalAsync("System.IO", null), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- paging

    [Fact]
    public async Task ImpactAnalysis_PagesThroughEveryDependent_Once()
    {
        var graph = new CodeGraph();
        var target = Member(graph, Add(graph, NodeKind.Class, "App.Hub"), NodeKind.Method, "App.Hub.Go()");
        var callers = Add(graph, NodeKind.Class, "App.Callers");
        for (int i = 0; i < 230; i++)
        {
            Build.Edge(graph, Member(graph, callers, NodeKind.Method, $"App.Callers.M{i:000}()"), target, RelationshipKind.Calls);
        }

        await using var db = await TestGraph.CreateAsync(graph);

        var seen = new List<string>();
        foreach (int offset in new[] { 0, 100, 200 })
        {
            string page = await db.Queries.ImpactAnalysisAsync("App.Hub.Go()", offset);
            Assert.Contains($"(showing {offset + 1}-{Math.Min(offset + 100, 230)} of 230)", page, StringComparison.Ordinal);
            seen.AddRange(page.Split('\n').Where(static l => l.StartsWith("  [Method]", StringComparison.Ordinal)));
        }

        Assert.Equal(230, seen.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(230, seen.Count);
        Assert.Contains("past the end", await db.Queries.ImpactAnalysisAsync("App.Hub.Go()", 500), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeHierarchy_PagesThroughEveryType_AndNamesTheBranchAPageStartsIn()
    {
        var graph = new CodeGraph();
        var root = Add(graph, NodeKind.Interface, "App.IRoot");
        var branch = Add(graph, NodeKind.Class, "App.Branch");
        Build.Edge(graph, branch, root, RelationshipKind.Implements);
        for (int i = 0; i < 250; i++)
        {
            Build.Edge(graph, Add(graph, NodeKind.Class, $"App.Leaf{i:000}"), branch, RelationshipKind.Inherits);
        }

        await using var db = await TestGraph.CreateAsync(graph);

        string first = await db.Queries.GetTypeHierarchyAsync("App.IRoot", "down", 5, 0);
        string second = await db.Queries.GetTypeHierarchyAsync("App.IRoot", "down", 5, 200);

        Assert.Contains("(showing 1-200 of 251)", first, StringComparison.Ordinal);
        Assert.Contains("...51 more; pass offset=200 for the next page.", first, StringComparison.Ordinal);
        Assert.Contains("Branch — C:/repo/App/App.cs (listed on an earlier page)", second, StringComparison.Ordinal);
        string both = first + second;
        for (int i = 0; i < 250; i++)
        {
            Assert.Contains($"Leaf{i:000}", both, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- project-level answers

    [Fact]
    public async Task ASymbolTwoProjectsDeclare_MakesNoProjectDependency()
    {
        // App references Lib. A generator wrote the same type into both, and Lib uses its own copy.
        WriteProject("Lib", "namespace Lib { public class Service { private readonly Gen.Options _o = new(); } }", reference: null);
        string app = WriteProject("App", "namespace App { public class Program1 { public Lib.Service S = new(); } }", reference: "Lib");

        var snapshot = await new RoslynSolutionAnalyzer(_ => { }).AnalyzeAsync(app);
        await using var db = await TestGraph.CreateAsync(snapshot.Graph);

        var options = GraphAssert.Node(snapshot.Graph, NodeKind.Class, "Gen.Options");
        Assert.EndsWith(Path.Combine("App", "Options.cs"), options.FilePath, StringComparison.Ordinal); // the first by path, every run
        Assert.Contains(snapshot.Graph.Disclosures, d => d.Kind == DisclosureKinds.DeclaredInSeveralProjects && d.Detail == options.Id);
        Assert.StartsWith("0 project-level dependency cycle(s) found", await db.Queries.FindCircularDependenciesAsync("project"), StringComparison.Ordinal);
        Assert.Empty(SlnmapQueries.FindCycles(snapshot.Graph, "project"));
        string dependencies = await db.Queries.GetProjectDependenciesAsync("all");
        Assert.Contains("App -> Lib (", dependencies, StringComparison.Ordinal);
        Assert.DoesNotContain("Lib -> App", dependencies, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CountingInSql_MatchesCountingOverTheLoadedGraph()
    {
        await using var db = await TestGraph.CreateAsync(Build.ProductWithTests());
        static string? ProjectOf(SymbolNode node) => node.FilePath?.Split('/')[2];

        var inSql = await db.Store.CountEdgesBetweenAsync(ProjectOf);
        var loaded = await db.Store.LoadGraphAsync();
        int expected = loaded.Edges.Count(e => e.Kind != RelationshipKind.Contains
            && loaded.TryGetNode(e.SourceId, out var from) && loaded.TryGetNode(e.TargetId, out var to)
            && ProjectOf(from) != ProjectOf(to));

        Assert.Equal(expected, inSql.Values.Sum());
        Assert.Equal(1, inSql[("FooTests", "Foo")]);
    }

    // ---------------------------------------------------------------- frontend links

    [Fact]
    public async Task ACallThatFitsSeveralEndpoints_IsNotListedAsACertainCaller()
    {
        var graph = new CodeGraph();
        SymbolNode Site(string fqn, string template) => SymbolNode.Create(NodeKind.FrontendCallSite, template, fqn, "a.ts", new SourceSpan(0, 1));
        foreach (var node in new[]
        {
            SymbolNode.Create(NodeKind.Endpoint, "/api/orders/export/preview", "POST /api/orders/export/preview", "Orders.cs", new SourceSpan(0, 1)),
            SymbolNode.Create(NodeKind.Endpoint, "/api/orders/export/size", "POST /api/orders/export/size", "Orders.cs", new SourceSpan(2, 3)),
            Site("POST src/a.ts:1:1", "/orders/export/{*}"),
            Site("POST src/b.ts:1:1", "/orders/export/size"),
        })
        {
            graph.AddNode(node);
        }

        foreach (var edge in CrossStackLinker.ToEdges(CrossStackLinker.Link(graph)))
        {
            graph.AddEdge(edge);
        }

        await using var db = await TestGraph.CreateAsync(graph);

        string endpoint = await db.Queries.FindEndpointAsync("/api/orders/export/size", "POST");
        string impact = await db.Queries.ImpactAnalysisAsync("POST /api/orders/export/size");

        Assert.Contains("Called from the frontend by: POST src/a.ts:1:1 (its path fits 2 endpoints), POST src/b.ts:1:1", endpoint, StringComparison.Ordinal);
        Assert.Contains("POST src/a.ts:1:1 @depth 1 (its path fits 2 endpoints)", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("b.ts:1:1 (its path", endpoint, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- source

    [Fact]
    public async Task SymbolSource_PrintsTheWholeMethod_AndOutlinesALongType()
    {
        string body = string.Concat(Enumerable.Range(1, 130).Select(i => $"        // {i}\n"));
        WriteProject("Lib", $"namespace Lib\n{{\n    public class Big\n    {{\n        public int Sum(int a)\n        {{\n            int b = a + 1;\n            return b;\n        }}\n{body}        public int Last => 1;\n    }}\n}}\n", reference: null);
        var snapshot = await new RoslynSolutionAnalyzer(_ => { }).AnalyzeAsync(Path.Combine(_directory, "Lib", "Lib.csproj"));
        await using var db = await TestGraph.CreateAsync(snapshot.Graph);

        string method = await db.Queries.GetSymbolSourceAsync("Big.Sum", 0);
        string type = await db.Queries.GetSymbolSourceAsync("Lib.Big", 0);

        Assert.Contains("return b;", method, StringComparison.Ordinal);
        Assert.DoesNotContain("// 1", method, StringComparison.Ordinal);
        Assert.Contains("too long to print whole", type, StringComparison.Ordinal);
        Assert.Contains("| public int Sum(int a)", type, StringComparison.Ordinal);
        Assert.Contains("| public int Last => 1;", type, StringComparison.Ordinal);
        Assert.DoesNotContain("// 1", type, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- shorter answers

    [Fact]
    public void Compactor_ShortensPathsAndParameterTypes_AndSaysWhatPathsAreRelativeTo()
    {
        const string answer = "2 usage(s) of App.Repo.Get(App.Order):\n"
            + "  [Method] App.A.Run(App.Order, System.Collections.Generic.List<App.Line>) — C:\\repo\\src\\A.cs:12\n"
            + "  [Method] App.B.Run() — C:\\repo\\src\\B b.cs:3\n"
            + "  [Method] App.C.Run() — D:\\other\\C.cs:3";

        string text = AnswerCompactor.Compact(answer, "find_usages", "C:\\repo\\App.sln").Replace("\r", string.Empty, StringComparison.Ordinal);

        Assert.Equal(
            "2 usage(s) of App.Repo.Get(App.Order):\n"
            + "  [Method] App.A.Run(Order, List<Line>) — src/A.cs:12\n"
            + "  [Method] App.B.Run() — src/B b.cs:3\n"
            + "  [Method] App.C.Run() — D:\\other\\C.cs:3\n"
            + "(paths are relative to C:\\repo)",
            text);
    }

    [Fact]
    public void Compactor_ShortensUnixPaths_ButNotAPathThatOnlyContainsTheRoot()
    {
        const string answer = "3 usage(s) of App.X:\n"
            + "  [Method] App.A.Run() — /work/repo/src/A.cs:12\n"
            + "  [Method] App.B.Run() — /work/repo/src/B.cs:3\n"
            + "  [Method] App.C.Run() — /home/me/work/repo/C.cs:3\n"
            + "  [Method] App.D.Run() — /Work/Repo/D.cs:3";

        string text = AnswerCompactor.Compact(answer, "find_usages", "/work/repo/App.sln").Replace("\r", string.Empty, StringComparison.Ordinal);

        Assert.Equal(
            "3 usage(s) of App.X:\n"
            + "  [Method] App.A.Run() — src/A.cs:12\n"
            + "  [Method] App.B.Run() — src/B.cs:3\n"
            + "  [Method] App.C.Run() — /home/me/work/repo/C.cs:3\n"
            + "  [Method] App.D.Run() — /Work/Repo/D.cs:3\n"
            + "(paths are relative to /work/repo)",
            text);
    }

    [Fact]
    public void Compactor_KeepsRoutes_WhenTheSolutionFolderIsNamedLikeTheirFirstSegment()
    {
        const string answer = "2 endpoint(s):\n  GET /api/orders — /api/Orders.cs:3\n  GET /api/users — /api/Users.cs:9";

        Assert.Equal(answer, AnswerCompactor.Compact(answer, "list_endpoints", "/api/App.sln"));
    }

    [Fact]
    public void Compactor_ShortensFrontendPaths_AndDoesNotRepeatTheFileThatNamesASymbol()
    {
        const string answer = "3 usage(s) of src/ui/Box.tsx#Box:\n"
            + "  [FrontendComponent] src/app/[id]/(main)/page.tsx#Page — C:\\web\\src\\app\\[id]\\(main)\\page.tsx:7 [renders]\n"
            + "  [FrontendModule] src/ui/index.ts — C:\\web\\src\\ui\\index.ts\n"
            + "  [FrontendHook] src/ui/useBox.ts#useBox — C:\\web\\src\\ui\\Box.tsx:3";

        string text = AnswerCompactor.Compact(answer, "find_usages", "C:\\repo\\App.sln", "C:\\web").Replace("\r", string.Empty, StringComparison.Ordinal);

        Assert.Equal(
            "3 usage(s) of src/ui/Box.tsx#Box:\n"
            + "  [FrontendComponent] src/app/[id]/(main)/page.tsx#Page — line 7 [renders]\n"
            + "  [FrontendModule] src/ui/index.ts\n"
            + "  [FrontendHook] src/ui/useBox.ts#useBox — src/ui/Box.tsx:3\n"
            + "(paths are relative to C:\\web)",
            text);
    }

    [Theory]
    [InlineData("C:\\work\\web", "web/", "src/Home.tsx:4", "C:\\work\\api, frontend ones to C:\\work\\web")] // side by side
    [InlineData("C:\\work", "web/", "web/src/Home.tsx:4", "C:\\work\\api, frontend ones to C:\\work")] // one repository around both
    public void Compactor_NamesBothRoots_WhenAnAnswerHasFilesUnderEach(string frontendRoot, string folder, string expected, string roots)
    {
        string answer = "GET /api/users → App.Users.Get() — C:\\work\\api\\src\\Users.cs:9\n"
            + $"  Called from the frontend by: C:\\work\\{folder.Replace('/', '\\')}src\\Home.tsx:4";

        string text = AnswerCompactor.Compact(answer, "find_endpoint", "C:\\work\\api\\App.sln", frontendRoot).Replace("\r", string.Empty, StringComparison.Ordinal);

        Assert.Equal(
            $"GET /api/users → App.Users.Get() — src/Users.cs:9\n  Called from the frontend by: {expected}\n(paths are relative to {roots})",
            text);
    }

    [Fact]
    public void Compactor_LeavesSourceCodeAlone()
    {
        const string answer = "App.A.Run()\nC:\\repo\\A.cs:1 (Method, +/-0 context lines)\n1 | Go(System.Math.Max(1, 2), App.X.Y);";

        Assert.Equal(answer, AnswerCompactor.Compact(answer, "get_symbol_source", "C:\\repo\\App.sln"));
    }

    // ---------------------------------------------------------------- builders

    private const string App = "C:/repo/App/App.cs";

    /// <summary>App.Mailer implements App.IMailer; App.Caller.Run() calls the interface member only.</summary>
    private static CodeGraph ServiceBehindAnInterface(out SymbolNode implementation)
    {
        var graph = new CodeGraph();
        graph.AddNode(Build.Node(NodeKind.Project, "App", "C:/repo/App/App.csproj"));
        var contract = Add(graph, NodeKind.Interface, "App.IMailer");
        var send = Member(graph, contract, NodeKind.Method, "App.IMailer.Send(string)");
        var type = Add(graph, NodeKind.Class, "App.Mailer");
        implementation = Member(graph, type, NodeKind.Method, "App.Mailer.Send(string)", flags: "interface-impl");
        Build.Edge(graph, type, contract, RelationshipKind.Implements);
        var caller = Member(graph, Add(graph, NodeKind.Class, "App.Caller"), NodeKind.Method, "App.Caller.Run()");
        Build.Edge(graph, caller, send, RelationshipKind.Calls);
        return graph;
    }

    private static SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string? name = null, string? flags = null)
    {
        var node = Build.Node(kind, fqn, App, memberFlags: flags);
        node = name is null ? node : node with { Name = name };
        graph.AddNode(node);
        return node;
    }

    private static SymbolNode Member(CodeGraph graph, SymbolNode type, NodeKind kind, string fqn, string? flags = null)
    {
        string head = fqn.Split('(')[0];
        var member = Add(graph, kind, fqn, head[(head.LastIndexOf('.') + 1)..], flags);
        Build.Edge(graph, type, member, RelationshipKind.Contains);
        return member;
    }

    private static SymbolNode Find(CodeGraph graph, string fqn) => graph.Nodes.Single(n => n.Fqn == fqn);

    private string WriteProject(string name, string code, string? reference)
    {
        string directory = Path.Combine(_directory, name);
        Directory.CreateDirectory(directory);
        string item = reference is null ? string.Empty : $"<ItemGroup><ProjectReference Include=\"../{reference}/{reference}.csproj\" /></ItemGroup>";
        string csproj = Path.Combine(directory, name + ".csproj");
        File.WriteAllText(csproj, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>{item}</Project>");
        File.WriteAllText(Path.Combine(directory, "Code.cs"), code);
        File.WriteAllText(Path.Combine(directory, "Options.cs"), "namespace Gen { internal class Options { } }");
        return csproj;
    }
}
