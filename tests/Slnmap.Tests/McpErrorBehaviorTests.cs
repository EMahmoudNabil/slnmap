using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;
using Slnmap.Core.Provenance;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The failure-shape contract at the query layer, against the real analyzed fixture graph:
/// in-handler VALUE guards emit the canonical shape (they used to be prose-only — a failure
/// shaped exactly like a success), not-found stays a normal prose answer (no results is a valid
/// answer, not a malfunction), success payloads never parse as the failure shape, and every tool
/// description's example invocation actually executes cleanly — a description example can never
/// rot into a lie.
/// </summary>
public sealed class McpErrorBehaviorTests : IClassFixture<AnalyzedFixtureGraphStore>
{
    private readonly SlnmapQueries _queries;

    public McpErrorBehaviorTests(AnalyzedFixtureGraphStore fixture) => _queries = new SlnmapQueries(fixture.Store);

    [Fact]
    public async Task ValueGuards_EmitTheCanonicalShape()
    {
        var invalidKind = await _queries.FindSymbolAsync("Shape", "Widget");
        var kindPayload = McpFailureShapeTests.AssertFailureShape(invalidKind, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("kind", kindPayload.GetProperty("invalid_parameter").GetString());
        Assert.Contains("Unknown kind 'Widget'", kindPayload.GetProperty("message").GetString(), StringComparison.Ordinal);

        var invalidDirection = await _queries.GetDependenciesAsync("Fixture.Lib.Circle", "sideways", 1);
        var directionPayload = McpFailureShapeTests.AssertFailureShape(invalidDirection, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("direction", directionPayload.GetProperty("invalid_parameter").GetString());

        var invalidHierarchyDirection = await _queries.GetTypeHierarchyAsync("Fixture.Lib.ShapeBase", "diagonal", 3);
        McpFailureShapeTests.AssertFailureShape(invalidHierarchyDirection, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);

        var invalidVerb = await _queries.ListEndpointsAsync("FETCH", null);
        var verbPayload = McpFailureShapeTests.AssertFailureShape(invalidVerb, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("verb", verbPayload.GetProperty("invalid_parameter").GetString());

        var emptyQuery = await _queries.FindSymbolAsync("   ", null);
        var queryPayload = McpFailureShapeTests.AssertFailureShape(emptyQuery, ToolFailure.CodeMissingParameter, ToolFailure.HintFixCall);
        Assert.Equal("query", queryPayload.GetProperty("missing_parameter").GetString());

        var emptyRoute = await _queries.FindEndpointAsync("  ", null);
        var routePayload = McpFailureShapeTests.AssertFailureShape(emptyRoute, ToolFailure.CodeMissingParameter, ToolFailure.HintFixCall);
        Assert.Equal("route", routePayload.GetProperty("missing_parameter").GetString());
    }

    /// <summary>
    /// get_dependencies' bad-direction failure still listed ["fqn","direction","depth"]
    /// after the tool gained offset — a list written by hand next to the guard, not read from the
    /// schema the client was shown.
    /// </summary>
    [Fact]
    public async Task GetDependencies_InvalidDirection_ListsOffsetAmongTheValidParameters()
    {
        string failure = await _queries.GetDependenciesAsync("Fixture.Lib.Circle", "sideways", 1);

        var payload = McpFailureShapeTests.AssertFailureShape(failure, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal(["fqn", "direction", "depth", "offset"], ValidParameters(payload));
    }

    /// <summary>
    /// find_implementations and find_tests_for_symbol page like find_usages: offset is part of
    /// their advertised schema, so a call passing it validates and a failure lists it.
    /// </summary>
    [Theory]
    [InlineData("find_implementations")]
    [InlineData("find_tests_for_symbol")]
    public void PagedTools_AdvertiseOffset(string tool) =>
        Assert.Equal(["fqn", "offset"], McpFailureShapeTests.AdvertisedParameters(tool));

    /// <summary>Every in-handler value guard of every tool, each with an argument it rejects.</summary>
    public static TheoryData<string, string> ValueGuards() => new()
    {
        { "find_symbol", "empty query" },
        { "find_symbol", "unknown kind" },
        { "get_dependencies", "unknown direction" },
        { "get_type_hierarchy", "unknown direction" },
        { "list_endpoints", "unknown verb" },
        { "find_endpoint", "empty route" },
        { "find_endpoint", "unknown verb" },
        { "find_orphan_calls", "unknown category" },
        { "find_unused_symbols", "unknown kind" },
        { "find_unused_symbols", "unknown project" },
        { "get_di_registrations", "unknown project" },
        { "find_callers_of_external", "empty target" },
        { "find_callers_of_external", "unknown project" },
        { "get_attribute_usages", "empty attribute" },
    };

    [Theory]
    [MemberData(nameof(ValueGuards))]
    public async Task EveryValueGuard_ListsExactlyItsToolsAdvertisedParameters(string tool, string rejected)
    {
        string failure = await ((tool, rejected) switch
        {
            ("find_symbol", "empty query") => _queries.FindSymbolAsync("  ", null),
            ("find_symbol", _) => _queries.FindSymbolAsync("Shape", "Widget"),
            ("get_dependencies", _) => _queries.GetDependenciesAsync("Fixture.Lib.Circle", "sideways", 1),
            ("get_type_hierarchy", _) => _queries.GetTypeHierarchyAsync("Fixture.Lib.ShapeBase", "diagonal", 3),
            ("list_endpoints", _) => _queries.ListEndpointsAsync("FETCH", null),
            ("find_endpoint", "empty route") => _queries.FindEndpointAsync("  ", null),
            ("find_endpoint", _) => _queries.FindEndpointAsync("/api/sellers", "FETCH"),
            ("find_orphan_calls", _) => _queries.FindOrphanCallsAsync("lost"),
            ("find_unused_symbols", "unknown kind") => _queries.FindUnusedSymbolsAsync("all", "Widget"),
            ("find_unused_symbols", _) => _queries.FindUnusedSymbolsAsync("NoSuchProject", null),
            ("get_di_registrations", _) => _queries.GetDiRegistrationsAsync("NoSuchProject", null),
            ("find_callers_of_external", "empty target") => _queries.FindCallersOfExternalAsync("  ", "all"),
            ("find_callers_of_external", _) => _queries.FindCallersOfExternalAsync("System.Linq", "NoSuchProject"),
            ("get_attribute_usages", _) => _queries.GetAttributeUsagesAsync("  "),
            _ => throw new InvalidOperationException($"no dispatch for {tool} / {rejected}"),
        });

        Assert.True(ToolFailure.IsFailurePayload(failure), $"{tool} ({rejected}) did not fail: {failure}");
        var payload = JsonDocument.Parse(failure).RootElement;
        Assert.Equal(McpFailureShapeTests.AdvertisedParameters(tool), ValidParameters(payload));
    }

    private static string[] ValidParameters(JsonElement payload) =>
        payload.GetProperty("valid_parameters").EnumerateArray().Select(static p => p.GetString()!).ToArray();

    [Fact]
    public async Task NotFound_StaysAProseAnswer_NeverTheFailureShape()
    {
        // No results is a valid answer, not a failure — giving it the error shape would train
        // models to treat "0 usages" as a malfunction.
        foreach (string result in new[]
        {
            await _queries.FindSymbolAsync("Nonexistoid", null),
            await _queries.FindUsagesAsync("Fixture.Lib.Circle.Are()"),
            await _queries.ImpactAnalysisAsync("Fixture.Lib.Nothing"),
            await _queries.GetProjectDependenciesAsync("NoSuchProject"),
            await _queries.FindEndpointAsync("/nope/xyz", null),
        })
        {
            Assert.False(ToolFailure.IsFailurePayload(result), $"not-found came back failure-shaped: {result}");
        }
    }

    [Fact]
    public async Task SuccessResults_NeverParseAsTheFailureShape()
    {
        foreach (string result in new[]
        {
            await _queries.FindSymbolAsync("IShape", null),
            await _queries.FindUsagesAsync("Fixture.Lib.IShape.Area()"),
            await _queries.ImpactAnalysisAsync("Fixture.Lib.IShape.Area()"),
            await _queries.GetArchitectureOverviewAsync(),
            await _queries.ListEndpointsAsync(null, null),
            await _queries.FindEndpointAsync("/api/sellers/42", null),
        })
        {
            Assert.False(ToolFailure.IsFailurePayload(result), $"success came back failure-shaped: {result}");
        }
    }

    [Fact]
    public async Task EveryDescriptionExample_ExecutesCleanlyAgainstTheFixtureGraph()
    {
        foreach (var method in typeof(SlnmapTools).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
            if (attribute?.Name is null)
            {
                continue;
            }

            string description = method.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
            var args = McpFailureShapeTests.ParseExample(description);
            string result = await InvokeAsync(attribute.Name, args);

            Assert.False(string.IsNullOrWhiteSpace(result), $"{attribute.Name} example returned nothing");
            Assert.False(ToolFailure.IsFailurePayload(result), $"{attribute.Name} example failed: {result}");
        }
    }

    private Task<string> InvokeAsync(string tool, Dictionary<string, JsonElement> args)
    {
        string? Str(string name) => args.TryGetValue(name, out var v) ? v.GetString() : null;
        int Int(string name, int fallback) => args.TryGetValue(name, out var v) ? v.GetInt32() : fallback;

        return tool switch
        {
            "find_symbol" => _queries.FindSymbolAsync(Str("query")!, Str("kind")),
            "get_dependencies" => _queries.GetDependenciesAsync(Str("fqn")!, Str("direction") ?? "outgoing", Int("depth", 1)),
            "impact_analysis" => _queries.ImpactAnalysisAsync(Str("fqn")!),
            "get_architecture_overview" => _queries.GetArchitectureOverviewAsync(),
            "find_usages" => _queries.FindUsagesAsync(Str("fqn")!),
            "find_implementations" => _queries.FindImplementationsAsync(Str("fqn")!),
            "get_type_hierarchy" => _queries.GetTypeHierarchyAsync(Str("fqn")!, Str("direction") ?? "both", Int("depth", 5)),
            "find_tests_for_symbol" => _queries.FindTestsForSymbolAsync(Str("fqn")!),
            "get_project_dependencies" => _queries.GetProjectDependenciesAsync(Str("project") ?? "all"),
            "find_circular_dependencies" => _queries.FindCircularDependenciesAsync(Str("scope") ?? "project"),
            "get_symbol_source" => _queries.GetSymbolSourceAsync(Str("fqn")!, Int("context_lines", 5)),
            "list_endpoints" => _queries.ListEndpointsAsync(Str("verb"), Str("prefix")),
            "explain" => _queries.ExplainAsync(Str("target")!, code: true),
            "find_endpoint" => _queries.FindEndpointAsync(Str("route")!, Str("verb")),
            "find_orphan_calls" => _queries.FindOrphanCallsAsync(Str("category")),
            "list_frontend_callsites" => _queries.ListFrontendCallSitesAsync(Str("verb"), Str("prefix")),
            "find_unused_symbols" => _queries.FindUnusedSymbolsAsync(Str("scope") ?? "all", Str("kind")),
            "get_attribute_usages" => _queries.GetAttributeUsagesAsync(Str("attribute")!),
            "get_di_registrations" => _queries.GetDiRegistrationsAsync(Str("project") ?? "all", Str("type")),
            "find_callers_of_external" => _queries.FindCallersOfExternalAsync(Str("target")!, Str("project") ?? "all"),
            "changes" => _queries.ChangesAsync(new GitCommandReader(), Str("base")),
            _ => throw new InvalidOperationException($"example dispatch is missing tool '{tool}'"),
        };
    }
}
