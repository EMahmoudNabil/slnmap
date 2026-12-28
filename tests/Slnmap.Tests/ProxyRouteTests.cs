using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A route the frontend serves itself and hands on to the backend: "/bff/orders" is no endpoint, and the code of the
/// call does not say that a catch-all handler makes "/api/orders" of it. `slnmap link --proxy "/bff=/api"` does.
/// </summary>
public sealed class ProxyRouteTests
{
    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode Call(string verb, string template) =>
        SymbolNode.Create(NodeKind.FrontendCallSite, template, $"{verb} src/x.ts:1:1", "x.ts", new SourceSpan(0, 1));

    private static CallSiteLinkResult Link(SymbolNode call, string[] proxies, params SymbolNode[] endpoints)
    {
        var graph = new CodeGraph();
        foreach (var node in endpoints.Append(call))
        {
            graph.AddNode(node);
        }

        return Assert.Single(CrossStackLinker.Link(graph, proxies: [.. proxies.Select(static p => ProxyRoute.TryParse(p)!)]));
    }

    [Theory]
    [InlineData("/bff/orders/{*}")]
    [InlineData("/BFF/orders/{*}")]
    [InlineData("/bff/orders/{*}?full={*}")]
    [InlineData("{*}/bff/orders/{*}")]
    [InlineData("https://shop.example/bff/orders/{*}")]
    public void ACallOfTheProxyRoute_IsTheEndpointItLeadsTo(string template)
    {
        var endpoint = Endpoint("GET", "/api/orders/{id}");

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, Link(Call("GET", template), [], endpoint).Outcome);

        var result = Link(Call("GET", template), ["/bff=/api"], endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
        Assert.Contains(" via proxy route /bff", result.InferredMarker, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherCalls_AreLinkedAsBefore()
    {
        var orders = Endpoint("GET", "/api/orders");

        var plain = Link(Call("GET", "/orders"), ["/bff=/api"], orders);
        Assert.Equal([orders], plain.Endpoints);
        Assert.Equal(string.Empty, plain.InferredMarker);

        // "/bffx" is another route, not the start of this one.
        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, Link(Call("GET", "/bffx/orders"), ["/bff=/api"], orders).Outcome);
    }

    [Fact]
    public void TheLongestRouteWins_AndTheBackendsRootIsARoute()
    {
        var admin = Endpoint("GET", "/admin-api/users");
        var health = Endpoint("GET", "/health");

        Assert.Equal([admin], Link(Call("GET", "/bff/admin/users"), ["/bff=/api", "/bff/admin=/admin-api"], admin, Endpoint("GET", "/api/admin/users")).Endpoints);
        Assert.Equal([health], Link(Call("GET", "/root/health"), ["/root=/"], health).Endpoints);
    }

    [Theory]
    [InlineData("/bff=/api", "/bff=/api")]
    [InlineData("bff/=api/", "/bff=/api")]
    [InlineData("/bff=", "/bff=")]
    [InlineData("/bff", null)]
    [InlineData("=/api", null)]
    [InlineData("/=/api", null)]
    [InlineData("/a=/b=/c", null)]
    [InlineData("C:/Program Files/Git/bff=/api", null)]
    [InlineData("/bff=C:\\Git\\api", null)]
    public void APairOfRoutes_IsReadWithOrWithoutItsSlashes(string text, string? expected) =>
        Assert.Equal(expected, ProxyRoute.TryParse(text)?.ToString());

    [Fact]
    public async Task TheTools_UseTheRoutesOfTheLastLink()
    {
        var graph = new CodeGraph();
        var endpoint = Endpoint("GET", "/api/orders");
        var call = Call("GET", "/bff/orders");
        graph.AddNode(endpoint);
        graph.AddNode(call);
        graph.AddEdge(new RelationshipEdge(call.Id, endpoint.Id, RelationshipKind.CallsEndpoint));
        await using var db = await TestGraph.CreateAsync(graph, (MetaKeys.LinkerProxyRoutes, ProxyRoute.ToStored([ProxyRoute.TryParse("/a=/b")!, ProxyRoute.TryParse("/bff=/api")!])));

        Assert.Contains("0 orphaned call sites", await db.Queries.FindOrphanCallsAsync(null), StringComparison.Ordinal);
        Assert.Contains("-> GET /api/orders via proxy route /bff", await db.Queries.ListFrontendCallSitesAsync(null, null), StringComparison.Ordinal);
        Assert.Contains("via proxy route /bff", await db.Queries.FindEndpointAsync("/api/orders", null), StringComparison.Ordinal);
    }
}
