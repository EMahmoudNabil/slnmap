using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Follow-ups to the optional / catch-all parameter shapes:
/// <list type="bullet">
/// <item>list_endpoints' prefix filter compared skeletons as plain text, so once optional and
/// catch-all parameters got their own tokens (<c>{x?}</c>, <c>{*x}</c>) a prefix with a hole
/// (<c>/api/files/{path}</c>) stopped listing them;</item>
/// <item>the linker ranked every parameter alike, so <c>/api/orders/{orderId:int}</c> and
/// <c>/api/orders/{slug}</c> stayed ambiguous for <c>/api/orders/42</c> — ASP.NET ranks the
/// constrained one first;</item>
/// <item>a complex segment (<c>{name}.{ext}</c>, <c>v{version}</c>) never matched a concrete
/// segment, so <c>/api/files/readme.pdf</c> found nothing.</item>
/// </list>
/// </summary>
public sealed class RouteTemplateComplexAndPrecedenceTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-route-complex", Guid.NewGuid().ToString("N"));
    private SqliteGraphStore _store = null!;

    private static bool ConstrainedMatch(string template, string query) =>
        RouteTemplate.Matches(RouteTemplate.Normalize(template), RouteTemplate.Normalize(query), RouteConstraints.Parse(template));

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        foreach (string fqn in new[]
        {
            "GET /api/files/{fileId}",
            "GET /api/files/{fileId?}/meta",
            "GET /api/files/{*path}",
            "GET /api/files/readme",
            "GET /api/files/{name}.{ext}",
            "GET /api/orders/{orderId:int?}",
            "GET /api/orders/latest",
            "GET /api/products/v{version:int}/catalog",
        })
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, fqn[(fqn.IndexOf(' ', StringComparison.Ordinal) + 1)..], fqn, "Endpoints.cs", new SourceSpan(0, 1)));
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

    // ── list_endpoints prefix ────────────────────────────────────────────────

    [Theory]
    // A literal prefix is a plain text prefix, partial last word included — as before.
    [InlineData("api/files", "api/files/{x}", true)]
    [InlineData("api/fil", "api/files/{x}", true)]
    [InlineData("api/files/rea", "api/files/readme", true)]
    [InlineData("api/orders", "api/files/{x}", false)]
    [InlineData("api/files/{x}", "api/files/{x}", true)]
    // A hole in the prefix matches a parameter of any kind.
    [InlineData("api/files/{x}", "api/files/{x?}", true)]
    [InlineData("api/files/{x}", "api/files/{*x}", true)]
    [InlineData("api/files/{x}/meta", "api/files/{x?}/meta", true)]
    [InlineData("api/files/{x?}", "api/files/{x}", true)]
    [InlineData("api/{x}/{x}", "api/files/{x}", false)] // a hole never matches a literal
    [InlineData("api/files/{x}", "api/files/readme", false)]
    [InlineData("api/files/{x}/meta", "api/files/{x}", false)] // the prefix is longer
    // A last-segment catch-all binds every prefix segment from its position on.
    [InlineData("api/files/reports/2026", "api/files/{*x}", true)]
    [InlineData("api/files/{x}/{x}", "api/files/{*x}", true)]
    [InlineData("api/orders/reports", "api/files/{*x}", false)]
    [InlineData("api/files/reports", "api/files/{x}", false)]
    public void StartsWithPrefix_IsHoleAware(string prefix, string template, bool expected) =>
        Assert.Equal(expected, RouteTemplate.StartsWithPrefix(template, prefix));

    [Fact]
    public async Task ListEndpoints_PrefixWithAHole_ListsOptionalAndCatchAllParameters()
    {
        string result = await new SlnmapQueries(_store).ListEndpointsAsync(null, "/api/files/{path}");

        Assert.Contains("4 endpoint(s) under '/api/files/{path}'", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{fileId}", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{fileId?}/meta", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{*path}", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{name}.{ext}", result, StringComparison.Ordinal); // text prefix "api/files/{x}"
        Assert.DoesNotContain("GET /api/files/readme", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListEndpoints_LiteralPrefix_IsUnchanged()
    {
        string result = await new SlnmapQueries(_store).ListEndpointsAsync(null, "/api/files");

        Assert.Contains("5 endpoint(s) under '/api/files'", result, StringComparison.Ordinal);
    }

    // ── Complex segments ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("/api/files/{name}.{ext}", "/api/files/readme.pdf", true)]
    [InlineData("/api/files/{name}.{ext}", "/api/files/archive.tar.gz", true)] // name=archive.tar, ext=gz
    [InlineData("/api/files/{name}.{ext}", "/api/files/readme", false)]
    [InlineData("/api/files/{name}.{ext}", "/api/files/readme.", false)]
    [InlineData("/api/files/{name}.{ext}", "/api/files/.pdf", false)]
    [InlineData("/api/files/{name}.pdf", "/api/files/readme.PDF", true)]
    [InlineData("/api/files/{name}.pdf", "/api/files/readme.txt", false)]
    [InlineData("/api/files/{fileId:int}.pdf", "/api/files/42.pdf", true)]
    [InlineData("/api/files/{fileId:int}.pdf", "/api/files/readme.pdf", false)]
    // An optional last parameter after '.' may be absent.
    [InlineData("/api/files/{name}.{ext?}", "/api/files/readme", true)]
    [InlineData("/api/files/{name}.{ext?}", "/api/files/readme.pdf", true)]
    [InlineData("/api/files/{name}.{ext?}", "/api/files/readme.", false)]
    // A literal prefix.
    [InlineData("/api/products/v{version}/catalog", "/api/products/v2/catalog", true)]
    [InlineData("/api/products/v{version}/catalog", "/api/products/2/catalog", false)]
    [InlineData("/api/products/v{version}/catalog", "/api/products/v/catalog", false)]
    [InlineData("/api/products/v{version:int}/catalog", "/api/products/vnext/catalog", false)]
    [InlineData("/api/products/v{version:int}/catalog", "/api/products/v10/catalog", true)]
    [InlineData("/api/{from}-{to}/orders", "/api/2026-01-2026-03/orders", true)]
    [InlineData("/api/{from}-{to}/orders", "/api/202601/orders", false)]
    public void Matches_ComplexSegment_LikeAspNet(string template, string query, bool expected) =>
        Assert.Equal(expected, ConstrainedMatch(template, query));

    [Theory]
    // What is not modelled keeps the old skeleton answer: an identical segment or a hole matches,
    // a different concrete segment does not.
    [InlineData("/api/files/{name}{ext}", "/api/files/readme", false)] // adjacent parameters: refused by ASP.NET
    [InlineData("/api/files/{name}-{ext?}", "/api/files/readme-pdf", false)] // optional not after '.'
    [InlineData("/api/files/{name}.{ext=pdf}", "/api/files/readme.pdf", false)] // a default inside a complex segment
    [InlineData("/api/files/{name}.{ext}", "/api/files/{x}.pdf", false)] // a placeholder, not a value
    [InlineData("/api/files/{name}.{ext}", "/api/files/{id}", true)]
    [InlineData("/api/files/{name}.{ext}", "/api/files/{a}.{b}", true)]
    public void Matches_ComplexSegment_NotModelled_KeepsTheSkeletonAnswer(string template, string query, bool expected) =>
        Assert.Equal(expected, ConstrainedMatch(template, query));

    [Fact]
    public async Task FindEndpoint_ComplexSegment_FindsAConcretePath()
    {
        var queries = new SlnmapQueries(_store);

        string pdf = await queries.FindEndpointAsync("/api/files/readme.pdf", "GET");
        Assert.Contains("GET /api/files/{name}.{ext}", pdf, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{fileId}", pdf, StringComparison.Ordinal);

        string version = await queries.FindEndpointAsync("/api/products/v2/catalog", "GET");
        Assert.Contains("GET /api/products/v{version:int}/catalog", version, StringComparison.Ordinal);

        string notAVersion = await queries.FindEndpointAsync("/api/products/vnext/catalog", "GET");
        Assert.StartsWith("No endpoint matches '/api/products/vnext/catalog'", notAVersion, StringComparison.Ordinal);
    }

    // ── Linker precedence ────────────────────────────────────────────────────

    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode CallSite(string verb, string template) =>
        SymbolNode.Create(NodeKind.FrontendCallSite, template, $"{verb} src/orders.ts:1:1", "orders.ts", new SourceSpan(0, 1));

    private static CallSiteLinkResult LinkSingle(SymbolNode callSite, params SymbolNode[] endpoints)
    {
        var graph = new CodeGraph();
        graph.AddNode(callSite);
        foreach (var endpoint in endpoints)
        {
            graph.AddNode(endpoint);
        }

        return Assert.Single(CrossStackLinker.Link(graph));
    }

    [Fact]
    public void Linker_ConstrainedParameter_BeatsAnUnconstrainedOne()
    {
        // Was a set edge to both: the two parameters share the skeleton token {x}.
        var byId = Endpoint("GET", "/api/orders/{orderId:int}");
        var bySlug = Endpoint("GET", "/api/orders/{slug}");

        var result = LinkSingle(CallSite("GET", "/orders/42"), byId, bySlug);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([byId], result.Endpoints);
    }

    [Fact]
    public void Linker_ConstrainedParameter_RejectingTheValue_LeavesTheUnconstrainedOne()
    {
        var byId = Endpoint("GET", "/api/orders/{orderId:int}");
        var bySlug = Endpoint("GET", "/api/orders/{slug}");

        var result = LinkSingle(CallSite("GET", "/orders/acme-spring"), byId, bySlug);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([bySlug], result.Endpoints);
    }

    [Fact]
    public void Linker_ConstrainedOptionalParameter_BeatsAnUnconstrainedOne()
    {
        var byId = Endpoint("GET", "/api/orders/{orderId:int?}");
        var bySlug = Endpoint("GET", "/api/orders/{slug}");

        var result = LinkSingle(CallSite("GET", "/orders/42"), byId, bySlug);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([byId], result.Endpoints);
    }

    [Theory]
    // A constraint that might reject the value at runtime is never ranked on: still ambiguous.
    [InlineData("/api/orders/{orderId:storeCode}")]
    [InlineData("/api/orders/{orderId:int:storeCode}")]
    public void Linker_UnknownConstraint_IsNotRankedOn(string constrained)
    {
        var result = LinkSingle(CallSite("GET", "/orders/42"), Endpoint("GET", constrained), Endpoint("GET", "/api/orders/{slug}"));

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
    }

    [Fact]
    public void Linker_HoleInTheCall_StaysASetEdge_EvenWithAConstraint()
    {
        var result = LinkSingle(
            CallSite("GET", "/orders/{*}"), Endpoint("GET", "/api/orders/{orderId:int}"), Endpoint("GET", "/api/orders/{slug}"));

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
    }

    [Fact]
    public void Linker_Literal_StillBeatsAConstrainedParameter()
    {
        var literal = Endpoint("GET", "/api/orders/42");
        var byId = Endpoint("GET", "/api/orders/{orderId:int}");

        var result = LinkSingle(CallSite("GET", "/orders/42"), literal, byId);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([literal], result.Endpoints);
    }

    [Theory]
    // A complex segment ranks with a constrained parameter: after a literal, before a parameter.
    [InlineData("/files/readme.pdf", "/api/files/{name}.{ext}")]
    [InlineData("/files/report.pdf", "/api/files/report.pdf")]
    public void Linker_ComplexSegment_RanksBetweenALiteralAndAParameter(string callTemplate, string winner)
    {
        var complex = Endpoint("GET", "/api/files/{name}.{ext}");
        var parameter = Endpoint("GET", "/api/files/{fileId}");
        var literal = Endpoint("GET", "/api/files/report.pdf");

        var result = LinkSingle(CallSite("GET", callTemplate), complex, parameter, literal);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([Endpoint("GET", winner)], result.Endpoints);
    }

    [Fact]
    public void Linker_ComplexSegment_LinksAConcreteCall()
    {
        var versioned = Endpoint("GET", "/api/products/v{version:int}/catalog");

        Assert.Equal(CallSiteLinkOutcome.Unique, LinkSingle(CallSite("GET", "/products/v2/catalog"), versioned).Outcome);
        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, LinkSingle(CallSite("GET", "/products/vnext/catalog"), versioned).Outcome);
    }
}
