using Slnmap.Analysis;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Endpoints registered through a helper: a method of any name that hands its route and handler to a <c>Map*</c>
/// call. Its call sites are the registrations. The group can come from the object the helper is called on, and from
/// a private method that is called once per group: one call then registers one route per group. Before, only
/// extensions named <c>Map*</c> were followed, so a whole feature could be missing from the graph (60 routes of one
/// file in a large private solution). What cannot be followed is counted with its reason, and the endpoint tools
/// say which registrations they do not list.
/// </summary>
public sealed class HelperEndpointTests(HelperEndpointTests.Shop shop) : IClassFixture<HelperEndpointTests.Shop>
{
    private CodeGraph Graph => shop.Snapshot.Graph;

    private const string WebProject = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="../Shared/Shared.csproj" />
          </ItemGroup>
        </Project>
        """;

    private const string SharedProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <FrameworkReference Include="Microsoft.AspNetCore.App" />
          </ItemGroup>
        </Project>
        """;

    private const string Shared = """
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Routing;

        namespace Shop.Shared;

        public static class SharedRoutes
        {
            public static void Publish(this IEndpointRouteBuilder builder, string pattern, Delegate handler) => builder.MapGet(pattern, handler);

            public static void Retry(string name, Action action) => action();
        }
        """;

    private const string Infrastructure = """
        namespace Shop;

        public abstract class EndpointGroupBase
        {
            public abstract void Map(WebApplication app);
        }

        public static class RouteExtensions
        {
            public static RouteGroupBuilder MapGroup(this WebApplication app, EndpointGroupBase group) => app.MapGroup($"/api/{group.GetType().Name}");

            public static RouteHandlerBuilder MapGet(this IEndpointRouteBuilder builder, Delegate handler, string pattern = "") => builder.MapGet(pattern, handler);

            public static RouteHandlerBuilder MapPost(this IEndpointRouteBuilder builder, Delegate handler, string pattern = "") => builder.MapPost(pattern, handler);

            public static RouteHandlerBuilder Read(this IEndpointRouteBuilder builder, string pattern, Delegate handler) => builder.MapGet(pattern, handler).WithName(pattern);
        }

        /// <summary>A helper in a file of its own, holding its group in a field.</summary>
        public sealed class RouteTable
        {
            private readonly RouteGroupBuilder _group;

            public RouteTable(RouteGroupBuilder group) => _group = group ?? throw new ArgumentNullException(nameof(group));

            public RouteHandlerBuilder MapPut(string pattern, Delegate handler) => _group.MapPut(pattern, handler);

            public RouteHandlerBuilder Remove(string pattern, Delegate handler) => _group.MapDelete(pattern, handler);

            public void Both(string pattern, Delegate handler)
            {
                _group.MapGet(pattern, handler);
                _group.MapPost(pattern, handler);
            }
        }
        """;

    // The reported shape: one private method maps the routes of two groups through a nested helper class.
    private const string Products = """
        namespace Shop;

        public sealed class Products : EndpointGroupBase
        {
            public override void Map(WebApplication app)
            {
                var group = app.MapGroup(this).WithTags("products");
                MapRoutes(new Routes(group, legacy: false));

                var legacy = app.MapGroup($"/api/{nameof(RouteTable)}/products").WithTags("legacy");
                MapRoutes(new Routes(legacy, legacy: true));
            }

            private void MapRoutes(Routes r)
            {
                r.Get(List);
                r.Get(Find, "{id:int}");
                r.Post(Import, "import/file").WithTags("import");
            }

            private sealed class Routes(RouteGroupBuilder group, bool legacy)
            {
                public RouteHandlerBuilder Get(Delegate handler, string pattern = "") => Named(group.MapGet(handler, pattern), handler);

                public RouteHandlerBuilder Post(Delegate handler, string pattern) => Named(group.MapPost(handler, pattern), handler);

                private RouteHandlerBuilder Named(RouteHandlerBuilder builder, Delegate handler)
                    => legacy ? builder.WithName(handler.Method.Name) : builder;
            }

            public IResult List() => Results.Ok();

            public IResult Find(int id) => Results.Ok();

            public IResult Import() => Results.Ok();
        }
        """;

    private const string Orders = """
        namespace Shop;

        public static class Orders
        {
            public static void Map(WebApplication app)
            {
                // A helper object in a local; its method is named like the framework's.
                var table = new RouteTable(app.MapGroup("/api/orders"));
                table.MapPut("{id:int}", Update);
                table.Remove("{id:int}", Update);

                // An extension with a name of its own, and a plain static helper.
                app.MapGroup("/api/invoices").Read("latest", Latest);
                Register(app.MapGroup("/api/invoices"), "all", Latest);

                // One private method per version, without a helper class.
                MapReports(app.MapGroup("/v1"));
                MapReports(app.MapGroup("/v2"));

                // A local function that closes over the group.
                var stock = app.MapGroup("/api/stock");
                void Add(string pattern, Delegate handler) => stock.MapPost(pattern, handler);
                Add("items", Update);
            }

            private static void MapReports(IEndpointRouteBuilder routes)
            {
                var reports = routes.MapGroup("reports");
                reports.MapGet("monthly", Latest);
            }

            public static void Register(IEndpointRouteBuilder builder, string pattern, Delegate handler) => builder.MapGet(pattern, handler);

            public static IResult Update(int id) => Results.Ok();

            public static IResult Latest() => Results.Ok();
        }
        """;

