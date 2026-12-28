using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Who changes a property, apart from who only reads it: the <c>Writes</c> edges of the analyzer
/// (fixture: PropertyWrites.cs) and what <c>find_usages</c> and <c>explain</c> make of them.
/// </summary>
public sealed class PropertyWriteTests : IClassFixture<AnalyzedFixtureSolution>
{
    private readonly CodeGraph _graph;

    public PropertyWriteTests(AnalyzedFixtureSolution fixture) => _graph = fixture.Graph;

    private string[] Writers(string fqn) =>
    [
        .. _graph.IncomingEdges(GraphAssert.Node(_graph, NodeKind.Property, fqn).Id, RelationshipKind.Writes)
            .Select(e => _graph.TryGetNode(e.SourceId, out var source) ? source.Name : "?").Order(StringComparer.Ordinal),
    ];

    [Fact]
    public void EveryWayToSetAProperty_IsAWrite_AndNoRead_Is() =>
        Assert.Equal(["Append", "Assign", "Bulk", "Copy", "Create", "Deconstruct"], Writers("Fixture.Lib.Ticket.Status"));

    [Fact]
    public void CountersAndCollections_AreWrittenWhereTheyChange()
    {
        Assert.Equal(["Deconstruct", "Increment"], Writers("Fixture.Lib.Ticket.Count"));
        Assert.Equal(["AddNote", "ClearNotes"], Writers("Fixture.Lib.Ticket.Notes"));
        Assert.Equal(["DeleteClosed"], Writers("Fixture.Lib.TicketStore.Tickets"));
    }

    [Fact]
    public void AMethodNamedAdd_OnAValue_ChangesNothing()
    {
        Assert.Empty(Writers("Fixture.Lib.Ticket.Title"));
        Assert.Empty(Writers("Fixture.Lib.Ticket.Spent"));
    }

    [Fact]
    public void AWrite_IsAReferenceToo_SoNothingThatFollowsReferencesLosesIt()
    {
        var status = GraphAssert.Node(_graph, NodeKind.Property, "Fixture.Lib.Ticket.Status");
        var readers = _graph.IncomingEdges(status.Id, RelationshipKind.References).Select(static e => e.SourceId).ToHashSet(StringComparer.Ordinal);

        Assert.All(_graph.IncomingEdges(status.Id, RelationshipKind.Writes), e => Assert.Contains(e.SourceId, readers));
    }

    [Fact]
    public async Task FindUsages_ListsTheWritersFirst_AtTheLineThatWrites()
    {
        await using var test = await TestGraph.CreateAsync(_graph);
        var queries = new SlnmapQueries(test.Store, AnswerStyle.WithCode);

        string[] lines = (await queries.FindUsagesAsync("Ticket.Status")).Split('\n');

        Assert.Contains("6 outside tests change it and come first [writes]", lines[0], StringComparison.Ordinal);
        Assert.All(lines[1..7], static l => Assert.Contains("[writes]", l, StringComparison.Ordinal));
        Assert.DoesNotContain("[writes]", string.Join('\n', lines[7..]), StringComparison.Ordinal);
        Assert.Contains(lines, static l => l.Contains("PropertyWriters.Assign [writes] | public static void Assign(Ticket ticket) => ticket.Status = \"closed\";", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Explain_OfAProperty_NamesWhoChangesIt()
    {
        await using var test = await TestGraph.CreateAsync(_graph);

        string answer = await test.Queries.ExplainAsync("Ticket.Notes");

        Assert.Contains("Changed by (2), tests left out", answer, StringComparison.Ordinal);
        Assert.Contains("PropertyWriters.AddNote", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("PropertyReaders.CountNotes", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Set by every call of the constructor", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explain_OfAPositionalRecordProperty_NamesWhoPassesTheArgument()
    {
        await using var test = await TestGraph.CreateAsync(_graph);

        Assert.Contains("PropertyWriters.Renumber", await test.Queries.ExplainAsync("TicketKey.Number"), StringComparison.Ordinal);

        string urgent = await test.Queries.ExplainAsync("StockTransfer.Urgent");
        Assert.Contains("Changed by (3), tests left out", urgent, StringComparison.Ordinal);
        Assert.Contains("StockTransfers.ByPosition", urgent, StringComparison.Ordinal);
    }
}
