using Slnmap.Analysis;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// <c>MapMethods(pattern, httpMethods, handler)</c> registrations were not extracted at
/// all — missing from list_endpoints, find_endpoint and the frontend linker. Each statically
/// known method in the modeled verb set (GET/POST/PUT/DELETE/PATCH) now yields one endpoint with
/// the same handler, location and group-prefix handling as MapGet; a method outside that set
/// (HEAD, OPTIONS — the same set controllers' [HttpHead]/[HttpOptions] are refused against) and a
/// method list that is not statically known are counted as unresolved with a reason, never guessed.
/// </summary>
public sealed class MapMethodsEndpointTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-mapmethods", Guid.NewGuid().ToString("N"));
    private AnalysisSnapshot _snapshot = null!;

    private CodeGraph Graph => _snapshot.Graph;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        string csproj = Path.Combine(_directory, "Assignments.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_directory, "Program.cs"), """
            var app = WebApplication.Create(args);
            Assignments.AssignmentEndpoints.Map(app);
            app.Run();
            """);
        File.WriteAllText(Path.Combine(_directory, "AssignmentEndpoints.cs"), """
            namespace Assignments;

            public static class AssignmentEndpoints
            {
                private const string Archive = "{assignmentId:int}/archive";

                public static void Map(WebApplication app)
                {
                    var group = app.MapGroup("/api/assignments");

                    // The reported shape: HttpMethods fields (static readonly, not const).
                    group.MapMethods("content-files/{fileId:int}/preview", new[] { HttpMethods.Get, HttpMethods.Head }, Preview);

                    // String literals, any case; a const pattern.
                    group.MapMethods(Archive, new string[] { "POST", "put" }, ArchiveAssignment);

                    // A collection expression.
                    group.MapMethods("{assignmentId:int}/notes", [HttpMethods.Patch, HttpMethods.Delete], Notes);

                    // A local holding the list; a lambda handler.
                    string[] summaryMethods = ["GET"];
                    group.MapMethods("summary", summaryMethods, () => Results.Ok());

                    // Not statically known: counted, never guessed.
                    group.MapMethods("dynamic", DynamicMethods(), Dynamic);

                    // Outside the modeled verb set only: counted.
                    group.MapMethods("probe", new[] { HttpMethods.Options }, Dynamic);
                }

                private static string[] DynamicMethods() => ["GET"];

                public static IResult Preview(int fileId) => Results.Ok();

                public static IResult ArchiveAssignment(int assignmentId) => Results.Ok();

                public static IResult Notes(int assignmentId) => Results.Ok();

                public static IResult Dynamic() => Results.Ok();
            }
            """);
        DotNet.Run($"restore \"{csproj}\"", _directory);
        _snapshot = await new RoslynSolutionAnalyzer().AnalyzeAsync(csproj);
    }

    public Task DisposeAsync()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public void HttpMethodsFields_OneEndpointPerModeledVerb_WithGroupPrefixAndHandler()
    {
        var get = GraphAssert.Node(Graph, NodeKind.Endpoint, "GET /api/assignments/content-files/{fileId:int}/preview");
        Assert.Equal("/api/assignments/content-files/{fileId:int}/preview", get.Name);
        GraphAssert.Edge(Graph, get, GraphAssert.Node(Graph, NodeKind.Method, "Assignments.AssignmentEndpoints.Preview(int)"), RelationshipKind.HandledBy);
        GraphAssert.Edge(Graph, GraphAssert.Node(Graph, NodeKind.Class, "Assignments.AssignmentEndpoints"), get, RelationshipKind.Contains);
        Assert.EndsWith("AssignmentEndpoints.cs", get.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void StringLiterals_AreUpperCased_EachVerbItsOwnEndpoint()
    {
        var post = GraphAssert.Node(Graph, NodeKind.Endpoint, "POST /api/assignments/{assignmentId:int}/archive");
        var put = GraphAssert.Node(Graph, NodeKind.Endpoint, "PUT /api/assignments/{assignmentId:int}/archive");
        var handler = GraphAssert.Node(Graph, NodeKind.Method, "Assignments.AssignmentEndpoints.ArchiveAssignment(int)");
        GraphAssert.Edge(Graph, post, handler, RelationshipKind.HandledBy);
        GraphAssert.Edge(Graph, put, handler, RelationshipKind.HandledBy);
        Assert.Equal(post.Span, put.Span); // one registration, one call site
    }

    [Fact]
    public void CollectionExpression_AndLocal_Resolve()
    {
        GraphAssert.Node(Graph, NodeKind.Endpoint, "PATCH /api/assignments/{assignmentId:int}/notes");
        GraphAssert.Node(Graph, NodeKind.Endpoint, "DELETE /api/assignments/{assignmentId:int}/notes");
        var summary = GraphAssert.Node(Graph, NodeKind.Endpoint, "GET /api/assignments/summary");
        Assert.Empty(Graph.OutgoingEdges(summary.Id, RelationshipKind.HandledBy)); // lambda handler
    }

    [Fact]
    public void UnknownMethodList_AndVerbsOutsideTheModeledSet_AreCounted_NotGuessed()
    {
        Assert.DoesNotContain(Graph.Nodes, n => n.Kind == NodeKind.Endpoint && n.Fqn.Contains("dynamic", StringComparison.Ordinal));
        Assert.DoesNotContain(Graph.Nodes, n => n.Kind == NodeKind.Endpoint && n.Fqn.Contains("probe", StringComparison.Ordinal));
        Assert.DoesNotContain(Graph.Nodes, n => n.Kind == NodeKind.Endpoint && n.Fqn.StartsWith("HEAD ", StringComparison.Ordinal));

        // dynamic (unknown list) + HEAD of the preview registration + OPTIONS of probe.
        var unresolved = _snapshot.Graph.Disclosures.Where(d => d.Kind == DisclosureKinds.UnresolvedEndpoint).ToList();
        Assert.Equal(3, _snapshot.Stats.UnresolvedEndpoints);
        Assert.Equal(3, unresolved.Count);
        Assert.Contains(unresolved, d => d.Detail.Contains("'HEAD'", StringComparison.Ordinal) && d.Detail.Contains("modeled verb set", StringComparison.Ordinal));
        Assert.Contains(unresolved, d => d.Detail.Contains("'OPTIONS'", StringComparison.Ordinal));
        Assert.Contains(unresolved, d => d.Detail.Contains("HTTP methods", StringComparison.Ordinal) && d.Detail.Contains("DynamicMethods()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FindEndpoint_AndListEndpoints_SeeMapMethodsRegistrations()
    {
        string dbDirectory = Path.Combine(_directory, "db");
        Directory.CreateDirectory(dbDirectory);
        await using var store = new SqliteGraphStore(Path.Combine(dbDirectory, "graph.db"));
        await store.SaveAsync(_snapshot.Graph, _snapshot.Files, new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" });
        var queries = new SlnmapQueries(store);

        string found = await queries.FindEndpointAsync("/api/assignments/content-files/7/preview", "GET");
        Assert.Contains("1 endpoint(s) match", found, StringComparison.Ordinal);
        Assert.Contains("Assignments.AssignmentEndpoints.Preview(int)", found, StringComparison.Ordinal);

        string listed = await queries.ListEndpointsAsync("PUT", "/api/assignments");
        Assert.Contains("1 endpoint(s) with verb PUT under '/api/assignments'", listed, StringComparison.Ordinal);
        Assert.Contains("PUT /api/assignments/{assignmentId:int}/archive", listed, StringComparison.Ordinal);
    }
}