    // Each of these has to be counted with its reason, and must not become a node.
    private const string Refused = """
        using Shop.Shared;

        namespace Shop;

        public sealed class Refused(RouteGroupBuilder own)
        {
            public static void Map(WebApplication app, Func<RouteTable> create)
            {
                create().Remove("refused-factory", Handle);

                new RouteTable(app.MapGroup("/x")).Both("refused-both", Handle);

                app.Publish("refused-other-project", Handle);

                foreach (var version in new[] { "/v1", "/v2" })
                {
                    Read(app.MapGroup(version), "refused-dynamic-group", Handle);
                }

                new List<RouteGroupBuilder>().ForEach(MapPassedOn);
                MapPassedOn(app.MapGroup("/known"));

                // Takes a text and a delegate, and has nothing to do with routes.
                SharedRoutes.Retry("not-a-route", () => { });
                Log("not-a-route", () => { });
            }

            public void MapOwn() => Get("refused-own-group", Handle);

            private void Get(string pattern, Delegate handler) => own.MapGet(pattern, handler);

            private static void Read(IEndpointRouteBuilder builder, string pattern, Delegate handler) => builder.MapGet(pattern, handler);

            private static void MapPassedOn(RouteGroupBuilder group) => group.MapGet("refused-passed-on", Handle);

            private static void Log(string text, Action action) => action();

            public static IResult Handle() => Results.Ok();
        }
        """;

