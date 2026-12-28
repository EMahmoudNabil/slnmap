using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A property that is a parameter of its record is set by an argument, which names it seldom (fixture:
/// RecordArguments.cs); and a type is often named without one being created or passed on.
/// </summary>
public sealed class RecordArgumentTests : IClassFixture<AnalyzedFixtureSolution>
{
    private readonly CodeGraph _graph;

    public RecordArgumentTests(AnalyzedFixtureSolution fixture) => _graph = fixture.Graph;

    private string[] Sources(string fqn, RelationshipKind kind) =>
    [
        .. _graph.IncomingEdges(_graph.Nodes.Single(n => n.Fqn == fqn).Id, kind)
            .Select(e => _graph.TryGetNode(e.SourceId, out var source) ? source.Name : "?").Order(StringComparer.Ordinal),
    ];

    [Fact]
    public void AnArgument_SetsThePropertyItsParameterDeclares()
    {
        Assert.Equal(["ByName", "ByPosition", "UrgentTransfer"], Sources("Fixture.Lib.StockTransfer.Urgent", RelationshipKind.Writes));
        Assert.Equal(["ByName", "ByPosition", "Read", "UrgentTransfer"],
            Sources("Fixture.Lib.StockTransfer.Urgent", RelationshipKind.References).Except(["NameOf"]));
        Assert.Contains("WithoutTheOptionalOne", Sources("Fixture.Lib.StockTransfer.To", RelationshipKind.Writes));
        Assert.Equal(["Batch"], Sources("Fixture.Lib.StockBatch<T>.Items", RelationshipKind.Writes));
    }

    [Fact]
    public async Task FindUsages_ListsWhoPassesTheArgument_AtTheArgument()
    {
        await using var test = await TestGraph.CreateAsync(_graph);
        var queries = new SlnmapQueries(test.Store, AnswerStyle.WithCode);

        string urgent = await queries.FindUsagesAsync("StockTransfer.Urgent");
        Assert.StartsWith("5 usage(s) of Fixture.Lib.StockTransfer.Urgent", urgent, StringComparison.Ordinal);
        Assert.Contains("StockTransfers.ByPosition", urgent, StringComparison.Ordinal);

        string to = await queries.FindUsagesAsync("StockTransfer.To");
        Assert.Contains("| 2);", to, StringComparison.Ordinal); // the line of the argument, not the one the call starts on
    }

    [Fact]
    public void ATypeNamedForAMemberOfIt_IsToldApartFromOneThatIsCreatedOrPassedOn() =>
        Assert.Equal(["Constant", "ConstantOfANestedType", "NameOf", "StaticMethod"], Sources("Fixture.Lib.StockTransfer", RelationshipKind.NamesOnly));

    [Fact]
    public void WhatOnlyNamesAType_StillReferencesIt()
    {
        string[] all = Sources("Fixture.Lib.StockTransfer", RelationshipKind.References);

        Assert.All(["Constant", "ConstantOfANestedType", "NameOf", "StaticMethod", "TypeOf", "Factory"], name => Assert.Contains(name, all));
    }
}
