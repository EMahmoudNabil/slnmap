using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// find_endpoint given a route TEMPLATE: the query's own holes.
/// <list type="bullet">
/// <item>A constrained hole in the query (<c>{assignmentId:int}</c>) bound any literal segment of a
/// candidate, so <c>/api/assignments/{assignmentId:int}</c> also returned
/// <c>/api/assignments/user-options</c> — a path the <c>:int</c> parameter can never take. The
/// query's constraints now apply to the candidate literal it would bind, the same check the
/// candidate's constraints get against a concrete query segment.</item>
/// <item>An unconstrained hole (<c>{id}</c>) still matches a literal — the routes do overlap —
/// but when some candidate has a parameter at every position the query has one, those are the
/// matches and the literal siblings are listed separately, labelled: the template names the
/// parameter route, and ASP.NET routes the literal path to the literal route first.</item>
/// </list>
/// Concrete paths are unaffected (a literal query binds a candidate's hole only when the
/// candidate's constraint accepts it).
/// </summary>
public sealed class RouteTemplateQueryHoleTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-route-query-holes", Guid.NewGuid().ToString("N"));
    private SqliteGraphStore _store = null!;

    private static bool QueryAwareMatch(string template, string query) =>
        RouteTemplate.Matches(
            RouteTemplate.Normalize(template),
            RouteTemplate.Normalize(query),
            RouteConstraints.Parse(template),
            RouteConstraints.Parse(query));

    [Theory]
    // The reported shape: the query's :int hole cannot bind "user-options".
    [InlineData("/api/assignments/user-options", "/api/assignments/{assignmentId:int}", false)]
    [InlineData("/api/assignments/42", "/api/assignments/{assignmentId:int}", true)]
    [InlineData("/api/assignments/{assignmentId:int}", "/api/assignments/{assignmentId:int}", true)]
    [InlineData("/api/assignments/{id}", "/api/assignments/{assignmentId:int}", true)] // hole vs hole, as before
    [InlineData("/api/assignments/latest", "/api/assignments/{assignmentId:guid}", false)]
    [InlineData("/api/assignments/latest", "/api/assignments/{assignmentId:int?}", false)]
    [InlineData("/api/assignments/latest", "/api/assignments/{slug:alpha}", true)]
    [InlineData("/api/assignments/latest", "/api/assignments/{slug:custom}", true)] // unknown constraint accepts
    // An unconstrained query hole matches a literal (the routes overlap) — grouping is find_endpoint's job.
    [InlineData("/api/assignments/user-options", "/api/assignments/{p}", true)]
    // The candidate's own constraint still applies to a concrete query segment.
    [InlineData("/api/assignments/{assignmentId:int}", "/api/assignments/user-options", false)]
    [InlineData("/api/assignments/{assignmentId:int}", "/api/assignments/42", true)]
    public void Matches_AppliesTheQueryConstraintsToTheCandidateLiteral(string template, string query, bool expected) =>
        Assert.Equal(expected, QueryAwareMatch(template, query));

    [Theory]
    [InlineData("api/assignments/user-options", "api/assignments/{x}", true)]
    [InlineData("api/assignments/{x}", "api/assignments/{x}", false)]
    [InlineData("api/assignments/{x?}", "api/assignments/{x}", false)]
    [InlineData("api/assignments/{*x}", "api/assignments/{x}/{x}", false)]
    [InlineData("api/{x}/{x}", "api/assignments/{x}", false)] // the template's hole binds the query's literal — the other direction
    [InlineData("api/products/v{x}", "api/products/{x}", false)] // a complex segment holds a parameter
    [InlineData("api/assignments/{x}/notes", "api/{x}/{x}/notes", true)]
    [InlineData("api/assignments/42", "api/assignments/42", false)]
    public void QueryHoleBindsLiteral(string template, string query, bool expected) =>
        Assert.Equal(expected, RouteTemplate.QueryHoleBindsLiteral(template, query));

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        foreach (string fqn in new[]
        {
            "GET /api/assignments/{assignmentId:int}",
            "PUT /api/assignments/{assignmentId:int}",
            "GET /api/assignments/user-options",
            "GET /api/customers/export",
        })
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, fqn[(fqn.IndexOf(' ', StringComparison.Ordinal) + 1)..], fqn, "AssignmentEndpoints.cs", new SourceSpan(0, 1)));
        }

        _store = new SqliteGraphStore(Path.Combine(_directory, "graph.db"));
        await _store.SaveAsync(graph, [], new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" });
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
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
    public async Task FindEndpoint_ConstrainedTemplate_DoesNotReturnTheLiteralSibling()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/assignments/{assignmentId:int}", "GET");

        Assert.Contains("1 endpoint(s) match '/api/assignments/{assignmentId:int}':", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/assignments/{assignmentId:int}", result, StringComparison.Ordinal);
        Assert.DoesNotContain("user-options", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_UnconstrainedTemplate_ListsTheLiteralSiblingSeparately()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/assignments/{p}", "GET");

        Assert.Contains("1 endpoint(s) match '/api/assignments/{p}' (+1 literal route(s) listed separately):", result, StringComparison.Ordinal);
        int literalSection = result.IndexOf("Literal routes a {param} hole in the query also matches", StringComparison.Ordinal);
        Assert.True(literalSection > 0, result);
        Assert.True(result.IndexOf("GET /api/assignments/{assignmentId:int}", StringComparison.Ordinal) < literalSection, result);
        Assert.True(result.IndexOf("GET /api/assignments/user-options", StringComparison.Ordinal) > literalSection, result);
    }

    [Fact]
    public async Task FindEndpoint_TemplateMatchingOnlyLiterals_ListsThemAsMatches()
    {
        // No candidate has a parameter there: the literal route is the answer, as before.
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/customers/{customerId}", null);

        Assert.Contains("1 endpoint(s) match '/api/customers/{customerId}':", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/customers/export", result, StringComparison.Ordinal);
        Assert.DoesNotContain("listed separately", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_ConstrainedTemplate_MissNamesTheRejectedLiteral()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/customers/{customerId:int}", null);

        Assert.Contains("No endpoint matches '/api/customers/{customerId:int}'", result, StringComparison.Ordinal);
        Assert.Contains("Same route shape, but a route constraint rejects a segment", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/customers/export", result, StringComparison.Ordinal);
    }

    [Theory]
    // Concrete paths: unchanged.
    [InlineData("/api/assignments/42", "GET /api/assignments/{assignmentId:int}", "user-options")]
    [InlineData("/api/assignments/user-options", "GET /api/assignments/user-options", "{assignmentId:int}")]
    public async Task FindEndpoint_ConcretePath_IsUnchanged(string route, string expected, string absent)
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync(route, "GET");

        Assert.Contains($"1 endpoint(s) match '{route}':", result, StringComparison.Ordinal);
        Assert.Contains(expected, result, StringComparison.Ordinal);
        Assert.DoesNotContain(absent, result, StringComparison.Ordinal);
    }
}
