using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// find_usages sees references written in a type's header — its base list (the base itself, and
/// type arguments inside it), a primary constructor's parameter list, type-parameter constraints —
/// and in a delegate's signature, each at the line it is written on. Such a position has no
/// enclosing member, and the semantic model answers with what contains the type, so these
/// references used to be dropped (or, in a nested type, pinned on the outer type). Fixture:
/// FixtureLib/OrderingUsages.cs; lines are found by their text, never hard-coded.
/// </summary>
public sealed class TypeHeaderUsageTests : IClassFixture<AnalyzedFixtureGraphStore>
{
    private const string Ns = "Fixture.Lib.Ordering";

    private readonly SlnmapQueries _queries;

    public TypeHeaderUsageTests(AnalyzedFixtureGraphStore fixture) => _queries = new SlnmapQueries(fixture.Store);

    private static string File => FindUsagesLineTests.FixtureFile("OrderingUsages.cs");

    private static int LineOf(string marker) => FindUsagesLineTests.LineOf(File, marker);

    /// <summary>Asserts the row for "[Kind] Fqn" (given as "Kind Fqn") ends at the line holding <paramref name="marker"/>.</summary>
    private static void AssertRowAt(string result, string user, string marker, string suffix = "")
    {
        int space = user.IndexOf(' ', StringComparison.Ordinal);
        string prefix = $"[{user[..space]}] {user[(space + 1)..]} —";
        string row = Assert.Single(
            result.Split('\n').Select(static l => l.TrimEnd('\r')),
            l => l.Contains(prefix, StringComparison.Ordinal));
        Assert.EndsWith($"OrderingUsages.cs:{LineOf(marker)}{suffix}", row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeArgumentOfABase_IsAUsage_OfTheDerivedType_AtTheBaseListLine()
    {
        string dto = await _queries.FindUsagesAsync($"{Ns}.PlaceOrderResultDto");
        AssertRowAt(dto, $"Record {Ns}.PlaceOrderCommand", ": IRequest<PlaceOrderResultDto>;");
        AssertRowAt(dto, $"Class {Ns}.PlaceOrderHandler", ": IRequestHandler<PlaceOrderCommand, PlaceOrderResultDto>");

        string command = await _queries.FindUsagesAsync($"{Ns}.PlaceOrderCommand");
        AssertRowAt(command, $"Class {Ns}.PlaceOrderValidator", ": AbstractValidator<PlaceOrderCommand>");
        AssertRowAt(command, $"Class {Ns}.PlaceOrderHandler", ": IRequestHandler<PlaceOrderCommand, PlaceOrderResultDto>");

        string order = await _queries.FindUsagesAsync($"{Ns}.Order");
        AssertRowAt(order, $"Class {Ns}.OrderConfiguration", ": IEntityTypeConfiguration<Order>");

        // Nested one level down, inside a framework base (IComparer<IReadOnlyList<Order>>).
        AssertRowAt(order, $"Class {Ns}.OrderBatchComparer", ": IComparer<IReadOnlyList<Order>>");
    }

    [Fact]
    public async Task DirectBase_IsAUsage_TaggedImplementsOrInherits_AtTheBaseListLine()
    {
        string contract = await _queries.FindUsagesAsync($"{Ns}.IAppDbContext");
        AssertRowAt(contract, $"Class {Ns}.AppDbContext", ": DbContext, IAppDbContext", " [implements]");

        string baseClass = await _queries.FindUsagesAsync($"{Ns}.DbContext");
        AssertRowAt(baseClass, $"Class {Ns}.AppDbContext", ": DbContext, IAppDbContext", " [inherits]");
        AssertRowAt(baseClass, $"Class {Ns}.ReportingDbContext", ": Fixture.Lib.Ordering.DbContext", " [inherits]");
    }

    [Fact]
    public async Task TypeParameterConstraint_IsAUsage_AtTheWhereLine()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.IRequest<TResponse>");

        AssertRowAt(result, $"Interface {Ns}.IRequestHandler<TRequest, TResponse>", "where TRequest : IRequest<TResponse>");
        AssertRowAt(result, $"Record {Ns}.PlaceOrderCommand", ": IRequest<PlaceOrderResultDto>;", " [implements]");
    }

    [Fact]
    public async Task DelegateSignature_IsAUsage_OfTheDelegate()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.PlaceOrderResultDto");

        AssertRowAt(result, $"Delegate {Ns}.OrderPlacedCallback", "PlaceOrderResultDto result);");
    }

