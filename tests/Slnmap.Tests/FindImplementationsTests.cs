using Slnmap.Core.Graph;
using Xunit;

namespace Slnmap.Tests;

public sealed class FindImplementationsTests
{
    [Fact]
    public async Task Interface_ListsImplementersAndDerivedTypes()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        string result = await graph.Queries.FindImplementationsAsync("Fixture.Lib.IShape");

        Assert.Contains("3 implementation(s)", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.ShapeBase", result, StringComparison.Ordinal);   // direct: Implements
        Assert.Contains("Fixture.Lib.Circle", result, StringComparison.Ordinal);      // transitive: Inherits
        Assert.Contains("Fixture.Lib.Square", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterfaceMember_ListsOverridingMembers()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        string result = await graph.Queries.FindImplementationsAsync("Fixture.Lib.IShape.Area()");

        Assert.Contains("Fixture.Lib.ShapeBase.Area()", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.Circle.Area()", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.Square.Area()", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeWithNoImplementers_ReportsZeroGracefully()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        string result = await graph.Queries.FindImplementationsAsync("Fixture.Lib.Circle");

        Assert.Contains("0 implementations", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownFqn_ReturnsSuggestions()
    {
        await using var graph = await TestGraph.CreateAsync(Build.Shapes());

        string result = await graph.Queries.FindImplementationsAsync("Fixture.Lib.IShap");

        Assert.Contains("No symbol with FQN", result, StringComparison.Ordinal);
    }

    /// <summary>
    /// 150 implementers of a source interface — more than one page (100). S-029: the answer used
    /// to stop at "100+ … refine" with no way to reach the rest.
    /// </summary>
    private static CodeGraph ManyImplementers(int count)
    {
        var g = new CodeGraph();
        var project = Build.Node(NodeKind.Project, "Big", "C:/repo/Big/Big.csproj");
        var ns = Build.Node(NodeKind.Namespace, "Big");
        var iface = Build.Node(NodeKind.Interface, "Big.IThing", "C:/repo/Big/IThing.cs");
        g.AddNode(project);
        g.AddNode(ns);
        g.AddNode(iface);
        Build.Edge(g, project, ns, RelationshipKind.Contains);
        Build.Edge(g, ns, iface, RelationshipKind.Contains);
        for (int i = 0; i < count; i++)
        {
            var impl = Build.Node(NodeKind.Class, $"Big.Impl{i:D3}", "C:/repo/Big/Impl.cs", i);
            g.AddNode(impl);
            Build.Edge(g, ns, impl, RelationshipKind.Contains);
            Build.Edge(g, impl, iface, RelationshipKind.Implements);
        }

        return g;
    }

    [Fact]
    public async Task OverCap_ReportsTheExactTotal_AndTheOffsetOfTheNextPage()
    {
        await using var graph = await TestGraph.CreateAsync(ManyImplementers(150));

        string result = await graph.Queries.FindImplementationsAsync("Big.IThing");

        Assert.StartsWith("150 implementation(s) of Interface Big.IThing (direct + derived) (showing 1-100 of 150):", result, StringComparison.Ordinal);
        Assert.Contains("Big.Impl000", result, StringComparison.Ordinal);
        Assert.Contains("Big.Impl099", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Big.Impl100", result, StringComparison.Ordinal);
        Assert.EndsWith("...50 more; pass offset=100 for the next page.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("100+", result, StringComparison.Ordinal);
        Assert.DoesNotContain("refine", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondPage_ListsTheRest_WithoutOverlap()
    {
        await using var graph = await TestGraph.CreateAsync(ManyImplementers(150));

        string result = await graph.Queries.FindImplementationsAsync("Big.IThing", offset: 100);

        Assert.StartsWith("150 implementation(s) of Interface Big.IThing (direct + derived) (showing 101-150 of 150):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Big.Impl099", result, StringComparison.Ordinal);
        Assert.Contains("Big.Impl100", result, StringComparison.Ordinal);
        Assert.Contains("Big.Impl149", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffsetPastTheEnd_SaysSoAndNamesTheLastPage()
    {
        await using var graph = await TestGraph.CreateAsync(ManyImplementers(150));

        string result = await graph.Queries.FindImplementationsAsync("Big.IThing", offset: 400);

        Assert.StartsWith("150 implementation(s) of Interface Big.IThing (direct + derived):", result, StringComparison.Ordinal);
        Assert.Contains("offset 400 is past the end: 150 implementation(s) in total; the last page starts at offset 100.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Big.Impl", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnderCap_HasNoPagingNote()
    {
        await using var graph = await TestGraph.CreateAsync(ManyImplementers(3));

        string result = await graph.Queries.FindImplementationsAsync("Big.IThing", offset: -5);

        Assert.StartsWith("3 implementation(s) of Interface Big.IThing (direct + derived):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("showing", result, StringComparison.Ordinal);
        Assert.DoesNotContain("pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExternalBase_OverCap_PagesToo()
    {
        // 230 source types implementing a package interface — the shape of a large codebase's
        // request handlers, all naming one external IRequestHandler in their base list.
        var g = new CodeGraph();
        var project = Build.Node(NodeKind.Project, "Orders", "C:/repo/Orders/Orders.csproj");
        g.AddNode(project);
        for (int i = 0; i < 230; i++)
        {
            var handler = Build.Node(NodeKind.Class, $"Demo.Orders.Handler{i:D3}", "C:/repo/Orders/Handlers.cs", i);
            g.AddNode(handler);
            g.AddExternalBase(new ExternalBase(
                handler.Id, "Acme.Messaging.IRequestHandler", "Acme.Messaging", "Acme.Messaging", ExternalBaseKinds.Interface, "C:/repo/Orders/Handlers.cs", i));
        }

        await using var graph = await TestGraph.CreateAsync(g);

        string first = await graph.Queries.FindImplementationsAsync("Acme.Messaging.IRequestHandler");
        string last = await graph.Queries.FindImplementationsAsync("Acme.Messaging.IRequestHandler", offset: 200);

        Assert.StartsWith("230 implementation(s) of [external] Acme.Messaging.IRequestHandler (direct + derived) (showing 1-100 of 230):", first, StringComparison.Ordinal);
        Assert.EndsWith("...130 more; pass offset=100 for the next page.", first, StringComparison.Ordinal);
        Assert.StartsWith("230 implementation(s) of [external] Acme.Messaging.IRequestHandler (direct + derived) (showing 201-230 of 230):", last, StringComparison.Ordinal);
        Assert.Contains("Demo.Orders.Handler229", last, StringComparison.Ordinal);
        Assert.DoesNotContain("Demo.Orders.Handler199", last, StringComparison.Ordinal);
    }
}
