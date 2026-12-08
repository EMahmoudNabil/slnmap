using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Every unresolved frontend call site is stored with its exact reason, but no tool listed
/// them. list_frontend_callsites now does — <c>unresolved: true</c> and/or <c>reason</c> — grouped
/// by reason with a count per reason in the header, paged; and the resolved listings point at it.
/// Nodes are built through <see cref="TsArtifactFacts.BuildNodes"/> so their fqn/name are exactly
/// what `analyze-ts` stores.
/// </summary>
public sealed class UnresolvedCallSitesToolTests : IAsyncLifetime
{
    private const string FrontendRoot = "C:/repo/web";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-unresolved-tool", Guid.NewGuid().ToString("N"));
    private readonly List<SqliteGraphStore> _stores = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static TsArtifactCallSite Unresolved(string verb, string reason, string file, int line, string detail, int column = 5) =>
        new(Kind: "UnresolvedCallSite", Verb: verb, Template: null, ResolutionTier: null, Category: reason, Reason: detail,
            File: file, Line: line, Column: column, SpanStart: line * 100 + column, SpanEnd: line * 100 + column + 20);

    private static TsArtifactCallSite Resolved(string verb, string template, string file, int line) =>
        new(Kind: "FrontendCallSite", Verb: verb, Template: template, ResolutionTier: "literal", Category: null, Reason: null,
            File: file, Line: line, Column: 3, SpanStart: line * 100, SpanEnd: line * 100 + 20);

    private async Task<SlnmapQueries> QueriesOverAsync(
        IReadOnlyList<TsArtifactCallSite> callSites,
        IReadOnlyDictionary<string, string>? extraMeta = null)
    {
        var artifact = new TsArtifact(2, "slnmap-ts", "0.3.1", new TsArtifactStats(0, 0, 0, null), callSites);
        var graph = TsArtifactFacts.MergeIntoGraph(new CodeGraph(), TsArtifactFacts.BuildNodes(artifact, FrontendRoot));

        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" };
        foreach (var (key, value) in extraMeta ?? new Dictionary<string, string>())
        {
            meta[key] = value;
        }

        Directory.CreateDirectory(_directory);
        var store = new SqliteGraphStore(Path.Combine(_directory, $"{Guid.NewGuid():N}.db"));
        _stores.Add(store);
        await store.SaveAsync(graph, [], meta);
        return new SlnmapQueries(store);
    }

    /// <summary>A real frontend's unresolved list in miniature: test mocks (unrecognized-callee), honest
    /// runtime-computed segments, a dynamic import.</summary>
    private static List<TsArtifactCallSite> Mixed() =>
    [
        Unresolved("GET", "unrecognized-callee", "src/__tests__/orders.test.tsx", 12, "receiver 'mockClient' does not resolve to a known HTTP client"),
        Unresolved("POST", "unrecognized-callee", "src/__tests__/orders.test.tsx", 30, "receiver 'mockClient' does not resolve to a known HTTP client"),
        Unresolved("GET", "unrecognized-callee", "e2e/orders.spec.ts", 8, "receiver 'request' does not resolve to a known HTTP client"),
        Unresolved("GET", "runtime-computed-segment", "src/api/warehouses.ts", 10, "URL is a parameter: 'path'"),
        Unresolved("DELETE", "runtime-computed-segment", "src/api/warehouses.ts", 2, "URL is a parameter: 'url'"),
        Unresolved("GET", "dynamic-import-or-indirection", "src/api/lazy.ts", 4, "receiver flows through a dynamic import/require: 'client.default'"),
    ];

    [Fact]
    public async Task Unresolved_HeaderCountsEveryReason_ListGroupedLargestFirst()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.Contains("6 unresolved call site(s)", result, StringComparison.Ordinal);
        Assert.Contains("By reason: unrecognized-callee 3, runtime-computed-segment 2, dynamic-import-or-indirection 1.", result, StringComparison.Ordinal);
        Assert.Contains("All 6:", result, StringComparison.Ordinal);
        int callee = result.IndexOf("  unrecognized-callee (3):", StringComparison.Ordinal);
        int runtime = result.IndexOf("  runtime-computed-segment (2):", StringComparison.Ordinal);
        int dynamicImport = result.IndexOf("  dynamic-import-or-indirection (1):", StringComparison.Ordinal);
        Assert.True(callee >= 0 && callee < runtime && runtime < dynamicImport, result);

        // Each line: verb, the portable file:line:column, then the extractor's own reason text.
        Assert.Contains("    GET src/__tests__/orders.test.tsx:12:5 — receiver 'mockClient' does not resolve to a known HTTP client", result, StringComparison.Ordinal);