    [Fact]
    public async Task PrimaryConstructorParameter_IsAUsage_OfTheType_AtTheParameterLine()
    {
        string contract = await _queries.FindUsagesAsync($"{Ns}.IAppDbContext");
        AssertRowAt(contract, $"Class {Ns}.OrderExport", "IAppDbContext context,");

        string clock = await _queries.FindUsagesAsync($"{Ns}.IClock");
        AssertRowAt(clock, $"Class {Ns}.OrderExport", "IClock clock)");
        AssertRowAt(clock, $"Record {Ns}.OrderStamp", "IClock Clock);");
    }

    [Fact]
    public async Task NestedTypesPrimaryConstructorParameter_BelongsToTheNestedType_NotTheOuterOne()
    {
        string result = await _queries.FindUsagesAsync($"{Ns}.IAppDbContext");

        AssertRowAt(result, $"Class {Ns}.OrderReports.DailyOrderReport", "IAppDbContext reportContext)");
        Assert.DoesNotContain($"[Class] {Ns}.OrderReports —", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindImplementations_AndTypeHierarchy_AreUnchanged()
    {
        string implementations = await _queries.FindImplementationsAsync($"{Ns}.IAppDbContext");
        Assert.StartsWith("1 implementation(s) of", implementations, StringComparison.Ordinal);
        Assert.Contains($"[Class] {Ns}.AppDbContext", implementations, StringComparison.Ordinal);

        string down = await _queries.GetTypeHierarchyAsync($"{Ns}.DbContext", "down", 5);
        Assert.Contains("\n  AppDbContext", down, StringComparison.Ordinal);
        Assert.Contains("\n  ReportingDbContext", down, StringComparison.Ordinal);
    }
}

/// <summary>The graph-level shape behind <see cref="TypeHeaderUsageTests"/>.</summary>
public sealed class TypeHeaderEdgeTests : IClassFixture<AnalyzedFixtureSolution>
{
    private const string Ns = "Fixture.Lib.Ordering";

    private readonly AnalyzedFixtureSolution _fixture;

    public TypeHeaderEdgeTests(AnalyzedFixtureSolution fixture) => _fixture = fixture;

    private CodeGraph Graph => _fixture.Graph;

    [Fact]
    public void BaseListEntryType_IsTheInheritsOrImplementsEdge_WithItsLocation_NotAlsoAReference()
    {
        var appDbContext = GraphAssert.Node(Graph, NodeKind.Class, $"{Ns}.AppDbContext");
        var contract = GraphAssert.Node(Graph, NodeKind.Interface, $"{Ns}.IAppDbContext");
        var dbContext = GraphAssert.Node(Graph, NodeKind.Class, $"{Ns}.DbContext");
        var reporting = GraphAssert.Node(Graph, NodeKind.Class, $"{Ns}.ReportingDbContext");

        var implements = Assert.Single(Graph.OutgoingEdges(appDbContext.Id, RelationshipKind.Implements), e => e.TargetId == contract.Id);
        Assert.NotNull(implements.Location);
        var inherits = Assert.Single(Graph.OutgoingEdges(reporting.Id, RelationshipKind.Inherits), e => e.TargetId == dbContext.Id);
        Assert.NotNull(inherits.Location);

        Assert.DoesNotContain(Graph.OutgoingEdges(appDbContext.Id, RelationshipKind.References), e => e.TargetId == contract.Id || e.TargetId == dbContext.Id);
        Assert.DoesNotContain(Graph.OutgoingEdges(reporting.Id, RelationshipKind.References), e => e.TargetId == dbContext.Id);
    }

    [Fact]
    public void BaseListTypeArgument_IsAReferenceFromTheDerivedType()
    {
        var handler = GraphAssert.Node(Graph, NodeKind.Class, $"{Ns}.PlaceOrderHandler");
        var dto = GraphAssert.Node(Graph, NodeKind.Record, $"{Ns}.PlaceOrderResultDto");
        var command = GraphAssert.Node(Graph, NodeKind.Record, $"{Ns}.PlaceOrderCommand");

        GraphAssert.Edge(Graph, handler, dto, RelationshipKind.References);
        GraphAssert.Edge(Graph, handler, command, RelationshipKind.References);
    }

    [Fact]
    public void NestedTypesHeaderReference_IsNotPinnedOnTheOuterType()
    {
        var outer = GraphAssert.Node(Graph, NodeKind.Class, $"{Ns}.OrderReports");
        var contract = GraphAssert.Node(Graph, NodeKind.Interface, $"{Ns}.IAppDbContext");

        Assert.DoesNotContain(Graph.OutgoingEdges(outer.Id, RelationshipKind.References), e => e.TargetId == contract.Id);
    }
}
