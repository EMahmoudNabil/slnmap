using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Route parameters whose shape is more than "one segment": optional (<c>{id?}</c>,
/// <c>{id:int?}</c>, <c>{page=1}</c>), catch-all (<c>{*path}</c>, <c>{**path}</c>), and parameters
/// whose regex carries <c>?</c>, <c>#</c>, <c>{{ }}</c> or <c>/</c>. Normalize used to cut a
/// template at its first <c>?</c>/<c>#</c> (meant for a call site's query string), so an optional
/// or such a regex parameter became a broken literal that no path ever matched — those endpoints
/// were hidden from find_endpoint and never linked; a <c>}}</c> inside a regex split the
/// parameter; and a catch-all bound exactly one segment. ASP.NET's own rules now apply: an
/// optional segment may be absent, a catch-all binds zero or more segments, and a literal or
/// one-segment parameter still wins over a catch-all in the linker's precedence.
/// </summary>
public sealed class RouteTemplateParameterShapeTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-route-shapes", Guid.NewGuid().ToString("N"));
    private SqliteGraphStore _store = null!;

    private static bool ConstrainedMatch(string template, string query) =>
        RouteTemplate.Matches(RouteTemplate.Normalize(template), RouteTemplate.Normalize(query), RouteConstraints.Parse(template));

    // ── Normalize ────────────────────────────────────────────────────────────

    [Theory]
    // Optional and defaulted parameters stay whole.
    [InlineData("/api/orders/{id?}", "api/orders/{x?}")]
    [InlineData("/api/orders/{orderId:int?}", "api/orders/{x?}")]
    [InlineData("/api/orders/{page=1}", "api/orders/{x?}")]
    [InlineData("/api/orders/{page:int=1}", "api/orders/{x?}")]
    [InlineData("/api/orders/{year?}/{month?}", "api/orders/{x?}/{x?}")]
    // Catch-alls, as the last segment only; the TS extractor's anonymous {*} is a one-segment hole.
    [InlineData("/api/files/{*path}", "api/files/{*x}")]
    [InlineData("/api/files/{**path}", "api/files/{*x}")]
    [InlineData("/api/files/{*path:regex(^[a-z]+/[a-z]+$)}", "api/files/{*x}")]
    [InlineData("/api/files/{*}", "api/files/{x}")]
    [InlineData("/api/{*path}/files", "api/{x}/files")]
    // A parameter inside a mixed segment is always {x}.
    [InlineData("/api/files/{name}.{ext?}", "api/files/{x}.{x}")]
    // A regex with '?', '#', escaped braces or '/' stays one parameter.
    [InlineData(@"/api/products/{code:regex(^ord-?\d+$)}", "api/products/{x}")]
    [InlineData("/api/products/{tag:regex(^[^#?]+$)}", "api/products/{x}")]
    [InlineData(@"/api/products/{code:regex(^\d{{3}}$)}", "api/products/{x}")]
    [InlineData(@"/api/products/{code:regex(^[a-z]{{2}}/[a-z]+$)}/details", "api/products/{x}/details")]
    [InlineData("/api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}", "api/sellers/{x}")]
    // A call site's query string and fragment are still stripped — outside a parameter.
    [InlineData("/api/orders?page=2", "api/orders")]
    [InlineData("/api/orders?{*}", "api/orders")]
    [InlineData("/api/orders/{*}?page={*}", "api/orders/{x}")]
    [InlineData("/api/orders/{*}#top", "api/orders/{x}")]
    [InlineData("/api/orders?filter={status}", "api/orders")]
    [InlineData("https://shop.example.com/api/orders/{*}?page=2", "api/orders/{x}")]
    // Text the route parser would refuse keeps the earlier reading.
    [InlineData("/api/orders/{", "api/orders/{")]
    [InlineData("/api/orders/{id}}", "api/orders/{x}}")]
    public void Normalize_KeepsParametersWhole(string input, string expected) =>
        Assert.Equal(expected, RouteTemplate.Normalize(input));

    [Theory]
    [InlineData("api/orders/{x?}")]
    [InlineData("api/files/{*x}")]
    [InlineData("api/orders/{x}/items")]
    public void Normalize_IsIdempotentOnASkeleton(string skeleton) =>
        Assert.Equal(skeleton, RouteTemplate.Normalize(skeleton));

    [Fact]
    public void Constraints_StayAlignedWithTheSkeleton_PastEscapedBracesAndSlashesInARegex()
    {
        // Before: "}}" ended the regex parameter early, so the segments after it shifted and the
        // :int constraint was looked up at the wrong index (or not at all).
        const string Template = @"/api/products/{code:regex(^[a-z]{{2}}/[a-z]+$)}/{page:int}";

        Assert.Equal("api/products/{x}/{x}", RouteTemplate.Normalize(Template));
        Assert.True(ConstrainedMatch(Template, "/api/products/{code}/2"));
        Assert.False(ConstrainedMatch(Template, "/api/products/{code}/last"));
    }

    // ── Matches: optional segments ───────────────────────────────────────────

    [Theory]
    [InlineData("/api/orders/{id?}", "/api/orders", true)]
    [InlineData("/api/orders/{id?}", "/api/orders/42", true)]
    [InlineData("/api/orders/{id?}", "/api/orders/42/items", false)]
    [InlineData("/api/orders/{id?}", "/api", false)]
    // With :int? the constraint applies when the segment is present.
    [InlineData("/api/orders/{id:int?}", "/api/orders", true)]
    [InlineData("/api/orders/{id:int?}", "/api/orders/42", true)]
    [InlineData("/api/orders/{id:int?}", "/api/orders/latest", false)]
    // A default value makes the segment optional too, as in ASP.NET.
    [InlineData("/api/orders/{page:int=1}", "/api/orders", true)]
    [InlineData("/api/orders/{page:int=1}", "/api/orders/latest", false)]
    // Only a TRAILING run of optional segments may be absent.
    [InlineData("/api/orders/{year?}/{month?}", "/api/orders", true)]
    [InlineData("/api/orders/{year?}/{month?}", "/api/orders/2024", true)]
    [InlineData("/api/orders/{year?}/{month?}", "/api/orders/2024/5", true)]
    [InlineData("/api/orders/{year?}/{month?}", "/api/orders/2024/5/1", false)]
    [InlineData("/api/{version?}/orders", "/api/orders", false)]
    [InlineData("/api/{version?}/orders", "/api/v2/orders", true)]
    // A hole matches a hole, whatever its kind.
    [InlineData("/api/orders/{id?}", "/api/orders/{orderId}", true)]
    [InlineData("/api/orders/{id}", "/api/orders/{orderId?}", true)]
    // A hole in the query is one segment, never an optional one.
    [InlineData("/api/orders", "/api/orders/{id?}", false)]
    // Two different literals still never bind.
    [InlineData("/api/orders/{id?}", "/api/sellers", false)]
    public void Matches_OptionalSegment_MayBeAbsent(string template, string query, bool expected) =>
        Assert.Equal(expected, ConstrainedMatch(template, query));

    // ── Matches: catch-all ───────────────────────────────────────────────────

    [Theory]
    [InlineData("/api/files/{*path}", "/api/files", true)]
    [InlineData("/api/files/{*path}", "/api/files/a", true)]
    [InlineData("/api/files/{*path}", "/api/files/a/b/c", true)]
    [InlineData("/api/files/{**path}", "/api/files/a/b/c", true)]
    [InlineData("/api/files/{*path}", "/api/files/{*}/{*}", true)]
    [InlineData("/api/files/{*path}", "/api", false)]
    [InlineData("/api/files/{*path}", "/api/orders/a", false)]
    [InlineData("/api/files/{*path}", "/api/orders", false)]
    [InlineData("/{*slug}", "/", true)]
    [InlineData("/{*slug}", "/a/b/c", true)]
    // A catch-all's constraints are never checked: its value spans segments.
    [InlineData("/api/files/{*path:int}", "/api/files/a/b", true)]
    [InlineData("/api/files/{*path:regex(^[a-z]+/[a-z]+$)}", "/api/files/a/b", true)]
    // Not the last segment: ASP.NET refuses it there; it is matched as one segment.
    [InlineData("/api/{*path}/files", "/api/a/b/files", false)]
    [InlineData("/api/{*path}/files", "/api/a/files", true)]
    // The TS extractor's anonymous {*} is one segment, never a catch-all.
    [InlineData("/api/files/{*}", "/api/files/a/b", false)]
    public void Matches_CatchAll_BindsTheRestOfThePath(string template, string query, bool expected) =>
        Assert.Equal(expected, ConstrainedMatch(template, query));

    [Fact]
    public void MatchesWithTokenTolerance_OptionalAndCatchAllSegments()
    {
        var tokenSegments = new HashSet<int> { 0 };

        Assert.True(RouteTemplate.MatchesWithTokenTolerance("order-items/{x?}", "orderitems", tokenSegments));
        Assert.True(RouteTemplate.MatchesWithTokenTolerance("order-items/{x?}", "orderitems/42", tokenSegments));
        Assert.True(RouteTemplate.MatchesWithTokenTolerance("order-files/{*x}", "orderfiles/a/b", tokenSegments));
        Assert.False(RouteTemplate.MatchesWithTokenTolerance("order-items/{x}", "orderitems", tokenSegments));
    }

    // ── Matches: regex constraints with '?', '#', '{{ }}' and '/' ────────────

    [Theory]
    [InlineData(@"/api/products/{code:regex(^ord-?\d+$)}", "/api/products/ord-12", true)]
    [InlineData(@"/api/products/{code:regex(^ord-?\d+$)}", "/api/products/ord12", true)]
    [InlineData(@"/api/products/{code:regex(^ord-?\d+$)}", "/api/products/latest", false)]
    [InlineData("/api/products/{tag:regex(^[^#?]+$)}", "/api/products/sale", true)]
    [InlineData(@"/api/products/{code:regex(^\d{{3}}$)}", "/api/products/123", true)]
    [InlineData(@"/api/products/{code:regex(^\d{{3}}$)}", "/api/products/12", false)]
    // A one-segment parameter never binds a '/' (ASP.NET splits the path first), so a regex that
    // requires one rejects every single segment — and a two-segment path is the wrong shape.
    [InlineData("/api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}", "/api/sellers/acme", false)]
    [InlineData("/api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}", "/api/sellers/acme/books", false)]
    [InlineData("/api/sellers/{slug:regex(^[a-z/]+$)}", "/api/sellers/acme", true)]
    // A placeholder still matches it.
    [InlineData("/api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}", "/api/sellers/{slug}", true)]
    public void Matches_RegexWithReservedCharacters_IsOneParameter(string template, string query, bool expected) =>
        Assert.Equal(expected, ConstrainedMatch(template, query));

    // ── find_endpoint ────────────────────────────────────────────────────────

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        foreach (string fqn in new[]
        {
            "GET /api/orders/{orderId:int?}",
            "GET /api/files/readme",
            "GET /api/files/{*path}",
            @"GET /api/products/{code:regex(^\d{{3}}$)}",
            "GET /api/products/{tag:regex(^[^#?]+$)}/details",
            "GET /api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}",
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

    [Theory]
    [InlineData("/api/orders")]
    [InlineData("/api/orders/42")]
    [InlineData("/api/orders/{orderId:int?}")]
    [InlineData("/api/orders?page=2")]
    public async Task FindEndpoint_OptionalSegment_FoundWithAndWithoutIt(string route)
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync(route, null);

        Assert.Contains($"1 endpoint(s) match '{route}'", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/{orderId:int?}", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_OptionalIntSegment_ConstraintAppliesWhenPresent()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/orders/latest", null);

        Assert.Contains("No endpoint matches '/api/orders/latest'", result, StringComparison.Ordinal);
        Assert.Contains("a route constraint rejects a segment of this path", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/files")]
    [InlineData("/api/files/a")]
    [InlineData("/api/files/a/b/c")]
    public async Task FindEndpoint_CatchAll_BindsZeroOrMoreSegments(string route)
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync(route, null);

        Assert.Contains($"1 endpoint(s) match '{route}'", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{*path}", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_LiteralBesideACatchAll_ListsBoth()
    {
        // find_endpoint lists every route the path can bind (no precedence) — as for {id} siblings.
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/files/readme", null);

        Assert.Contains("2 endpoint(s) match '/api/files/readme'", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/readme", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/files/{*path}", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/products/123", @"GET /api/products/{code:regex(^\d{{3}}$)}")]
    [InlineData("/api/products/sale/details", "GET /api/products/{tag:regex(^[^#?]+$)}/details")]
    [InlineData("/api/sellers/{slug}", "GET /api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}")]
    public async Task FindEndpoint_RegexWithReservedCharacters_IsFound(string route, string endpoint)
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync(route, null);

        Assert.Contains($"1 endpoint(s) match '{route}'", result, StringComparison.Ordinal);
        Assert.Contains(endpoint, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindEndpoint_RegexWithEscapedBraces_StillRejectsWhatTheRegexRejects()
    {
        string result = await new SlnmapQueries(_store).FindEndpointAsync("/api/products/12", null);

        Assert.Contains("No endpoint matches '/api/products/12'", result, StringComparison.Ordinal);
    }

    // ── The cross-stack linker ───────────────────────────────────────────────

    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode CallSite(string verb, string template) =>
        SymbolNode.Create(NodeKind.FrontendCallSite, template, $"{verb} src/files.ts:1:1", "files.ts", new SourceSpan(0, 1));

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

    [Theory]
    [InlineData("/orders")]
    [InlineData("/orders/42")]
    [InlineData("/orders?page={*}")]
    public void Linker_OptionalSegment_LinksWithAndWithoutIt(string callTemplate)
    {
        var endpoint = Endpoint("GET", "/api/orders/{orderId:int?}");

        var result = LinkSingle(CallSite("GET", callTemplate), endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
    }

    [Fact]
    public void Linker_OptionalIntSegment_ConstantSegmentDoesNotLink()
    {
        var result = LinkSingle(CallSite("GET", "/orders/latest"), Endpoint("GET", "/api/orders/{orderId:int?}"));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
    }

    [Theory]
    [InlineData("/files")]
    [InlineData("/files/a")]
    [InlineData("/files/a/b/c")]
    [InlineData("/files/{*}/{*}")]
    public void Linker_CatchAll_LinksZeroOrMoreSegments(string callTemplate)
    {
        var endpoint = Endpoint("GET", "/api/files/{*path}");

        var result = LinkSingle(CallSite("GET", callTemplate), endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
    }

    [Theory]
    // A literal beats a parameter beats a catch-all, at the call's concrete segment.
    [InlineData("/files/readme", "/api/files/readme")]
    [InlineData("/files/42", "/api/files/{fileId}")]
    // Only the catch-all can bind more than one segment.
    [InlineData("/files/a/b", "/api/files/{*path}")]
    public void Linker_Precedence_LiteralAndParameterBeatACatchAll(string callTemplate, string winner)
    {
        var literal = Endpoint("GET", "/api/files/readme");
        var parameter = Endpoint("GET", "/api/files/{fileId}");
        var catchAll = Endpoint("GET", "/api/files/{*path}");

        var result = LinkSingle(CallSite("GET", callTemplate), literal, parameter, catchAll);

        Assert.Equal([Endpoint("GET", winner)], result.Endpoints);
        Assert.Contains(result.Outcome, new[] { CallSiteLinkOutcome.PrecedenceResolved, CallSiteLinkOutcome.Unique });
    }

    [Fact]
    public void Linker_Precedence_HoleInTheCall_StaysASetEdge()
    {
        // No concrete value at the differing segment: every candidate stays, as for {id} siblings.
        var literal = Endpoint("GET", "/api/files/readme");
        var parameter = Endpoint("GET", "/api/files/{fileId}");
        var catchAll = Endpoint("GET", "/api/files/{*path}");

        var result = LinkSingle(CallSite("GET", "/files/{*}"), literal, parameter, catchAll);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(3, result.Endpoints.Count);
    }

    [Fact]
    public void Linker_Precedence_FollowsTheTemplatesSegments_AsAspNetDoes()
    {
        // ASP.NET ranks templates segment by segment: /api/files/{*path} (literal, literal,
        // catch-all) is more specific than /api/{section}/a/b (literal, parameter, ...) at the
        // second segment, so it wins /api/files/a/b although a catch-all ranks last on its own.
        var catchAll = Endpoint("GET", "/api/files/{*path}");
        var parameter = Endpoint("GET", "/api/{section}/a/b");

        var result = LinkSingle(CallSite("GET", "/files/a/b"), catchAll, parameter);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([catchAll], result.Endpoints);
    }

    [Theory]
    [InlineData("/orders", "/api/orders")]
    [InlineData("/orders/42", "/api/orders/{orderId?}")]
    public void Linker_Precedence_ATemplateEndingWithThePath_BeatsAnAbsentOptionalSegment(string callTemplate, string winner)
    {
        var literal = Endpoint("GET", "/api/orders");
        var optional = Endpoint("GET", "/api/orders/{orderId?}");

        var result = LinkSingle(CallSite("GET", callTemplate), literal, optional);

        Assert.Equal([Endpoint("GET", winner)], result.Endpoints);
    }

    [Fact]
    public void Linker_Precedence_AnAbsentOptionalSegment_BeatsAnEmptyCatchAll()
    {
        var optional = Endpoint("GET", "/api/orders/{orderId?}");
        var catchAll = Endpoint("GET", "/api/orders/{*rest}");

        var result = LinkSingle(CallSite("GET", "/orders"), optional, catchAll);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([optional], result.Endpoints);
    }

    [Fact]
    public void Linker_RootCatchAll_DoesNotMakeACleanLinkPrefixAmbiguous()
    {
        // "/orders" as-is matches only the root catch-all; with the "/api" base path it matches the
        // real route. The catch-all-only candidate yields — a literal still beats a catch-all.
        var orders = Endpoint("GET", "/api/orders");
        var fallback = Endpoint("GET", "/{*slug}");

        var result = LinkSingle(CallSite("GET", "/orders"), orders, fallback);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([orders], result.Endpoints);
        Assert.Null(result.AmbiguityReason);
    }

    [Fact]
    public void Linker_CatchAllUnderTheBasePath_DoesNotMakeACallCarryingThePrefixAmbiguous()
    {
        // "/api/orders" as-is binds the literal; "/api/api/orders" binds only the catch-all.
        var orders = Endpoint("GET", "/api/orders");
        var proxy = Endpoint("GET", "/api/{*rest}");

        var result = LinkSingle(CallSite("GET", "/api/orders"), orders, proxy);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([orders], result.Endpoints);
        Assert.Null(result.AmbiguityReason);
    }

    [Fact]
    public void Linker_OnlyACatchAllMatchesEitherWay_StaysPrefixAmbiguous()
    {
        // Nothing but the catch-all binds the path, as-is or prefixed: no reason to prefer either.
        var fallback = Endpoint("GET", "/{*slug}");

        var result = LinkSingle(CallSite("GET", "/sellers/acme"), fallback);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal([fallback], result.Endpoints);
        Assert.NotNull(result.AmbiguityReason);
    }

    [Fact]
    public void Linker_AbsoluteUrl_CatchAllOnlyAsAuthored_YieldsToTheStrippedPath()
    {
        // As authored, /api/orders binds only the root catch-all; with "/api" stripped it binds
        // the real /orders route (a backend that registers routes without the base path).
        var orders = Endpoint("GET", "/orders");
        var fallback = Endpoint("GET", "/{*slug}");

        var result = LinkSingle(CallSite("GET", "https://shop.example.com/api/orders"), orders, fallback);

        Assert.Equal([orders], result.Endpoints);
        Assert.True(result.ViaPrefixStripped);
        Assert.Null(result.AmbiguityReason);
    }

    [Theory]
    [InlineData("/products/123", true)]
    [InlineData("/products/12", false)]
    [InlineData("/products/{*}", true)]
    public void Linker_RegexWithEscapedBraces_LinksWhatTheRegexAccepts(string callTemplate, bool links)
    {
        var endpoint = Endpoint("GET", @"/api/products/{code:regex(^\d{{3}}$)}");

        var result = LinkSingle(CallSite("GET", callTemplate), endpoint);

        Assert.Equal(links ? CallSiteLinkOutcome.Unique : CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
    }

    [Theory]
    [InlineData("/sellers/{*}", true)]
    [InlineData("/sellers/acme", false)]
    [InlineData("/sellers/acme/books", false)]
    public void Linker_RegexRequiringASlash_BindsOneSegmentOnly(string callTemplate, bool links)
    {
        // A one-segment parameter never receives a '/': ASP.NET would not route either concrete
        // call there. A placeholder (an unknown value) still links.
        var endpoint = Endpoint("GET", "/api/sellers/{slug:regex(^[a-z]+/[a-z]+$)}");

        var result = LinkSingle(CallSite("GET", callTemplate), endpoint);

        Assert.Equal(links ? CallSiteLinkOutcome.Unique : CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
    }
}
