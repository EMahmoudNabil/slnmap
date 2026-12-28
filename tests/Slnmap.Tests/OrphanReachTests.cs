using Slnmap.Core.Graph;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A call without an endpoint is a failure a user meets when a page gets to it, and dead code when nothing does.
/// find_orphan_calls says which, so that a list of both can be worked through.
/// </summary>
public sealed class OrphanReachTests
{
    private static SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string name, string file)
    {
        var node = SymbolNode.Create(kind, name, fqn, file, new SourceSpan(0, 1));
        graph.AddNode(node);
        return node;
    }

    [Fact]
    public async Task EachOrphan_SaysWhichPageGetsToIt_OrThatNothingDoes()
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        var page = Add(graph, NodeKind.FrontendComponent, "src/app/orders/page.tsx#Page", "Page", "src/app/orders/page.tsx");
        var dialog = Add(graph, NodeKind.FrontendComponent, "src/orders/Dialog.tsx#Dialog", "Dialog", "src/orders/Dialog.tsx");
        var cancel = Add(graph, NodeKind.FrontendFunction, "src/orders/api.ts#orderApi.cancel", "cancel", "src/orders/api.ts");
        var merge = Add(graph, NodeKind.FrontendFunction, "src/orders/api.ts#orderApi.merge", "merge", "src/orders/api.ts");
        var cancelCall = Add(graph, NodeKind.FrontendCallSite, "POST src/orders/api.ts:3:9", "/orders/{*}/cancel", "src/orders/api.ts");
        var mergeCall = Add(graph, NodeKind.FrontendCallSite, "POST src/orders/api.ts:7:9", "/orders/merge", "src/orders/api.ts");
        graph.AddEdge(new RelationshipEdge(page.Id, dialog.Id, RelationshipKind.Renders));
        graph.AddEdge(new RelationshipEdge(dialog.Id, cancel.Id, RelationshipKind.Uses));
        graph.AddEdge(new RelationshipEdge(cancel.Id, cancelCall.Id, RelationshipKind.Uses));
        graph.AddEdge(new RelationshipEdge(merge.Id, mergeCall.Id, RelationshipKind.Uses));
        var handler = Add(graph, NodeKind.FrontendFunction, "src/app/api/icons/route.ts#GET", "GET", "src/app/api/icons/route.ts");
        var handlerCall = Add(graph, NodeKind.FrontendCallSite, "GET src/app/api/icons/route.ts:2:9", "/icons", "src/app/api/icons/route.ts");
        graph.AddEdge(new RelationshipEdge(handler.Id, handlerCall.Id, RelationshipKind.Uses));
        await using var db = await TestGraph.CreateAsync(graph);

        string[] rows = (await db.Queries.FindOrphanCallsAsync(null)).Split('\n').Select(static l => l.TrimEnd()).ToArray();

        int cancelRow = Array.IndexOf(rows, "    POST src/orders/api.ts:3:9 (/orders/{*}/cancel)");
        Assert.Equal("      in orderApi.cancel; used by src/orders/Dialog.tsx#Dialog; pages: src/app/orders/page.tsx", rows[cancelRow + 1]);
        int mergeRow = Array.IndexOf(rows, "    POST src/orders/api.ts:7:9 (/orders/merge)");
        Assert.Equal("      nothing uses orderApi.merge", rows[mergeRow + 1]);
        int handlerRow = Array.IndexOf(rows, "    GET src/app/api/icons/route.ts:2:9 (/icons)");
        Assert.EndsWith("a route handler: the framework calls it", rows[handlerRow + 1], StringComparison.Ordinal);
    }
}
