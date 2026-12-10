using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A literal path segment bound to a constrained parameter must satisfy the constraint.
/// <c>find_endpoint /api/orders/status-options</c> used to return the three
/// <c>/api/orders/{orderId:int}</c> endpoints too, although <c>:int</c> can never bind
/// "status-options" — and the cross-stack linker used the same skeleton match, so a frontend
/// call with a constant segment could link to an <c>:int</c> route. Unknown constraints,
/// catch-all and optional parameters, and placeholders in the query keep the skeleton-only answer.
/// </summary>
public sealed class RouteConstraintTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-route-constraints", Guid.NewGuid().ToString("N"));
    private SqliteGraphStore _store = null!;

    private static bool ConstrainedMatch(string template, string query) =>
        RouteTemplate.Matches(RouteTemplate.Normalize(template), RouteTemplate.Normalize(query), RouteConstraints.Parse(template));

    private static bool SkeletonMatch(string template, string query) =>
        RouteTemplate.Matches(RouteTemplate.Normalize(template), RouteTemplate.Normalize(query));

    // ── RouteTemplate.Matches with the template's constraints ────────────────

    [Theory]
    // The reported shape.
    [InlineData("/api/orders/{orderId:int}", "/api/orders/status-options", false)]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/42", true)]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/-7", true)]
    [InlineData("/api/orders/{orderId:INT}", "/api/orders/status-options", false)]
    [InlineData("/api/orders/{orderId:long}", "/api/orders/9999999999", true)]
    [InlineData("/api/orders/{orderId:long}", "/api/orders/latest", false)]
    [InlineData("/api/orders/{flag:bool}", "/api/orders/False", true)]
    [InlineData("/api/orders/{flag:bool}", "/api/orders/yes", false)]
    [InlineData("/api/orders/{orderId:guid}", "/api/orders/3F2504E0-4F89-11D3-9A0C-0305E82C3301", true)]
    [InlineData("/api/orders/{orderId:guid}", "/api/orders/42", false)]
    [InlineData("/api/orders/{day:datetime}", "/api/orders/2024-01-31", true)]
    [InlineData("/api/orders/{day:datetime}", "/api/orders/2024-01-31T10:00:00Z", true)]
    [InlineData("/api/orders/{day:datetime}", "/api/orders/yesterday", false)]
    [InlineData("/api/products/{price:decimal}", "/api/products/12.50", true)]
    [InlineData("/api/products/{price:decimal}", "/api/products/cheap", false)]
    [InlineData("/api/products/{weight:double}", "/api/products/1e5", true)]
    [InlineData("/api/products/{weight:double}", "/api/products/heavy", false)]
    [InlineData("/api/products/{weight:float}", "/api/products/1.5", true)]
    [InlineData("/api/products/{weight:float}", "/api/products/light", false)]
    [InlineData("/api/sellers/{name:alpha}", "/api/sellers/Acme", true)]
    [InlineData("/api/sellers/{name:alpha}", "/api/sellers/acme2", false)]
    [InlineData("/api/orders/{orderId:min(1)}", "/api/orders/1", true)]
    [InlineData("/api/orders/{orderId:min(1)}", "/api/orders/0", false)]
    [InlineData("/api/orders/{orderId:min(1)}", "/api/orders/first", false)]
    [InlineData("/api/orders/{orderId:max(10)}", "/api/orders/10", true)]
    [InlineData("/api/orders/{orderId:max(10)}", "/api/orders/11", false)]
    [InlineData("/api/orders/{page:range(1,5)}", "/api/orders/3", true)]
    [InlineData("/api/orders/{page:range(1,5)}", "/api/orders/6", false)]
    [InlineData("/api/products/{sku:minlength(3)}", "/api/products/ab", false)]
    [InlineData("/api/products/{sku:minlength(3)}", "/api/products/abc", true)]
    [InlineData("/api/products/{sku:maxlength(3)}", "/api/products/abcd", false)]
    [InlineData("/api/products/{sku:length(3)}", "/api/products/abc", true)]
    [InlineData("/api/products/{sku:length(3)}", "/api/products/ab", false)]
    [InlineData("/api/products/{sku:length(2,4)}", "/api/products/abcd", true)]
    [InlineData("/api/products/{sku:length(2,4)}", "/api/products/abcde", false)]
    // regex: unanchored unless the pattern anchors, case-insensitive, ':' and ')' inside the argument.
    [InlineData(@"/api/orders/{code:regex(^ord-\d+$)}", "/api/orders/ORD-12", true)]
    [InlineData(@"/api/orders/{code:regex(^ord-\d+$)}", "/api/orders/12", false)]
    [InlineData(@"/api/orders/{code:regex(\d)}", "/api/orders/a1b", true)]
    [InlineData(@"/api/orders/{code:regex(^a:(b|c)$)}", "/api/orders/a:c", true)]
    [InlineData(@"/api/orders/{code:regex(^a:(b|c)$)}", "/api/orders/a:d", false)]
    // Every constraint must accept; a known one still applies beside an unknown/custom one.
    [InlineData("/api/orders/{orderId:int:min(1)}", "/api/orders/0", false)]
    [InlineData("/api/orders/{orderId:int:min(1)}", "/api/orders/5", true)]
    [InlineData("/api/orders/{orderId:int:storeCode}", "/api/orders/latest", false)]
    [InlineData("/api/orders/{orderId:int:storeCode}", "/api/orders/5", true)]
    // A default does not loosen the constraint on a supplied segment.
    [InlineData("/api/orders/{orderId:int=5}", "/api/orders/latest", false)]
    [InlineData("/api/orders/{orderId:int=5}", "/api/orders/7", true)]
    // Nor does '?': an optional parameter's constraint applies when its segment is present.
    [InlineData("/api/orders/{orderId:int?}", "/api/orders/status-options", false)]
    [InlineData("/api/orders/{orderId:int?}", "/api/orders/42", true)]
    // The constraint is applied at the right segment, past collapsed slashes and mixed segments.
    [InlineData("/api/sellers/{sellerId}/orders/{orderId:int}", "/api/sellers/acme/orders/latest", false)]
    [InlineData("/api/sellers/{sellerId}/orders/{orderId:int}", "/api/sellers/acme/orders/7", true)]
    [InlineData("//api//sellers/{sellerId:int}//orders", "/api/sellers/acme/orders", false)]
    [InlineData("/api/{from}-{to}/{page:int}", "/api/{a}-{b}/2", true)]
    [InlineData("/api/{from}-{to}/{page:int}", "/api/{a}-{b}/last", false)]
    public void Matches_AppliesTheTemplatesInlineConstraints(string template, string query, bool expected)
    {
        Assert.True(SkeletonMatch(template, query), "precondition: the skeletons match");
        Assert.Equal(expected, ConstrainedMatch(template, query));
    }

    [Theory]
    // Unknown/custom constraints, required, and arguments that don't parse accept every value.
    [InlineData("/api/orders/{slug:storeCode}", "/api/orders/status-options")]
    [InlineData("/api/orders/{name:required}", "/api/orders/status-options")]
    [InlineData("/api/orders/{orderId:min(one)}", "/api/orders/status-options")]
    [InlineData("/api/orders/{sku:length(1,2,3)}", "/api/orders/status-options")]
    [InlineData("/api/orders/{code:regex(()}", "/api/orders/status-options")]
    [InlineData("/api/orders/{orderId:int(5)}", "/api/orders/status-options")]
    // A catch-all's constraints are never checked (its value spans segments); a plain default or
    // optional parameter has none to check.
    [InlineData("/api/orders/{*rest}", "/api/orders/status-options")]
    [InlineData("/api/orders/{**rest:int}", "/api/orders/status-options")]
    [InlineData("/api/orders/{orderId=5}", "/api/orders/status-options")]
    [InlineData("/api/orders/{orderId?}", "/api/orders/status-options")]
    // A placeholder in the query is not a value: never checked.
    [InlineData("/api/orders/{orderId:int}", "/api/orders/{orderId}")]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/{*}")]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/*")]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/:orderId")]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/v{*}")]
    [InlineData("/api/orders/{orderId:int}", "/api/orders/%34%32")]
    // The reverse direction (the query's hole absorbing the template's literal) is unaffected.
    [InlineData("/api/orders/status-options", "/api/orders/{orderId:int}")]
    public void Matches_KeepsTheSkeletonAnswer_WhenNoConstraintCanBeApplied(string template, string query) =>
        Assert.Equal(SkeletonMatch(template, query), ConstrainedMatch(template, query));

    [Theory]
    [InlineData("/api/orders/{orderId}")]
    [InlineData("/api/orders/status-options")]
    [InlineData("/api/orders/{*rest}")]
    [InlineData("/api/orders/{slug:storeCode}")]
    [InlineData("")]
    public void Parse_IsNull_WhenNothingIsCheckable(string template) =>
        Assert.Null(RouteConstraints.Parse(template));

    [Theory]
    // A complex segment is checkable: its literals and its parameters' constraints are matched.
    [InlineData("/api/files/{fileId:int}.pdf")]
    [InlineData("/api/files/{name}.{ext}")]
    public void Parse_IsNotNull_ForAComplexSegment(string template) =>
        Assert.NotNull(RouteConstraints.Parse(template));

    [Fact]
    public void MatchesWithTokenTolerance_AppliesConstraintsToo()
    {
        var constraints = RouteConstraints.Parse("/Manage/{orderId:int}");
        var tokenSegments = new HashSet<int> { 0 };

        Assert.True(RouteTemplate.MatchesWithTokenTolerance("manage/{x}", "manage/42", tokenSegments, constraints));
        Assert.False(RouteTemplate.MatchesWithTokenTolerance("manage/{x}", "manage/latest", tokenSegments, constraints));
    }

    // ── find_endpoint (the reported case) ────────────────────────────────────

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        foreach (string fqn in new[]
        {
            "GET /api/orders/status-options",
            "GET /api/orders/{orderId:int}",
            "PUT /api/orders/{orderId:int}",
            "DELETE /api/orders/{orderId:int}",
        })
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, fqn[(fqn.IndexOf(' ', StringComparison.Ordinal) + 1)..], fqn, "OrderEndpoints.cs", new SourceSpan(0, 1)));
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
    public async Task FindEndpoint_LiteralRoute_DoesNotReturnTheIntConstrainedSiblings()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/orders/status-options", null);

        Assert.Contains("1 endpoint(s) match '/api/orders/status-options'", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/status-options", result, StringComparison.Ordinal);
        Assert.DoesNotContain("{orderId:int}", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_NumericValue_StillBindsTheIntParameter()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/orders/42", null);

        Assert.Contains("3 endpoint(s) match '/api/orders/42'", result, StringComparison.Ordinal);
        Assert.DoesNotContain("status-options", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_PlaceholderQuery_KeepsMatchingEverySameShapedRoute()
    {
        // The parameter routes are the matches; the literal sibling is still listed, apart.
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/orders/{id}", null);

        Assert.Contains("3 endpoint(s) match '/api/orders/{id}' (+1 literal route(s) listed separately)", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/status-options", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_Miss_NamesTheEndpointTheConstraintRuledOut()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/orders/status-options", "PUT");

        Assert.Contains("No endpoint matches '/api/orders/status-options' with verb PUT", result, StringComparison.Ordinal);
        Assert.Contains("a route constraint rejects a segment of this path", result, StringComparison.Ordinal);
        Assert.Contains("PUT /api/orders/{orderId:int}", result, StringComparison.Ordinal);
    }

    // ── The cross-stack linker uses the same rule ────────────────────────────

    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "OrderEndpoints.cs", new SourceSpan(0, 1));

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
    public void Linker_ConstantSegment_DoesNotLinkToAnIntRoute()
    {
        var result = LinkSingle(CallSite("GET", "/orders/latest"), Endpoint("GET", "/api/orders/{orderId:int}"));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.Empty(result.Endpoints);
    }

    [Fact]
    public void Linker_ConstantSegment_LinksOnlyTheLiteralSibling()
    {
        var literal = Endpoint("GET", "/api/orders/status-options");
        var constrained = Endpoint("GET", "/api/orders/{orderId:int}");

        var result = LinkSingle(CallSite("GET", "/orders/status-options"), literal, constrained);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([literal], result.Endpoints);
    }

    [Fact]
    public void Linker_VerbMismatch_NamesOnlyEndpointsThatCouldBindThePath()
    {
        // No PUT can bind "status-options" ({orderId:int} cannot): a verb mismatch naming only
        // the literal GET, never a link to PUT /api/orders/{orderId:int}.
        var literal = Endpoint("GET", "/api/orders/status-options");
        var getById = Endpoint("GET", "/api/orders/{orderId:int}");
        var putById = Endpoint("PUT", "/api/orders/{orderId:int}");

        var result = LinkSingle(CallSite("PUT", "/orders/status-options"), literal, getById, putById);

        Assert.Equal(CallSiteLinkOutcome.VerbMismatch, result.Outcome);
        Assert.Empty(result.Endpoints);
        Assert.Equal([literal], result.ConflictingVerbEndpoints);
    }

    [Fact]
    public void Linker_AbsoluteUrlCallSite_AppliesConstraintsToo()
    {
        var result = LinkSingle(
            CallSite("PUT", "https://shop.example.com/api/orders/status-options"),
            Endpoint("PUT", "/api/orders/{orderId:int}"));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
    }

    [Fact]
    public void Linker_HoleInTheCallSite_StillFansOutToEveryCandidate()
    {
        var literal = Endpoint("GET", "/api/orders/status-options");
        var constrained = Endpoint("GET", "/api/orders/{orderId:int}");

        var result = LinkSingle(CallSite("GET", "/orders/{*}"), literal, constrained);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
    }

    [Fact]
    public void Linker_NumericSegment_LinksTheIntRoute()
    {
        var literal = Endpoint("GET", "/api/orders/status-options");
        var constrained = Endpoint("GET", "/api/orders/{orderId:int}");

        var result = LinkSingle(CallSite("GET", "/orders/42"), literal, constrained);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([constrained], result.Endpoints);
    }
}
