using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A synthetic graph with more than the find_symbol page size of matches, plus a unique one, to
/// verify the count is reported honestly — always the exact total — and that the matches past the
/// first page are reachable through <c>offset</c>, the same paging as get_dependencies.
/// </summary>
public sealed class FindSymbolCapFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "slnmap-cap-tests", Guid.NewGuid().ToString("N"));

    public SqliteGraphStore Store { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Project, "P", "P"));
        for (int i = 0; i < 25; i++) // 25 > FindLimit (20)
        {
            graph.AddNode(SymbolNode.Create(
                NodeKind.Method, $"WidgetMethod{i:D2}", $"Ns.WidgetMethod{i:D2}()", "file.cs", new SourceSpan(0, 1)));
        }

        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Lonely", "Ns.Lonely", "file.cs", new SourceSpan(0, 1)));

        Store = new SqliteGraphStore(Path.Combine(_directory, "cap.db"));
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" };
        await Store.SaveAsync(graph, Array.Empty<FileRecord>(), meta);
    }

    public async Task DisposeAsync()
    {
        await Store.DisposeAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

public sealed class FindSymbolCapTests : IClassFixture<FindSymbolCapFixture>
{
    private readonly SlnmapQueries _queries;

    public FindSymbolCapTests(FindSymbolCapFixture fixture) => _queries = new SlnmapQueries(fixture.Store);

    [Fact]
    public async Task FindSymbol_OverCap_ReportsTheExactTotal_AndTheOffsetOfTheNextPage()
    {
        string result = await _queries.FindSymbolAsync("Widget", null); // 25 matches, page size is 20

        Assert.StartsWith("25 match(es) for 'Widget' (showing 1-20 of 25):", result, StringComparison.Ordinal);
        Assert.Contains("Ns.WidgetMethod00()", result, StringComparison.Ordinal);
        Assert.Contains("Ns.WidgetMethod19()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Ns.WidgetMethod20()", result, StringComparison.Ordinal);
        Assert.EndsWith("...5 more; pass offset=20 for the next page, or refine your query.", result, StringComparison.Ordinal);
        // Never a lower bound presented as the count.
        Assert.DoesNotContain("20+", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_SecondPage_ListsTheRest()
    {
        string result = await _queries.FindSymbolAsync("Widget", null, offset: 20);

        Assert.StartsWith("25 match(es) for 'Widget' (showing 21-25 of 25):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Ns.WidgetMethod19()", result, StringComparison.Ordinal);
        Assert.Contains("Ns.WidgetMethod20()", result, StringComparison.Ordinal);
        Assert.Contains("Ns.WidgetMethod24()", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_OffsetPastTheEnd_SaysSoAndNamesTheLastPage()
    {
        string result = await _queries.FindSymbolAsync("Widget", null, offset: 40);

        Assert.Contains("offset 40 is past the end: 25 match(es) in total; the last page starts at offset 20.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetMethod", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_NegativeOffset_IsTreatedAsZero()
    {
        string result = await _queries.FindSymbolAsync("Widget", null, offset: -3);

        Assert.StartsWith("25 match(es) for 'Widget' (showing 1-20 of 25):", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_UnderCap_ReportsExactCount_WithNoPagingNote()
    {
        string result = await _queries.FindSymbolAsync("Lonely", null); // exactly 1 match

        Assert.Equal("1 match(es) for 'Lonely':" + Environment.NewLine + "  [Class] Ns.Lonely — file.cs", result);
    }
}

/// <summary>
/// A kind-filtered find_symbol search is narrowed at the source (GetNodesByKindAsync, not a
/// post-hoc substring page), so it earns a bigger page (50) than an unfiltered one (20). 35
/// Namespace matches — between the two sizes — must all be shown; 55 must still be paged, at 50,
/// not 20, with the rest reachable through offset.
/// </summary>
public sealed class FindSymbolKindCapFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "slnmap-kind-cap-tests", Guid.NewGuid().ToString("N"));

    public SqliteGraphStore Store { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        for (int i = 0; i < 35; i++) // > unfiltered cap (20), < kind-filtered cap (50)
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Namespace, $"App.Area{i:D2}", $"App.Area{i:D2}"));
        }

        for (int i = 0; i < 55; i++) // > kind-filtered cap (50)
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Class, $"OverflowClass{i:D2}", $"App.OverflowClass{i:D2}", "file.cs", new SourceSpan(0, 1)));
        }

        Store = new SqliteGraphStore(Path.Combine(_directory, "kind-cap.db"));
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" };
        await Store.SaveAsync(graph, Array.Empty<FileRecord>(), meta);
    }

    public async Task DisposeAsync()
    {
        await Store.DisposeAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

public sealed class FindSymbolKindCapTests : IClassFixture<FindSymbolKindCapFixture>
{
    private readonly SlnmapQueries _queries;

    public FindSymbolKindCapTests(FindSymbolKindCapFixture fixture) => _queries = new SlnmapQueries(fixture.Store);

    [Fact]
    public async Task FindSymbol_KindFiltered_BetweenTheTwoCaps_ReportsExactCountNotCapped()
    {
        string result = await _queries.FindSymbolAsync("App.Area", "Namespace"); // 35 matches

        Assert.Contains("35 match(es) for 'App.Area':", result, StringComparison.Ordinal);
        Assert.DoesNotContain("refine your query", result, StringComparison.Ordinal);
        Assert.DoesNotContain("offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_KindFiltered_OverTheBiggerPage_PagesAt50NotAt20()
    {
        string result = await _queries.FindSymbolAsync("OverflowClass", "Class"); // 55 matches

        Assert.StartsWith("55 match(es) for 'OverflowClass' (showing 1-50 of 55):", result, StringComparison.Ordinal);
        Assert.Contains("App.OverflowClass49", result, StringComparison.Ordinal);
        Assert.DoesNotContain("App.OverflowClass50", result, StringComparison.Ordinal);
        Assert.Contains("...5 more; pass offset=50 for the next page", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_KindFiltered_SecondPage_ListsTheRest()
    {
        string result = await _queries.FindSymbolAsync("OverflowClass", "Class", offset: 50);

        Assert.StartsWith("55 match(es) for 'OverflowClass' (showing 51-55 of 55):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("App.OverflowClass49", result, StringComparison.Ordinal);
        Assert.Contains("App.OverflowClass50", result, StringComparison.Ordinal);
        Assert.Contains("App.OverflowClass54", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }
}
