using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// list_endpoints stopped at 100 rows with "...and N more — filter by prefix or verb": endpoint 101
/// onwards was unreachable when no filter narrowed the list enough. It now pages like find_usages
/// and find_symbol: an <c>offset</c> parameter, the exact total, "showing X-Y of N", and the offset
/// of the next page.
/// </summary>
public sealed class ListEndpointsPagingTests : IAsyncLifetime
{
    private const int Orders = 230;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-list-endpoints-paging", Guid.NewGuid().ToString("N"));
    private SqliteGraphStore _store = null!;

    private SlnmapQueries Queries => new(_store);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var graph = new CodeGraph();
        for (int i = 0; i < Orders; i++)
        {
            // Zero-padded so the ordinal order is the numeric order.
            string template = $"/api/orders/r{i:D3}";
            graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, template, $"GET {template}", "OrderEndpoints.cs", new SourceSpan(i, i + 1)));
        }

        graph.AddNode(SymbolNode.Create(NodeKind.Endpoint, "/api/customers", "POST /api/customers", "CustomerEndpoints.cs", new SourceSpan(0, 1)));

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
    public async Task FirstPage_HasTheExactTotal_AndNamesTheNextOffset()
    {
        string result = await Queries.ListEndpointsAsync(null, "/api/orders");

        Assert.Contains($"{Orders} endpoint(s) under '/api/orders' (showing 1-100 of {Orders}):", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/r000", result, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/r099", result, StringComparison.Ordinal);
        Assert.DoesNotContain("GET /api/orders/r100", result, StringComparison.Ordinal);
        Assert.Contains("...130 more; pass offset=100 for the next page", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MiddleAndLastPages_DoNotOverlapOrSkip()
    {
        string middle = await Queries.ListEndpointsAsync(null, "/api/orders", offset: 100);
        Assert.Contains($"(showing 101-200 of {Orders})", middle, StringComparison.Ordinal);
        Assert.DoesNotContain("GET /api/orders/r099 ", middle, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/r100", middle, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/r199", middle, StringComparison.Ordinal);
        Assert.Contains("pass offset=200", middle, StringComparison.Ordinal);

        string last = await Queries.ListEndpointsAsync(null, "/api/orders", offset: 200);
        Assert.Contains($"(showing 201-{Orders} of {Orders})", last, StringComparison.Ordinal);
        Assert.Contains("GET /api/orders/r229", last, StringComparison.Ordinal);
        Assert.DoesNotContain("pass offset=", last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffsetPastTheEnd_NamesTheLastPage()
    {
        string result = await Queries.ListEndpointsAsync("GET", null, offset: 500);

        Assert.Contains($"offset 500 is past the end: {Orders} endpoint(s) in total; the last page starts at offset 200.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SinglePage_HasNoPagingNote()
    {
        string result = await Queries.ListEndpointsAsync("POST", null);

        Assert.Contains("1 endpoint(s) with verb POST:", result, StringComparison.Ordinal);
        Assert.DoesNotContain("showing", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NegativeOffset_IsTreatedAsZero()
    {
        string result = await Queries.ListEndpointsAsync(null, "/api/orders", offset: -5);

        Assert.Contains($"(showing 1-100 of {Orders})", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolSchema_AdvertisesOffset()
    {
        Assert.Contains("offset", ToolParameters.Of(nameof(SlnmapTools.ListEndpoints)));
    }
}