        // Within a group: by file, then by line NUMERICALLY (2 before 10).
        int line2 = result.IndexOf("src/api/warehouses.ts:2:5", StringComparison.Ordinal);
        int line10 = result.IndexOf("src/api/warehouses.ts:10:5", StringComparison.Ordinal);
        Assert.True(line2 >= 0 && line2 < line10, result);
        Assert.False(ToolFailure.IsFailurePayload(result));
    }

    [Fact]
    public async Task Reason_ListsOnlyThatReason_ImpliesUnresolved_AndTheHeaderStillCountsAll()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: false, reason: "runtime-computed-segment");

        Assert.Contains("By reason: unrecognized-callee 3, runtime-computed-segment 2, dynamic-import-or-indirection 1.", result, StringComparison.Ordinal);
        Assert.Contains("2 with reason 'runtime-computed-segment':", result, StringComparison.Ordinal);
        Assert.Contains("src/api/warehouses.ts:10:5", result, StringComparison.Ordinal);
        Assert.DoesNotContain("orders.test.tsx", result, StringComparison.Ordinal);
        Assert.DoesNotContain("lazy.ts", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reason_IsMatchedCaseInsensitively()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, reason: "  Unrecognized-Callee ");

        Assert.Contains("3 with reason 'unrecognized-callee':", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownReason_IsAValidatedFailureNamingTheValidReasons()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, reason: "mocked");

        var payload = McpFailureShapeTests.AssertFailureShape(result, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("reason", payload.GetProperty("invalid_parameter").GetString());
        string message = payload.GetProperty("message").GetString()!;
        Assert.Contains("Unknown reason 'mocked'", message, StringComparison.Ordinal);
        Assert.Contains("runtime-computed-segment", message, StringComparison.Ordinal);
        Assert.Contains("string-concatenation", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnownReasonWithNoSites_IsAProseZero_NotAFailure()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, reason: "string-concatenation");

        Assert.Contains("0 with reason 'string-concatenation'.", result, StringComparison.Ordinal);
        Assert.False(ToolFailure.IsFailurePayload(result));
    }

    [Fact]
    public async Task ReasonOnlyInTheGraph_IsAccepted_SoANewerExtractorsReasonIsNeverUnlistable()
    {
        var sites = Mixed();
        sites.Add(Unresolved("GET", "tagged-template-literal", "src/api/tagged.ts", 3, "a tagged template"));
        var queries = await QueriesOverAsync(sites);

        string result = await queries.ListFrontendCallSitesAsync(null, null, reason: "tagged-template-literal");

        Assert.Contains("1 with reason 'tagged-template-literal':", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerbFilter_AppliesToUnresolvedCallSites()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync("delete", null, unresolved: true);

        Assert.Contains("1 with verb DELETE:", result, StringComparison.Ordinal);
        Assert.Contains("    DELETE src/api/warehouses.ts:2:5", result, StringComparison.Ordinal);
        Assert.DoesNotContain("    GET ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prefix_WithUnresolved_IsAValidatedFailure()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, "/orders", unresolved: true);

        var payload = McpFailureShapeTests.AssertFailureShape(result, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("prefix", payload.GetProperty("invalid_parameter").GetString());
    }

    private static List<TsArtifactCallSite> Many(int count) =>
        Enumerable.Range(1, count)
            .Select(i => Unresolved("GET", "runtime-computed-segment", $"src/api/m{i:D4}.ts", 1, $"URL is a parameter: 'path{i}'"))
            .ToList();

    [Fact]
    public async Task OverAPage_FirstPageSaysHowToGetTheNext()
    {
        var queries = await QueriesOverAsync(Many(60));

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.Contains("All 60 (showing 1-50 of 60):", result, StringComparison.Ordinal);
        Assert.Contains("src/api/m0001.ts", result, StringComparison.Ordinal);
        Assert.Contains("src/api/m0050.ts", result, StringComparison.Ordinal);
        Assert.DoesNotContain("src/api/m0051.ts", result, StringComparison.Ordinal);
        Assert.Contains("...10 more; pass offset=50 for the next page, or narrow with reason.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondPage_ListsTheRest_AndRepeatsTheGroupHeaderWithItsFullCount()
    {
        var queries = await QueriesOverAsync(Many(60));

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true, offset: 50);

        Assert.Contains("(showing 51-60 of 60):", result, StringComparison.Ordinal);
        Assert.Contains("  runtime-computed-segment (60):", result, StringComparison.Ordinal);
        Assert.DoesNotContain("src/api/m0050.ts", result, StringComparison.Ordinal);
        Assert.Contains("src/api/m0060.ts", result, StringComparison.Ordinal);
        Assert.DoesNotContain("more; pass offset", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffsetPastTheEnd_SaysSoAndNamesTheLastPage()
    {
        var queries = await QueriesOverAsync(Many(60));

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true, offset: 120);

        Assert.Contains("offset 120 is past the end: 60 call site(s) in total; the last page starts at offset 50.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("src/api/m", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeUnresolvedSet_StaysWithinTheToolOutputBudget()
    {
        // The same 12,000-char budget McpToolBudgetTests holds every other tool to.
        var sites = Enumerable.Range(1, 2000)
            .Select(i => Unresolved("GET", "unrecognized-callee", $"src/features/feature{i:D4}/__tests__/OrdersPage.test.tsx", i,
                "receiver 'mockApiClientForOrdersPage' does not resolve to a known HTTP client (an axios.create() instance)"))
            .ToList();
        var queries = await QueriesOverAsync(sites);

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.True(result.Length <= 12_000, $"output exceeded budget: {result.Length} chars");
        Assert.Contains("more; pass offset=50", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoUnresolvedSites_ButResolvedOnes_SaysEverythingResolved()
    {
        var queries = await QueriesOverAsync([Resolved("GET", "/orders", "src/api/orders.ts", 3)]);

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.Contains("0 unresolved call sites — all 1 frontend call site(s) analyze-ts found resolved to a URL.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoFrontendDataAtAll_PointsAtAnalyzeTs()
    {
        var queries = await QueriesOverAsync([]);

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.Contains("Run 'slnmap analyze-ts <frontend-root>' first.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvedListings_PointAtTheUnresolvedOnes()
    {
        var sites = Mixed();
        sites.Add(Resolved("GET", "/orders", "src/api/orders.ts", 3));
        var queries = await QueriesOverAsync(sites);

        const string pointer = "note: 6 more frontend call site(s) could not be resolved statically and are not listed here — list_frontend_callsites {\"unresolved\": true} lists them by reason.";
        Assert.Contains(pointer, await queries.ListFrontendCallSitesAsync(null, null), StringComparison.Ordinal);
        Assert.Contains(pointer, await queries.FindOrphanCallsAsync(null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyUnresolvedSites_TheResolvedListingsNoLongerSayAnalyzeTsNeverRan()
    {
        var queries = await QueriesOverAsync(Mixed());

        foreach (string result in new[] { await queries.ListFrontendCallSitesAsync(null, null), await queries.FindOrphanCallsAsync(null) })
        {
            Assert.DoesNotContain("Run 'slnmap analyze-ts", result, StringComparison.Ordinal);
            Assert.Contains("analyze-ts found 6, but could not work out any of their URLs statically", result, StringComparison.Ordinal);
            Assert.Contains("{\"unresolved\": true}", result, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheLastRunsExclusions_AreDisclosedBesideTheListing()
    {
        var sites = Mixed();
        sites.Add(Resolved("GET", "/orders", "src/api/orders.ts", 3));
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.FrontendExcludePatterns] = "**/__tests__/**\ne2e",
            [MetaKeys.FrontendExcludedFiles] = "4",
        };
        var queries = await QueriesOverAsync(sites, meta);

        const string note = "note: the last analyze-ts run left 4 file(s) matching --exclude out of the walk (**/__tests__/**, e2e) — call sites in them are not in the graph.";
        Assert.Contains(note, await queries.ListFrontendCallSitesAsync(null, null, unresolved: true), StringComparison.Ordinal);
        Assert.Contains(note, await queries.ListFrontendCallSitesAsync(null, null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoExclusions_NoExclusionNote()
    {
        var queries = await QueriesOverAsync(Mixed());

        string result = await queries.ListFrontendCallSitesAsync(null, null, unresolved: true);

        Assert.DoesNotContain("--exclude", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvedListing_IsPagedToo()
    {
        var sites = Enumerable.Range(1, 105).Select(i => Resolved("GET", $"/orders/{i}", $"src/api/r{i:D4}.ts", 1)).ToList();
        var queries = await QueriesOverAsync(sites);

        string first = await queries.ListFrontendCallSitesAsync(null, null);
        Assert.Contains("105 call site(s) (showing 1-100 of 105):", first, StringComparison.Ordinal);
        Assert.Contains("...5 more; pass offset=100 for the next page, or filter by verb or prefix.", first, StringComparison.Ordinal);

        string second = await queries.ListFrontendCallSitesAsync(null, null, offset: 100);
        Assert.Contains("105 call site(s) (showing 101-105 of 105):", second, StringComparison.Ordinal);
        Assert.Contains("src/api/r0105.ts", second, StringComparison.Ordinal);
        Assert.DoesNotContain("src/api/r0100.ts", second, StringComparison.Ordinal);

        string past = await queries.ListFrontendCallSitesAsync(null, null, offset: 500);
        Assert.Contains("offset 500 is past the end: 105 call site(s) in total; the last page starts at offset 100.", past, StringComparison.Ordinal);
    }
}