    [Theory]
    [InlineData("GET /api/Products", "List()")] // the helper's own default for the route
    [InlineData("GET /api/Products/{id:int}", "Find(int)")]
    [InlineData("POST /api/Products/import/file", "Import()")]
    [InlineData("GET /api/RouteTable/products", "List()")]
    [InlineData("GET /api/RouteTable/products/{id:int}", "Find(int)")]
    [InlineData("POST /api/RouteTable/products/import/file", "Import()")]
    public void AHelperClass_OneMethodForTwoGroups_RegistersEachRouteInBoth(string endpoint, string handler)
    {
        var node = GraphAssert.Node(Graph, NodeKind.Endpoint, endpoint);
        GraphAssert.Edge(Graph, node, GraphAssert.Node(Graph, NodeKind.Method, $"Shop.Products.{handler}"), RelationshipKind.HandledBy);
        GraphAssert.Edge(Graph, GraphAssert.Node(Graph, NodeKind.Class, "Shop.Products"), node, RelationshipKind.Contains);

        // The place is the line that names the route, not the body of the helper.
        string text = Products.ReplaceLineEndings("\n");
        string file = File.ReadAllText(node.FilePath!).ReplaceLineEndings("\n");
        Assert.Equal(text, file);
        Assert.StartsWith("r.", File.ReadAllText(node.FilePath!)[node.Span!.Value.Start..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PUT /api/orders/{id:int}")] // named MapPut, so it was followed before, and lost its group
    [InlineData("DELETE /api/orders/{id:int}")]
    [InlineData("GET /api/invoices/latest")]
    [InlineData("GET /api/invoices/all")]
    [InlineData("GET /v1/reports/monthly")]
    [InlineData("GET /v2/reports/monthly")]
    [InlineData("POST /api/stock/items")]
    public void OtherHelpers_ResolveToTheirGroup(string endpoint) => GraphAssert.Node(Graph, NodeKind.Endpoint, endpoint);

    [Fact]
    public void NothingElseBecomesAnEndpoint()
    {
        Assert.Equal(13, Graph.Nodes.Count(static n => n.Kind == NodeKind.Endpoint));
        Assert.DoesNotContain(Graph.Nodes, static n => n.Kind == NodeKind.Endpoint && n.Fqn.Contains("refused", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("create().Remove(", "cannot be traced to the place that creates it")]
    [InlineData("_group.MapGet(pattern, handler);", "parameter of the enclosing method 'Both'")]
    [InlineData("_group.MapPost(pattern, handler);", "parameter of the enclosing method 'Both'")]
    [InlineData("app.Publish(", "declared in another project")]
    [InlineData("Read(app.MapGroup(version)", "group prefix does not resolve to a compile-time string")]
    [InlineData("group.MapGet(\"refused-passed-on\"", "'MapPassedOn' is also handed on as a delegate")]
    [InlineData("Get(\"refused-own-group\"", "route group whose MapGroup origin cannot be traced")]
    public void WhatCannotBeFollowed_IsCountedWithItsReason(string code, string reason)
    {
        var refusal = Unresolved().Single(d => File.ReadAllText(d.FilePath)[d.SpanStart..].StartsWith(code, StringComparison.Ordinal));
        Assert.Contains(reason, refusal.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingElseIsCounted() => Assert.Equal(7, Unresolved().Count);

    [Fact]
    public async Task EditingTheHelper_GivesTheSameGraphAsANewAnalysis()
    {
        var edited = new Shop();
        await edited.InitializeAsync();
        try
        {
            edited.Write("Shop/Infrastructure.cs", Infrastructure.Replace("_group.MapDelete(", "_group.MapPatch(", StringComparison.Ordinal));
            await AssertIncrementalIsCold(edited);
        }
        finally
        {
            await edited.DisposeAsync();
        }
    }

    private static async Task AssertIncrementalIsCold(Shop edited)
    {
        var incremental = await new RoslynSolutionAnalyzer().AnalyzeAsync(edited.ProjectPath, edited.Snapshot);
        var cold = await new RoslynSolutionAnalyzer().AnalyzeAsync(edited.ProjectPath);

        GraphAssert.Node(incremental.Graph, NodeKind.Endpoint, "PATCH /api/orders/{id:int}");
        Assert.DoesNotContain(incremental.Graph.Nodes, static n => n.Fqn == "DELETE /api/orders/{id:int}");
        Assert.Equal(Rows(cold.Graph), Rows(incremental.Graph));
    }

    [Fact]
    public async Task AnAnswerThatMissesARoute_NamesTheRegistrationsThatWereNotRead()
    {
        await using var store = new SqliteGraphStore(Path.Combine(shop.Directory, "graph.db"));
        await store.SaveAsync(Graph, shop.Snapshot.Files, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.LastAnalyzed] = "test",
            [MetaKeys.UnresolvedEndpoints] = shop.Snapshot.Stats.UnresolvedEndpoints.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        var queries = new SlnmapQueries(store);

        foreach (string answer in new[]
        {
            await queries.ListEndpointsAsync(null, "/api/unknown"),
            await queries.FindEndpointAsync("/api/unknown", null),
            await queries.ListEndpointsAsync(null, null),
        })
        {
            Assert.Contains("note: 7 registration(s) could not be resolved statically and are not listed", answer, StringComparison.Ordinal);
            Assert.Contains("Refused.cs:", answer, StringComparison.Ordinal);
            Assert.Contains("cannot be traced to the place that creates it", answer, StringComparison.Ordinal);
        }

        // A route that is found needs no such note.
        Assert.DoesNotContain("could not be resolved statically", await queries.FindEndpointAsync("/api/Products/7", "GET"), StringComparison.Ordinal);
    }

    private List<Disclosure> Unresolved() => [.. Graph.Disclosures.Where(static d => d.Kind == DisclosureKinds.UnresolvedEndpoint)];

    private static List<string> Rows(CodeGraph graph) =>
    [
        .. graph.Nodes.Select(static n => $"{n.Id} {n.Kind} {n.Fqn} {n.FilePath} {n.Span}")
            .Concat(graph.Edges.Select(static e => $"{e.SourceId} {e.Kind} {e.TargetId}"))
            .Concat(graph.Disclosures.Select(static d => $"{d.Kind} {d.Detail} {d.FilePath} {d.SpanStart}"))
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>The project on disk, analyzed once for all tests.</summary>
    public sealed class Shop : IAsyncLifetime
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "slnmap-helpers", Guid.NewGuid().ToString("N"));

        public AnalysisSnapshot Snapshot { get; private set; } = null!;

        public string ProjectPath => Path.Combine(Directory, "Shop", "Shop.csproj");

        public async Task InitializeAsync()
        {
            Write("Shared/Shared.csproj", SharedProject);
            Write("Shared/SharedRoutes.cs", Shared);
            Write("Shop/Shop.csproj", WebProject);
            Write("Shop/Program.cs", """
                var app = WebApplication.Create(args);
                new Shop.Products().Map(app);
                Shop.Orders.Map(app);
                app.Run();
                """);
            Write("Shop/Infrastructure.cs", Infrastructure);
            Write("Shop/Products.cs", Products);
            Write("Shop/Orders.cs", Orders);
            Write("Shop/Refused.cs", Refused);
            DotNet.Run($"restore \"{ProjectPath}\"", Directory);
            Snapshot = await new RoslynSolutionAnalyzer().AnalyzeAsync(ProjectPath);
        }

        public Task DisposeAsync()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }

            return Task.CompletedTask;
        }

        public void Write(string path, string text)
        {
            string file = Path.Combine(Directory, path);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
    }
}
