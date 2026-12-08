using Slnmap.Core.Graph;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// find_usages pages 50 at a time through an <c>offset</c> — the same paging as get_dependencies —
/// instead of "...and N more", which left usage 51 onwards unreachable on a widely used symbol.
/// </summary>
public sealed class FindUsagesPagingTests
{
    private const string HubFqn = "Fixture.Lib.Hub.Process()";
    private const string ContractFqn = "Fixture.Lib.IHub.Process()";

    /// <summary>
    /// IHub (with Process) &lt;- Hub (Implements, with its own Process). <paramref name="contractCallers"/>
    /// members call IHub.Process() (files A00.cs…), <paramref name="hubCallers"/> call Hub.Process()
    /// (files B00.cs…), so the file order is every contract caller, then every Hub caller.
    /// </summary>
    private static CodeGraph GraphWithCallers(int contractCallers, int hubCallers)
    {
        const string dir = "C:/repo/Lib/";
        var graph = new CodeGraph();
        var project = Build.Node(NodeKind.Project, "Lib", dir + "Lib.csproj");
        var ns = Build.Node(NodeKind.Namespace, "Fixture.Lib");
        var contract = Build.Node(NodeKind.Interface, "Fixture.Lib.IHub", dir + "IHub.cs");
        var contractProcess = Build.Node(NodeKind.Method, ContractFqn, dir + "IHub.cs", 1);
        var hubType = Build.Node(NodeKind.Class, "Fixture.Lib.Hub", dir + "Hub.cs");
        var hub = Build.Node(NodeKind.Method, HubFqn, dir + "Hub.cs", 1);
        foreach (var node in new[] { project, ns, contract, contractProcess, hubType, hub })
        {
            graph.AddNode(node);
        }

        Build.Edge(graph, project, ns, RelationshipKind.Contains);
        Build.Edge(graph, ns, contract, RelationshipKind.Contains);
        Build.Edge(graph, contract, contractProcess, RelationshipKind.Contains);
        Build.Edge(graph, ns, hubType, RelationshipKind.Contains);
        Build.Edge(graph, hubType, hub, RelationshipKind.Contains);
        Build.Edge(graph, hubType, contract, RelationshipKind.Implements);

        AddCallers(graph, ns, contractProcess, "A", contractCallers);
        AddCallers(graph, ns, hub, "B", hubCallers);
        return graph;
    }

