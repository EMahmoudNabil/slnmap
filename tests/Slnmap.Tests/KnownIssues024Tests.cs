using System.Text.Json;
using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>What using 0.24.0 on a large private solution showed to be missing or misleading.</summary>
public sealed class KnownIssues024Tests
{
    private static SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string name, string file, string? flags = null)
    {
        var node = SymbolNode.Create(kind, name, fqn, file, new SourceSpan(0, 1), memberFlags: flags);
        graph.AddNode(node);
        return node;
    }

    // ---- a hole that holds a number --------------------------------------------------------------

    private static CallSiteLinkResult LinkCall(string template, int[]? numbers, params string[] endpoints)
    {
        var graph = new CodeGraph();
        foreach (string endpoint in endpoints)
        {
            Add(graph, NodeKind.Endpoint, endpoint, endpoint[(endpoint.IndexOf(' ', StringComparison.Ordinal) + 1)..], "Orders.cs");
        }

        Add(graph, NodeKind.FrontendCallSite, "GET src/x.ts:1:1", template, "x.ts", CallSiteIdentity.MemberFlagsOf(false, numbers));
        return Assert.Single(CrossStackLinker.Link(graph));
    }

    [Theory]
    [InlineData("/orders/{*}")]
    [InlineData("/api/orders/{*}")]
    [InlineData("{*}/orders/{*}", 1)]
    [InlineData("https://shop.example/api/orders/{*}")]
    public void ANumber_IsNotTheNameOfASiblingRoute(string template, int hole = 0)
    {
        string[] endpoints = ["GET /api/orders/{id}", "GET /api/orders/open", "GET /api/orders/summary"];

        // Without the type, any of the three can be meant: that is what a set edge says.
        Assert.Equal(3, LinkCall(template, null, endpoints).Endpoints.Count);

        var typed = LinkCall(template, [hole], endpoints);
        Assert.Equal(CallSiteLinkOutcome.Unique, typed.Outcome);
        Assert.Equal("GET /api/orders/{id}", Assert.Single(typed.Endpoints).Fqn);
    }

    [Fact]
    public void ANumber_StillFitsARouteThatIsANumber_AndOnlyItsOwnHoleIsRead()
    {
        Assert.Equal(2, LinkCall("/orders/{*}", [0], "GET /api/orders/{id}", "GET /api/orders/2026").Endpoints.Count);
        Assert.Equal(2, LinkCall("/{*}/{*}/lines", [1], "GET /api/orders/{id}/lines", "GET /api/carts/{id}/lines").Endpoints.Count);
        Assert.Equal("GET /orders/{id}", Assert.Single(LinkCall("https://shop.example/api/orders/{*}", [0], "GET /orders/{id}", "GET /orders/open").Endpoints).Fqn);
        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, LinkCall("/orders/{*}", [0], "GET /api/orders/open").Outcome);
    }

    [Fact]
    public void TheArtifactsNumberHoles_AreKept_NextToTheFactoryFlag()
    {
        var artifact = TsArtifactFacts.Parse("""
            {
              "schemaVersion": 2, "producer": "slnmap-ts", "producerVersion": "0.8.0",
              "callSites": [
                { "kind": "FrontendCallSite", "verb": "GET", "template": "/a/{*}/{*}", "resolutionTier": "template-param-holes", "numberHoles": [1], "fromFactory": true,
                  "file": "src/a.ts", "line": 1, "column": 1, "spanStart": 0, "spanEnd": 9 },
                { "kind": "FrontendCallSite", "verb": "GET", "template": "/b/{*}", "resolutionTier": "template-param-holes",
                  "file": "src/a.ts", "line": 2, "column": 1, "spanStart": 10, "spanEnd": 19 }
              ]
            }
            """);

        var nodes = TsArtifactFacts.BuildNodes(artifact, Path.GetTempPath());

        Assert.Equal("/a/{*}/{number:double}", CallSiteIdentity.PathOf(nodes[0]));
        Assert.True(CallSiteIdentity.IsFromFactory(nodes[0]));
        Assert.Equal("/b/{*}", CallSiteIdentity.PathOf(nodes[1]));
        Assert.Null(nodes[1].MemberFlags);
    }

    // ---- a layout is on every page of its folder --------------------------------------------------

    [Fact]
    public async Task ACallInALayout_IsOnEveryPageUnderIt()
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        var layout = Add(graph, NodeKind.FrontendComponent, "src/app/[lang]/layout.tsx#Layout", "Layout", "src/app/[lang]/layout.tsx");
        var inner = Add(graph, NodeKind.FrontendComponent, "src/app/[lang]/orders/layout.tsx#Layout", "Layout", "src/app/[lang]/orders/layout.tsx");
        var missing = Add(graph, NodeKind.FrontendComponent, "src/app/[lang]/[...missing]/page.tsx#Page", "Page", "src/app/[lang]/[...missing]/page.tsx");
        var login = Add(graph, NodeKind.FrontendComponent, "src/app/login/page.tsx#Page", "Page", "src/app/login/page.tsx");
        var providers = Add(graph, NodeKind.FrontendComponent, "src/Providers.tsx#Providers", "Providers", "src/Providers.tsx");
        var load = Add(graph, NodeKind.FrontendFunction, "src/session.ts#load", "load", "src/session.ts");
        var call = Add(graph, NodeKind.FrontendCallSite, "GET src/session.ts:3:9", "/session", "src/session.ts");
        foreach (var page in new[] { layout, inner, missing, login })
        {
            graph.AddEdge(new RelationshipEdge(page.Id, providers.Id, RelationshipKind.Renders));
        }

        graph.AddEdge(new RelationshipEdge(providers.Id, load.Id, RelationshipKind.Uses));
        graph.AddEdge(new RelationshipEdge(load.Id, call.Id, RelationshipKind.Uses));
        await using var db = await TestGraph.CreateAsync(graph);

        Assert.Contains(
            "in load; used by src/Providers.tsx#Providers; pages: src/app/[lang]/layout.tsx (every page under it), src/app/login/page.tsx",
            await db.Queries.FindOrphanCallsAsync(null), StringComparison.Ordinal);

        Assert.Contains("  src/app/[lang]/layout.tsx (every page under it)", await db.Queries.ImpactAnalysisAsync("src/session.ts#load"), StringComparison.Ordinal);
        string impact = await new SlnmapQueries(db.Store, AnswerStyle.WithCode).ImpactAnalysisAsync("src/session.ts#load");
        Assert.Contains("Route pages reached (4)", impact, StringComparison.Ordinal);
        Assert.Contains("  src/app/[lang]/layout.tsx (every page under it) > Providers", impact, StringComparison.Ordinal);
    }

    // ---- a route written out is that route ---------------------------------------------------------

    [Fact]
    public async Task Explain_OfARouteAsItIsWritten_IsNotAskedBackWithItsParameterSibling()
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders/open", "/api/orders/open", "Orders.cs");
        Add(graph, NodeKind.Endpoint, "GET /api/orders/{id}", "/api/orders/{id}", "Orders.cs");
        Add(graph, NodeKind.Endpoint, "DELETE /api/orders/{id}", "/api/orders/{id}", "Orders.cs");
        await using var db = await TestGraph.CreateAsync(graph);

        foreach (string asked in new[] { "GET /api/orders/open", "/api/orders/open", "/api/Orders/Open/" })
        {
            string answer = await db.Queries.ExplainAsync(asked);
            Assert.DoesNotContain("endpoints match", answer, StringComparison.Ordinal);
            Assert.Contains("GET /api/orders/open", answer, StringComparison.Ordinal);
        }

        // Two endpoints of one route are still a question.
        Assert.Contains("2 endpoints match '/api/orders/{id}'", await db.Queries.ExplainAsync("/api/orders/{id}"), StringComparison.Ordinal);
    }

    // ---- the name of the one thing a tool asks for --------------------------------------------------

    private static Dictionary<string, JsonElement> Arguments(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Theory]
    [InlineData("""{"symbol": "Order"}""", """{"fqn":"Order"}""")]
    [InlineData("""{"offset": 5, "name": "Order"}""", """{"offset":5,"fqn":"Order"}""")]
    [InlineData("""{"fqn": "Order", "symbol": "Cart"}""", """{"fqn":"Order","symbol":"Cart"}""")]
    [InlineData("""{"name": "Order", "symbol": "Cart"}""", """{"name":"Order","symbol":"Cart"}""")]
    [InlineData("""{"klass": "Order"}""", """{"klass":"Order"}""")]
    public void AnotherNameForTheSubject_IsTaken_WhenItCanOnlyMeanThat(string given, string expected)
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"fqn":{"type":"string"},"offset":{"type":"integer"}},"required":["fqn"]}""").RootElement;
        var arguments = Arguments(given);

        ToolCallValidator.AcceptSubjectNames(schema, arguments);

        Assert.Equal(expected, JsonSerializer.Serialize(arguments));
    }

    [Fact]
    public void AToolThatRequiresNothing_TakesNoOtherName()
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"project":{"type":"string"}}}""").RootElement;
        var arguments = Arguments("""{"name": "Shop"}""");

        ToolCallValidator.AcceptSubjectNames(schema, arguments);

        Assert.Equal(["name"], arguments.Keys);
        Assert.NotNull(ToolCallValidator.Validate(schema, arguments));
    }
}
