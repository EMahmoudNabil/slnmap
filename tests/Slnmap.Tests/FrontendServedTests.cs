using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Some calls never leave the frontend: a Next.js route handler answers them, or a file in public/. They have no
/// endpoint and miss none. What is left is listed by who gets to it, a page first.
/// </summary>
public sealed class FrontendServedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-served", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string name, string file)
    {
        var node = SymbolNode.Create(kind, name, fqn, Path.Combine(_root, file.Replace('/', Path.DirectorySeparatorChar)), new SourceSpan(0, 1));
        graph.AddNode(node);
        return node;
    }

    private SymbolNode Call(CodeGraph graph, string verb, string file, int line, string url, SymbolNode? holder = null)
    {
        var call = Add(graph, NodeKind.FrontendCallSite, $"{verb} {file}:{line}:9", url, file);
        if (holder is not null)
        {
            graph.AddEdge(new RelationshipEdge(holder.Id, call.Id, RelationshipKind.Uses));
        }

        return call;
    }

    private SymbolNode Handler(CodeGraph graph, string file, string verb, NodeKind kind = NodeKind.FrontendFunction) =>
        Add(graph, kind, $"{file}#{verb}", verb, file);

    [Theory]
    [InlineData("src/app/api/session/route.ts", "GET", "/api/session", true)]
    [InlineData("src/app/api/session/route.ts", "GET", "/api/session?full=1", true)]
    [InlineData("src/app/api/sessions/[id]/route.ts", "GET", "/api/sessions/{*}", true)]
    [InlineData("src/app/(shop)/api/@modal/session/route.ts", "GET", "/api/session", true)] // neither is part of the address
    [InlineData("app/api/session/route.js", "GET", "/api/session", true)]
    [InlineData("src/app/api/session/route.ts", "GET", "{*}/api/session", true)] // behind a base address
    [InlineData("src/app/api/session/route.ts", "POST", "/api/session", false)] // another verb than the call's
    [InlineData("src/app/api/session/route.ts", "GET", "/session", false)] // goes to the API: its client adds /api
    [InlineData("src/app/api/session/route.ts", "GET", "https://other.example/api/session", false)]
    [InlineData("src/app/api/proxy/[...path]/route.ts", "GET", "/api/proxy/orders", false)] // hands on what it gets
    [InlineData("src/app/api/session/handler.ts", "GET", "/api/session", false)]
    [InlineData("other/src/app/api/session/route.ts", "GET", "/api/session", false)] // of another app
    public async Task ACallOfARouteHandler_IsAnsweredByTheFrontend(string file, string verb, string url, bool served)
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        Handler(graph, file, verb);
        Call(graph, "GET", "src/session.ts", 3, url);
        await using var db = await TestGraph.CreateAsync(graph);

        string orphans = await db.Queries.FindOrphanCallsAsync(null);
        string calls = await db.Queries.ListFrontendCallSitesAsync(null, null);

        Assert.Equal(!served, orphans.Contains("src/session.ts:3:9", StringComparison.Ordinal));
        Assert.Equal(served, orphans.Contains("1 more call is answered by the frontend itself (route.ts 1)", StringComparison.Ordinal));
        Assert.Equal(served, calls.Contains($"-> {file}#{verb}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public/files/import.csv", "/files/import.csv", true)]
    [InlineData("public/files/import.csv", "/files/import.csv?v=2", true)]
    [InlineData("public/files/import.csv", "/files/other.csv", false)]
    [InlineData("files/import.csv", "/files/import.csv", false)]
    [InlineData("public/files/import.csv", "/files/{*}", false)]
    [InlineData("secret.csv", "/../secret.csv", false)]
    public async Task ACallOfAFileInPublic_IsAnsweredByTheFrontend(string file, string url, bool served)
    {
        string path = Path.Combine(_root, "web", file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "a");
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        Call(graph, "GET", "web/src/orders/Import.tsx", 3, url);
        await using var db = await TestGraph.CreateAsync(graph);

        string orphans = await db.Queries.FindOrphanCallsAsync(null);

        Assert.Equal(!served, orphans.Contains("Import.tsx:3:9", StringComparison.Ordinal));
        Assert.Equal(served, orphans.Contains("1 more call is answered by the frontend itself (public/ 1)", StringComparison.Ordinal));
        Assert.Equal(served, (await db.Queries.ListFrontendCallSitesAsync(null, null)).Contains("-> public/files/import.csv", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Orphans_ThatAPageGetsTo_ComeFirst_AndTestsAreOneLine()
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        var page = Add(graph, NodeKind.FrontendComponent, "src/app/orders/page.tsx#Page", "Page", "src/app/orders/page.tsx");
        var cancel = Add(graph, NodeKind.FrontendFunction, "src/z/api.ts#cancelOrder", "cancelOrder", "src/z/api.ts");
        var create = Add(graph, NodeKind.FrontendFunction, "src/z/api.ts#createOrder", "createOrder", "src/z/api.ts");
        var icons = Add(graph, NodeKind.FrontendFunction, "src/z/api.ts#loadIcons", "loadIcons", "src/z/api.ts");
        var merge = Add(graph, NodeKind.FrontendFunction, "src/a/api.ts#mergeOrders", "mergeOrders", "src/a/api.ts");
        foreach (var used in new[] { cancel, create, icons })
        {
            graph.AddEdge(new RelationshipEdge(page.Id, used.Id, RelationshipKind.Uses));
        }

        Call(graph, "POST", "src/z/api.ts", 3, "/orders/{*}/cancel", cancel);
        Call(graph, "POST", "src/z/api.ts", 7, "/orders", create);
        Call(graph, "GET", "src/z/api.ts", 9, "{*}/icons/{*}", icons);
        Call(graph, "POST", "src/a/api.ts", 5, "/orders/merge", merge);
        Call(graph, "GET", "src/a/__tests__/a.test.ts", 1, "/things");
        Call(graph, "GET", "src/a/__tests__/a.test.ts", 2, "/things");
        Call(graph, "GET", "src/a/__tests__/b.test.ts", 1, "/things");
        await using var db = await TestGraph.CreateAsync(graph);

        string answer = (await db.Queries.FindOrphanCallsAsync(null)).ReplaceLineEndings("\n");

        Assert.StartsWith("""
            7 orphaned call site(s) (no-match 6, verb-mismatch 1):
              a page gets to them (2):
                POST src/z/api.ts:3:9 (/orders/{*}/cancel)
                  in cancelOrder; used by src/app/orders/page.tsx#Page; pages: src/app/orders/page.tsx
                POST src/z/api.ts:7:9 (/orders) — no POST registered; GET /api/orders exists
                  in createOrder; used by src/app/orders/page.tsx#Page; pages: src/app/orders/page.tsx
              the address starts with a value known only at run time, so it may be another server (1):
                GET src/z/api.ts:9:9 ({*}/icons/{*})
                  in loadIcons; used by src/app/orders/page.tsx#Page; pages: src/app/orders/page.tsx
              nothing uses them (1):
                POST src/a/api.ts:5:9 (/orders/merge) — nothing uses mergeOrders
              in tests: 3 call(s) in 2 file(s), not listed
            """.ReplaceLineEndings("\n"), answer, StringComparison.Ordinal);

        string mismatch = await db.Queries.FindOrphanCallsAsync("verb-mismatch");
        Assert.StartsWith("1 orphaned call site(s) (verb-mismatch 1):", mismatch, StringComparison.Ordinal);
        Assert.DoesNotContain("in tests", mismatch, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCheckGate_DoesNotTakeOneForAnOrphan()
    {
        var graph = new CodeGraph();
        Add(graph, NodeKind.Endpoint, "GET /api/orders", "/api/orders", "Orders.cs");
        Handler(graph, "src/app/api/session/route.ts", "GET", NodeKind.FrontendValue);
        Call(graph, "GET", "src/session.ts", 3, "/api/session");
        Call(graph, "GET", "src/session.ts", 9, "/api/other");

        var orphan = Assert.Single(Slnmap.Cli.CheckGate.Compute(graph, new Dictionary<string, string>(StringComparer.Ordinal), null).Orphans!);

        Assert.Equal("/api/other", orphan.Template);
    }
}
