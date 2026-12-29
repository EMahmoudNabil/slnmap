using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// find_usages prints the line of the reference, not the line its containing member (or
/// type) starts on. Fixture: FixtureLib/UsageLines.cs and UsageLinesLedgerPart.cs. Expected lines
/// are found by their text, never hard-coded.
/// </summary>
public sealed class FindUsagesLineTests : IClassFixture<AnalyzedFixtureGraphStore>
{
    private readonly SlnmapQueries _queries;

    public FindUsagesLineTests(AnalyzedFixtureGraphStore fixture) => _queries = new SlnmapQueries(fixture.Store);

    internal static string FixtureFile(string name) => Path.Combine(TestPaths.FixtureSolutionDirectory, "FixtureLib", name);

    /// <summary>1-based line of the first line of <paramref name="file"/> containing <paramref name="marker"/>.</summary>
    internal static int LineOf(string file, string marker)
    {
        string[] lines = File.ReadAllLines(file);
        int index = Array.FindIndex(lines, l => l.Contains(marker, StringComparison.Ordinal));
        Assert.True(index >= 0, $"marker '{marker}' not found in {file}");
        return index + 1;
    }

    private static string UsageLine(string result, string userFqn) =>
        Assert.Single(result.Split('\n'), l => l.Contains($"] {userFqn} —", StringComparison.Ordinal)).TrimEnd('\r');

    [Fact]
    public async Task MethodCall_ReportsTheCallLine_NotTheMethodsFirstLine()
    {
        string file = FixtureFile("UsageLines.cs");
        string result = await _queries.FindUsagesAsync("Fixture.Lib.UsageLines.IOrderTotals.Total(int)");

        string line = UsageLine(result, "Fixture.Lib.UsageLines.OrderSummaryHandler.Summarize(int)");
        Assert.EndsWith($"UsageLines.cs:{LineOf(file, "_totals.Total(orderId) * _scale")}", line, StringComparison.Ordinal);
        Assert.NotEqual(LineOf(file, "_totals.Total(orderId)"), LineOf(file, "public string Summarize(int orderId)"));
    }

