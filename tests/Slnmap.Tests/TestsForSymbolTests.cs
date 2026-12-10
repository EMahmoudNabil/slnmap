using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

public sealed class TestsForSymbolTests
{
    [Fact]
    public async Task ReportsTestMemberReachingTheSymbol()
    {
        await using var graph = await TestGraph.CreateAsync(Build.ProductWithTests());

        string result = await graph.Queries.FindTestsForSymbolAsync("Foo.Bar.Do()");

        Assert.Contains("1 test member(s) across 1 test project(s)", result, StringComparison.Ordinal);
        Assert.Contains("FooTests.BarTests.Do_Works()", result, StringComparison.Ordinal);
        Assert.Contains("heuristic", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoTestProjects_SaysSoInsteadOfEmpty()
    {
        await using var graph = await TestGraph.CreateAsync(Build.WebAndCore()); // no project named *Test*

        string result = await graph.Queries.FindTestsForSymbolAsync("Core.B.N()");

        Assert.Contains("No test projects detected", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SymbolNoTestReaches_ReportsNoTestsFound()
    {
        await using var graph = await TestGraph.CreateAsync(Build.ProductWithTests());

        // The test method itself is reached by nothing in a test project.
        string result = await graph.Queries.FindTestsForSymbolAsync("FooTests.BarTests.Do_Works()");

        Assert.Contains("No tests found that reach", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownFqn_ReturnsNotFound()
    {
        await using var graph = await TestGraph.CreateAsync(Build.ProductWithTests());

        string result = await graph.Queries.FindTestsForSymbolAsync("Foo.Bar.Missing()");

        Assert.Contains("No symbol with FQN", result, StringComparison.Ordinal);
    }

    // ---- S-026 / S-027: nearest first, exact total, offset paging, tests only -------------------

    private const string AssignFqn = "Demo.Orders.OrderService.Assign(int, string)";

    /// <summary>
    /// 70 tests reach OrderService.Assign: one calls it directly and sorts LAST by name; 69 go
    /// through two helpers (3 hops). The test-class constructor also calls a helper, and the
    /// helpers themselves sit in the test project — none of them is a test.
    /// </summary>
    private static CodeGraph SeventyTests()
    {
        var graph = new CodeGraph();
        const string src = "C:/repo/Orders/";
        const string tests = "C:/repo/Orders.Tests/";
        var orders = Build.Node(NodeKind.Project, "Orders", src + "Orders.csproj");
        var ordersTests = Build.Node(NodeKind.Project, "Orders.Tests", tests + "Orders.Tests.csproj");
        var service = Build.Node(NodeKind.Class, "Demo.Orders.OrderService", src + "OrderService.cs");
        var assign = Build.Node(NodeKind.Method, AssignFqn, src + "OrderService.cs");
        var testClass = Build.Node(NodeKind.Class, "Demo.Orders.Tests.OrderServiceTests", tests + "OrderServiceTests.cs");
        var ctor = Build.Node(NodeKind.Constructor, "Demo.Orders.Tests.OrderServiceTests.OrderServiceTests()", tests + "OrderServiceTests.cs");
        var assignHelper = Build.Node(NodeKind.Method, "Demo.Orders.Tests.OrderServiceTests.AssignAsync(int, string)", tests + "OrderServiceTests.cs");
        var arrange = Build.Node(NodeKind.Method, "Demo.Orders.Tests.OrderServiceTests.ArrangeAsync()", tests + "OrderServiceTests.cs");
        var direct = Build.Node(NodeKind.Method, "Demo.Orders.Tests.OrderServiceTests.Zz_Assign_directly()", tests + "OrderServiceTests.cs");
        foreach (var node in new[] { orders, ordersTests, service, assign, testClass, ctor, assignHelper, arrange, direct })
        {
            graph.AddNode(node);
        }

        Build.Edge(graph, service, assign, RelationshipKind.Contains);
        Build.Edge(graph, testClass, ctor, RelationshipKind.Contains);
        Build.Edge(graph, testClass, assignHelper, RelationshipKind.Contains);
        Build.Edge(graph, testClass, arrange, RelationshipKind.Contains);
        Build.Edge(graph, testClass, direct, RelationshipKind.Contains);
        Build.Edge(graph, assignHelper, assign, RelationshipKind.Calls);
        Build.Edge(graph, arrange, assignHelper, RelationshipKind.Calls);
        Build.Edge(graph, ctor, assignHelper, RelationshipKind.Calls);
        Build.Edge(graph, direct, assign, RelationshipKind.Calls);
        Fact(graph, direct, "Xunit.FactAttribute");

        for (int i = 0; i < 69; i++)
        {
            var test = Build.Node(NodeKind.Method, $"Demo.Orders.Tests.OrderServiceTests.Aa_Case{i:D2}()", tests + "OrderServiceTests.cs", i + 10);
            graph.AddNode(test);
            Build.Edge(graph, testClass, test, RelationshipKind.Contains);
            Build.Edge(graph, test, arrange, RelationshipKind.Calls);
            Fact(graph, test, i % 2 == 0 ? "Xunit.FactAttribute" : "Xunit.TheoryAttribute");
        }

        return graph;
    }

    private static void Fact(CodeGraph graph, SymbolNode method, string attributeFqn) =>
        graph.AddAttributeUsage(new AttributeUsage(method.Id, attributeFqn, method.FilePath!, method.Span?.Start ?? 0));

    private static List<string> ResultLines(string output) =>
        output.Split('\n').Select(static l => l.TrimEnd('\r')).Where(static l => l.StartsWith("  [", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task OverCap_TheDirectTestLeadsTheFirstPage_WithTheExactTotal()
    {
        await using var graph = await TestGraph.CreateAsync(SeventyTests());

        string result = await graph.Queries.FindTestsForSymbolAsync(AssignFqn);

        Assert.StartsWith(
            $"Tests exercising Method {AssignFqn}: 70 test(s) across 1 test project(s), nearest first (showing 1-60 of 70):",
            result,
            StringComparison.Ordinal);
        Assert.Contains("By distance: 1 hop 1, 3 hops 69", result, StringComparison.Ordinal);
        var lines = ResultLines(result);
        Assert.Equal(60, lines.Count);
        Assert.StartsWith("  [1 hop] Demo.Orders.Tests.OrderServiceTests.Zz_Assign_directly()", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("  [3 hops] Demo.Orders.Tests.OrderServiceTests.Aa_Case00()", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("...10 more; pass offset=60 for the next page.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("60+", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpersAndTestClassConstructors_AreTheViaPath_NeverResults()
    {
        await using var graph = await TestGraph.CreateAsync(SeventyTests());

        string result = await graph.Queries.FindTestsForSymbolAsync(AssignFqn);

        var lines = ResultLines(result);
        Assert.DoesNotContain(lines, l => l.Contains("] Demo.Orders.Tests.OrderServiceTests.AssignAsync(", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("] Demo.Orders.Tests.OrderServiceTests.ArrangeAsync(", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("OrderServiceTests.OrderServiceTests()", StringComparison.Ordinal));
        Assert.EndsWith(" — via OrderServiceTests.ArrangeAsync() → OrderServiceTests.AssignAsync(int, string)", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("via", lines[0], StringComparison.Ordinal); // the direct test needs no path
    }

    [Fact]
    public async Task SecondPage_ListsTheRest_WithoutOverlap()
    {
        await using var graph = await TestGraph.CreateAsync(SeventyTests());

        string result = await graph.Queries.FindTestsForSymbolAsync(AssignFqn, offset: 60);

        Assert.Contains("70 test(s) across 1 test project(s), nearest first (showing 61-70 of 70):", result, StringComparison.Ordinal);
        var lines = ResultLines(result);
        Assert.Equal(10, lines.Count);
        Assert.Contains("Aa_Case59()", lines[0], StringComparison.Ordinal);
        Assert.Contains("Aa_Case68()", lines[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("Zz_Assign_directly", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffsetPastTheEnd_SaysSoAndNamesTheLastPage()
    {
        await using var graph = await TestGraph.CreateAsync(SeventyTests());

        string result = await graph.Queries.FindTestsForSymbolAsync(AssignFqn, offset: 200);

        Assert.Contains("offset 200 is past the end: 70 test(s) in total; the last page starts at offset 60.", result, StringComparison.Ordinal);
        Assert.Empty(ResultLines(result));
    }

    [Fact]
    public async Task NUnitMSTestAndUnresolvedAttributes_MarkTests_InAProjectOfAnyName()
    {
        var graph = new CodeGraph();
        const string specs = "C:/repo/Orders.Specs/";
        var project = Build.Node(NodeKind.Project, "Orders.Specs", specs + "Orders.Specs.csproj"); // no "Test" in the name
        var target = Build.Node(NodeKind.Method, "Demo.Orders.Pricing.Total()", "C:/repo/Orders/Pricing.cs");
        var helper = Build.Node(NodeKind.Method, "Demo.Orders.Specs.PricingSpecs.Given()", specs + "PricingSpecs.cs");
        graph.AddNode(project);
        graph.AddNode(target);
        graph.AddNode(helper);
        Build.Edge(graph, helper, target, RelationshipKind.Calls);
        string[] attributes =
        [
            "NUnit.Framework.TestCaseAttribute",
            "Microsoft.VisualStudio.TestTools.UnitTesting.DataTestMethodAttribute",
            "unresolved:Fact",
            "Demo.Testing.SkippableFactAttribute",
        ];
        for (int i = 0; i < attributes.Length; i++)
        {
            var test = Build.Node(NodeKind.Method, $"Demo.Orders.Specs.PricingSpecs.Case{i}()", specs + "PricingSpecs.cs", i + 1);
            graph.AddNode(test);
            Build.Edge(graph, test, target, RelationshipKind.Calls);
            Fact(graph, test, attributes[i]);
        }

        // [Obsolete] is not a test attribute; the helper stays out of the results.
        Fact(graph, helper, "System.ObsoleteAttribute");
        await using var stored = await TestGraph.CreateAsync(graph);

        string result = await stored.Queries.FindTestsForSymbolAsync("Demo.Orders.Pricing.Total()");

        Assert.Contains("4 test(s) across 1 test project(s)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("PricingSpecs.Given()", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Xunit.FactAttribute", true)]
    [InlineData("Xunit.TheoryAttribute", true)]
    [InlineData("NUnit.Framework.TestAttribute", true)]
    [InlineData("NUnit.Framework.TestCaseSourceAttribute", true)]
    [InlineData("Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute", true)]
    [InlineData("unresolved:TestMethod", true)]
    [InlineData("unresolved:Xunit.Theory", true)]
    [InlineData("Demo.Testing.RetryTheoryAttribute", true)]
    [InlineData("Xunit.InlineDataAttribute", false)]
    [InlineData("NUnit.Framework.TestFixtureAttribute", false)]
    [InlineData("Microsoft.VisualStudio.TestTools.UnitTesting.TestClassAttribute", false)]
    [InlineData("Microsoft.VisualStudio.TestTools.UnitTesting.TestInitializeAttribute", false)]
    [InlineData("System.ObsoleteAttribute", false)]
    [InlineData("Attribute", false)]
    public void IsTestAttribute_RecognisesTestMarkers_ByClassName(string attributeFqn, bool expected) =>
        Assert.Equal(expected, SlnmapQueries.IsTestAttribute(attributeFqn));

    [Theory]
    [InlineData("Demo.Orders.Tests.OrderBookTests.PlaceTwo()", "OrderBookTests.PlaceTwo()")]
    [InlineData("Demo.Orders.Repository<Demo.Orders.Order>.Get(Demo.Orders.OrderId)", "Repository<Demo.Orders.Order>.Get(Demo.Orders.OrderId)")]
    [InlineData("Demo.Orders.Tests.PlaceOrderValidatorTests._validator", "PlaceOrderValidatorTests._validator")]
    [InlineData("Program.Main", "Program.Main")]
    [InlineData("Main", "Main")]
    public void ShortMemberName_DropsTheNamespaceOnly(string fqn, string expected) =>
        Assert.Equal(expected, SlnmapQueries.ShortMemberName(fqn));
}