    private static void AddCallers(CodeGraph graph, SymbolNode ns, SymbolNode callee, string prefix, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var caller = Build.Node(NodeKind.Method, $"Fixture.Lib.{prefix}{i:D2}.Run()", $"C:/repo/Lib/{prefix}{i:D2}.cs", 1);
            graph.AddNode(caller);
            Build.Edge(graph, ns, caller, RelationshipKind.Contains);
            Build.Edge(graph, caller, callee, RelationshipKind.Calls);
        }
    }

    [Fact]
    public async Task UnderTheCap_NoPagingNoteAtAll()
    {
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(0, 3));

        string result = await graph.Queries.FindUsagesAsync(HubFqn);

        Assert.StartsWith($"3 usage(s) of {HubFqn} (by containing member, up to 50):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("showing", result, StringComparison.Ordinal);
        Assert.DoesNotContain("offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OverTheCap_FirstPageSaysHowToGetTheNext()
    {
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(0, 60));

        string result = await graph.Queries.FindUsagesAsync(HubFqn);

        Assert.StartsWith($"60 usage(s) of {HubFqn} (by containing member, up to 50) (showing 1-50 of 60):", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.B00.Run()", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.B49.Run()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Fixture.Lib.B50.Run()", result, StringComparison.Ordinal);
        Assert.EndsWith("...10 more; pass offset=50 for the next page.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("...and", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OverTheCap_SecondPageListsTheRest()
    {
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(0, 60));

        string result = await graph.Queries.FindUsagesAsync(HubFqn, includeImplementations: false, offset: 50);

        Assert.StartsWith($"60 usage(s) of {HubFqn} (by containing member, up to 50) (showing 51-60 of 60):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Fixture.Lib.B49.Run()", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.B50.Run()", result, StringComparison.Ordinal);
        Assert.Contains("Fixture.Lib.B59.Run()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffsetPastTheEnd_SaysSoAndNamesTheLastPage()
    {
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(0, 60));

        string result = await graph.Queries.FindUsagesAsync(HubFqn, includeImplementations: false, offset: 120);

        Assert.Contains("offset 120 is past the end: 60 usage(s) in total; the last page starts at offset 50.", result, StringComparison.Ordinal);
        Assert.DoesNotContain(".Run()", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NegativeOffset_IsTreatedAsZero()
    {
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(0, 3));

        string result = await graph.Queries.FindUsagesAsync(HubFqn, includeImplementations: false, offset: -7);

        Assert.Contains("Fixture.Lib.B00.Run()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("past the end", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithImplementations_PagesTheCombinedList_EachUsageOnce_AndKeepsTheVia()
    {
        // 30 direct callers of IHub.Process() + 30 callers of the implementing Hub.Process().
        await using var graph = await TestGraph.CreateAsync(GraphWithCallers(30, 30));

        string first = await graph.Queries.FindUsagesAsync(ContractFqn, includeImplementations: true);
        string second = await graph.Queries.FindUsagesAsync(ContractFqn, includeImplementations: true, offset: 50);

        string header = $"60 usage(s) of {ContractFqn} (by containing member, up to 50; including 1 implementation(s): {HubFqn})";
        Assert.StartsWith(header + " (showing 1-50 of 60):", first, StringComparison.Ordinal);
        Assert.StartsWith(header + " (showing 51-60 of 60):", second, StringComparison.Ordinal);
        Assert.EndsWith("...10 more; pass offset=50 for the next page.", first, StringComparison.Ordinal);

        // Every usage exactly once across the two pages — none repeated, none skipped.
        var listed = UsageLines(first).Concat(UsageLines(second)).ToList();
        Assert.Equal(60, listed.Count);
        Assert.Equal(60, listed.Distinct(StringComparer.Ordinal).Count());

        // A usage found through the implementation says so on whichever page it lands.
        Assert.EndsWith($" via {HubFqn}", Line(first, "Fixture.Lib.B19.Run()"), StringComparison.Ordinal);
        Assert.EndsWith($" via {HubFqn}", Line(second, "Fixture.Lib.B29.Run()"), StringComparison.Ordinal);
        Assert.DoesNotContain(" via ", Line(first, "Fixture.Lib.A00.Run()"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryPage_PrintsTheReferenceLine_NotTheContainingMembersLine()
    {
        // Paging and the schema v3 edge location meet here: a usage on page two still prints the
        // line of its reference (7), never the line its member starts on (4).
        string dir = Path.Combine(Path.GetTempPath(), "slnmap-usage-pages", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var graph = GraphWithCallers(0, 0);
            var hub = graph.Nodes.Single(static n => n.Fqn == HubFqn);
            var callers = new List<string>();
            for (int i = 0; i < 55; i++)
            {
                string file = Path.Combine(dir, $"C{i:D2}.cs");
                string text = $"namespace Fixture.Lib;\npublic class C{i:D2}\n{{\n    public void Run()\n    {{\n        var hub = new Hub();\n        hub.Process();\n    }}\n}}\n";
                File.WriteAllText(file, text);
                var caller = Build.Node(NodeKind.Method, $"Fixture.Lib.C{i:D2}.Run()", file, text.IndexOf("public void Run", StringComparison.Ordinal));
                graph.AddNode(caller);
                graph.AddEdge(new RelationshipEdge(caller.Id, hub.Id, RelationshipKind.Calls)
                {
                    Location = new EdgeLocation(file, text.IndexOf("hub.Process", StringComparison.Ordinal)),
                });
                callers.Add(file);
            }

            await using var stored = await TestGraph.CreateAsync(graph);
            string first = await stored.Queries.FindUsagesAsync(HubFqn);
            string second = await stored.Queries.FindUsagesAsync(HubFqn, includeImplementations: false, offset: 50);

            Assert.StartsWith($"55 usage(s) of {HubFqn} (by containing member, up to 50) (showing 51-55 of 55):", second, StringComparison.Ordinal);
            Assert.EndsWith($"— {callers[0]}:7", Line(first, "Fixture.Lib.C00.Run()"), StringComparison.Ordinal);
            for (int i = 50; i < 55; i++)
            {
                Assert.EndsWith($"— {callers[i]}:7", Line(second, $"Fixture.Lib.C{i:D2}.Run()"), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static IEnumerable<string> UsageLines(string text) =>
        text.Split('\n').Select(static l => l.TrimEnd('\r')).Where(static l => l.StartsWith("  [", StringComparison.Ordinal));

    private static string Line(string text, string containing) =>
        Assert.Single(UsageLines(text), l => l.Contains(containing, StringComparison.Ordinal));
}