    [Fact]
    public async Task FieldType_ReportsTheFieldLine_AndConstructorParameter_ReportsTheParameterLine()
    {
        string file = FixtureFile("UsageLines.cs");
        string result = await _queries.FindUsagesAsync("Fixture.Lib.UsageLines.IOrderTotals");

        // The field's type is a reference from the field (it was from the class until the
        // find_tests_for_symbol fix, S-028); it used to print the class's line.
        Assert.EndsWith(
            $"UsageLines.cs:{LineOf(file, "private readonly IOrderTotals _totals;")}",
            UsageLine(result, "Fixture.Lib.UsageLines.OrderSummaryHandler._totals"),
            StringComparison.Ordinal);

        // A constructor parameter used to print the constructor's first line.
        Assert.EndsWith(
            $"UsageLines.cs:{LineOf(file, "IOrderTotals totals)")}",
            UsageLine(result, "Fixture.Lib.UsageLines.OrderSummaryHandler.OrderSummaryHandler(int, Fixture.Lib.UsageLines.IOrderTotals)"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReferenceInAnotherPartOfAPartialType_ReportsThatPartsFileAndLine()
    {
        string part = FixtureFile("UsageLinesLedgerPart.cs");
        string result = await _queries.FindUsagesAsync("Fixture.Lib.UsageLines.IOrderTotals");

        Assert.EndsWith(
            $"UsageLinesLedgerPart.cs:{LineOf(part, "IOrderTotals? _ledgerTotals")}",
            UsageLine(result, "Fixture.Lib.UsageLines.OrderLedger._ledgerTotals"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task FluentChain_ReportsEveryReference_NotTheChainStart()
    {
        string file = FixtureFile("UsageLines.cs");
        string result = await _queries.FindUsagesAsync("Fixture.Lib.UsageLines.OrderQuery.Where(string)");

        Assert.EndsWith(
            $"UsageLines.cs:{LineOf(file, ".Where(\"open\")")},{LineOf(file, ".Where(\"open\")") + 1}",
            UsageLine(result, "Fixture.Lib.UsageLines.OrderQueries.Recent(Fixture.Lib.UsageLines.OrderQuery)"),
            StringComparison.Ordinal);
    }
}

/// <summary>
/// get_type_hierarchy "up" lists base types and interfaces declared outside the solution
/// as [external] lines; find_implementations accepts such a type's FQN. Fixture:
/// FixtureLib/ExternalBasesFixture.cs, plus FixtureWeb's Worker : BackgroundService.
/// </summary>
public sealed class ExternalBaseQueryTests : IClassFixture<AnalyzedFixtureGraphStore>
{
    private const string Behavior = "Fixture.Lib.ExternalBases.OrderValidationBehavior<TRequest, TResponse>";

    private readonly SlnmapQueries _queries;

    public ExternalBaseQueryTests(AnalyzedFixtureGraphStore fixture) => _queries = new SlnmapQueries(fixture.Store);

    [Fact]
    public async Task Up_TypeWithOnlyAnExternalInterface_ListsIt_InsteadOfReadingAsBaseless()
    {
        string result = await _queries.GetTypeHierarchyAsync(Behavior, "up", 5);

        // As the type uses it — over its own TRequest — not the definition IProgress<T>.
        Assert.Contains("\n  [external] System.IProgress<TRequest> — from ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("IProgress<T>", result, StringComparison.Ordinal);
        Assert.Contains("[external] = declared outside the solution", result, StringComparison.Ordinal);
        Assert.DoesNotContain("(no base types or interfaces)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("(no first-party base types", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_AConstructedFrameworkGeneric_IsShownAsUsed_AndFoundByDefinitionBareNameOrConstruction()
    {
        const string Constructed = "System.IComparable<Fixture.Lib.ExternalBases.OrderNumber>";
        string hierarchy = await _queries.GetTypeHierarchyAsync("Fixture.Lib.ExternalBases.OrderNumber", "up", 5);
        Assert.Contains($"\n  [external] {Constructed} — from ", hierarchy, StringComparison.Ordinal);
        Assert.DoesNotContain("IComparable<T>", hierarchy, StringComparison.Ordinal);

        string byDefinition = await _queries.FindImplementationsAsync("System.IComparable<T>");
        string byBareName = await _queries.FindImplementationsAsync("System.IComparable");
        string byConstruction = await _queries.FindImplementationsAsync(Constructed);

        Assert.Contains("implementation(s) of [external] System.IComparable<T>", byDefinition, StringComparison.Ordinal);
        Assert.Contains("[Class] Fixture.Lib.ExternalBases.OrderNumber —", byDefinition, StringComparison.Ordinal);
        Assert.Equal(byDefinition, byBareName);
        Assert.StartsWith($"1 implementation(s) of [external] {Constructed} (direct + derived):", byConstruction, StringComparison.Ordinal);
        Assert.Contains("[Class] Fixture.Lib.ExternalBases.OrderNumber —", byConstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_ExternalBasesOfAFirstPartyBase_AreListedUnderIt_BaseClassFirst()
    {
        string result = await _queries.GetTypeHierarchyAsync("Fixture.Lib.ExternalBases.OrderRejectedException", "up", 5);

        int baseLine = result.IndexOf("\n  OrderExceptionBase", StringComparison.Ordinal);
        int exception = result.IndexOf("\n    [external] System.Exception", StringComparison.Ordinal);
        int formattable = result.IndexOf("\n    [external] System.IFormattable", StringComparison.Ordinal);
        Assert.True(baseLine >= 0 && exception > baseLine && formattable > exception, result);
    }

    [Fact]
    public async Task Up_DepthCap_AppliesToExternalLinesToo()
    {
        string result = await _queries.GetTypeHierarchyAsync("Fixture.Lib.ExternalBases.OrderRejectedException", "up", 1);

        Assert.Contains("OrderExceptionBase", result, StringComparison.Ordinal);
        Assert.DoesNotContain("[external]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_FrameworkBaseClass_IsListed()
    {
        string result = await _queries.GetTypeHierarchyAsync("Fixture.Web.Di.Worker", "up", 5);

        Assert.Contains("[external] Microsoft.Extensions.Hosting.BackgroundService", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Down_NeverShowsExternalLines()
    {
        string result = await _queries.GetTypeHierarchyAsync("Fixture.Lib.ExternalBases.OrderExceptionBase", "down", 5);

        Assert.Contains("OrderRejectedException", result, StringComparison.Ordinal);
        Assert.DoesNotContain("[external]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindImplementations_OfAnExternalInterface_ListsTheSourceTypes()
    {
        string exact = await _queries.FindImplementationsAsync("System.IProgress<T>");
        string bare = await _queries.FindImplementationsAsync("System.IProgress");

        Assert.StartsWith("1 implementation(s) of [external] System.IProgress<T>", exact, StringComparison.Ordinal);
        Assert.Contains($"[Class] {Behavior} —", exact, StringComparison.Ordinal);
        Assert.Equal(exact, bare);
    }

    [Fact]
    public async Task FindImplementations_OfAnExternalBaseClass_IncludesDerivedSourceTypes()
    {
        string result = await _queries.FindImplementationsAsync("System.Exception");

        Assert.Contains("[Class] Fixture.Lib.ExternalBases.OrderExceptionBase —", result, StringComparison.Ordinal);
        Assert.Contains("[Class] Fixture.Lib.ExternalBases.OrderRejectedException —", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindImplementations_OfAnUnknownName_StillSaysNotFound()
    {
        string result = await _queries.FindImplementationsAsync("Acme.Nowhere.IMissing");

        Assert.StartsWith("No symbol with FQN 'Acme.Nowhere.IMissing'", result, StringComparison.Ordinal);
    }
}

/// <summary>What the analysis records for external bases and edge locations, read off the in-memory graph.</summary>
public sealed class EdgeLocationAndExternalBaseAnalysisTests : IClassFixture<AnalyzedFixtureSolution>
{
    private readonly AnalyzedFixtureSolution _fixture;

    public EdgeLocationAndExternalBaseAnalysisTests(AnalyzedFixtureSolution fixture) => _fixture = fixture;

    private CodeGraph Graph => _fixture.Graph;

    [Fact]
    public void ExternalBases_AreRecordedPerBaseListEntry_WithKindAndPosition()
    {
        string file = FindUsagesLineTests.FixtureFile("ExternalBasesFixture.cs");
        string text = File.ReadAllText(file);
        var exceptionBase = GraphAssert.Node(Graph, NodeKind.Class, "Fixture.Lib.ExternalBases.OrderExceptionBase");

        var recorded = Graph.ExternalBases.Where(b => b.TypeId == exceptionBase.Id).OrderBy(b => b.SpanStart).ToList();
        Assert.Equal(2, recorded.Count);
        Assert.Equal(("System.Exception", "System", ExternalBaseKinds.BaseClass), (recorded[0].BaseFqn, recorded[0].BaseNamespace, recorded[0].Kind));
        Assert.Equal(("System.IFormattable", ExternalBaseKinds.Interface), (recorded[1].BaseFqn, recorded[1].Kind));
        Assert.Equal(file, recorded[0].FilePath);
        Assert.Equal(text.IndexOf("Exception, IFormattable", StringComparison.Ordinal), recorded[0].SpanStart);
        Assert.False(string.IsNullOrEmpty(recorded[0].BaseAssembly));

        // A first-party base is an edge, never an external fact.
        var rejected = GraphAssert.Node(Graph, NodeKind.Class, "Fixture.Lib.ExternalBases.OrderRejectedException");
        Assert.DoesNotContain(Graph.ExternalBases, b => b.TypeId == rejected.Id);
        GraphAssert.Edge(Graph, rejected, exceptionBase, RelationshipKind.Inherits);
    }

    [Fact]
    public void ExternalBases_KeepTheDefinitionAsTheKey_AndTheConstructedFormOnlyWhenItDiffers()
    {
        var behavior = GraphAssert.Node(Graph, NodeKind.Class, "Fixture.Lib.ExternalBases.OrderValidationBehavior<TRequest, TResponse>");
        var progress = Assert.Single(Graph.ExternalBases, b => b.TypeId == behavior.Id);
        Assert.Equal("System.IProgress<T>", progress.BaseFqn);
        Assert.Equal("System.IProgress<TRequest>", progress.ConstructedFqn);

        var number = GraphAssert.Node(Graph, NodeKind.Class, "Fixture.Lib.ExternalBases.OrderNumber");
        var comparable = Assert.Single(Graph.ExternalBases, b => b.TypeId == number.Id);
        Assert.Equal("System.IComparable<T>", comparable.BaseFqn);
        Assert.Equal("System.IComparable<Fixture.Lib.ExternalBases.OrderNumber>", comparable.DisplayFqn);

        // A non-generic base reads the same either way, so nothing extra is stored.
        var exceptionBase = GraphAssert.Node(Graph, NodeKind.Class, "Fixture.Lib.ExternalBases.OrderExceptionBase");
        Assert.All(Graph.ExternalBases.Where(b => b.TypeId == exceptionBase.Id), static b => Assert.Null(b.ConstructedFqn));
    }

    [Fact]
    public void CallReferenceAndBaseListEdges_CarryALocation_ContainmentDoesNot()
    {
        Assert.All(Graph.Edges.Where(e => e.Kind is RelationshipKind.Contains), e => Assert.Null(e.Location));
        Assert.All(Graph.Edges.Where(e => e.Kind is RelationshipKind.Calls), e => Assert.NotNull(e.Location));
        Assert.All(Graph.Edges.Where(e => e.Kind is RelationshipKind.References), e => Assert.NotNull(e.Location));

        // Inherits/Implements carry the base-list entry that writes them (find_usages prints it).
        Assert.All(Graph.Edges.Where(e => e.Kind is RelationshipKind.Inherits or RelationshipKind.Implements), e => Assert.NotNull(e.Location));
    }
}

/// <summary>An incremental run refreshes a carried-over edge's location instead of keeping a stale offset.</summary>
public sealed class EdgeLocationIncrementalTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp cleaner will get it eventually.
        }
    }

    [Fact]
    public async Task EditingOnlyTheOtherPartOfAPartialType_MovesTheStoredLocation()
    {
        CopyDirectory(TestPaths.FixtureSolutionDirectory, _root);
        DotNet.Run("restore FixtureSolution.sln", _root);
        string solutionPath = Path.Combine(_root, "FixtureSolution.sln");
        string part = Path.Combine(_root, "FixtureLib", "UsageLinesLedgerPart.cs");
        var analyzer = new RoslynSolutionAnalyzer();
        var cold = await analyzer.AnalyzeAsync(solutionPath);

        // Lines inserted above the field shift its reference; nothing else in the solution
        // refers to what this part declares, so only this file is re-walked.
        string original = File.ReadAllText(part);
        string marker = "    private readonly IOrderTotals? _ledgerTotals";
        File.WriteAllText(part, original.Replace(marker, "    // moved\n    // down\n" + marker, StringComparison.Ordinal));
        var incremental = await analyzer.AnalyzeAsync(solutionPath, cold);

        Assert.True(incremental.Stats.DocumentsSkipped > 0, "expected an incremental run, not a full rebuild");
        // The field's declared type is the field's reference (S-028; it was the class's before).
        var ledger = GraphAssert.Node(incremental.Graph, NodeKind.Field, "Fixture.Lib.UsageLines.OrderLedger._ledgerTotals");
        var totals = GraphAssert.Node(incremental.Graph, NodeKind.Interface, "Fixture.Lib.UsageLines.IOrderTotals");
        var edge = Assert.Single(incremental.Graph.OutgoingEdges(ledger.Id, RelationshipKind.References), e => e.TargetId == totals.Id);
        int expected = File.ReadAllText(part).IndexOf("IOrderTotals? _ledgerTotals", StringComparison.Ordinal);
        Assert.Equal(new EdgeLocation(part, expected), edge.Location);

        // And the incremental graph's locations are a full run's.
        var full = await new RoslynSolutionAnalyzer().AnalyzeAsync(solutionPath);
        var fullEdge = Assert.Single(full.Graph.OutgoingEdges(ledger.Id, RelationshipKind.References), e => e.TargetId == totals.Id);
        Assert.Equal(fullEdge.Location, edge.Location);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (relative.StartsWith("bin", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("obj", StringComparison.OrdinalIgnoreCase)
                || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
