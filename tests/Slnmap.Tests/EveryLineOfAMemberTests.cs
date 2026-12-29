using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A member that uses a symbol on several lines is one row with all of them. With the first line alone, whoever
/// changes the callers from the list leaves the other calls behind, and nothing in the answer says so.
/// </summary>
public sealed class EveryLineOfAMemberTests : IDisposable
{
    private const string Source = """
        namespace App;
        public class Mails
        {
            public string Find(int id) => "";
            public int Sent { get; set; }
        }
        public class Details
        {
            public void Handle()
            {
                var reviewer = _mails.Find(1);
                Log();
                var owner = _mails.Find(2);
                Log();
                Log();
                Log();
                Log();
                var keeper = _mails.Find(3);
            }
            public void Once() => _mails.Find(4);
            public void Count()
            {
                if (_mails.Sent > 3)
                    return;
                _mails.Sent = 1;
                Log(_mails.Sent);
                _mails.Sent = 2;
            }
        }
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-every-line", Guid.NewGuid().ToString("N"));

    private string AppFile => Path.Combine(_directory, "App", "Mails.cs").Replace('\\', '/');

    public void Dispose()
    {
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
    public async Task FindUsages_ShowsEveryLineOfTheMember_AndTheCodeOfTheFirst()
    {
        await using var test = await TestGraph.CreateAsync(Graph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.Mails.Find(int)");

        Assert.Contains("one row per member, with every line that uses it and the code of the first:", result, StringComparison.Ordinal);
        Assert.Contains($"  {AppFile}:11,13,18 Details.Handle | var reviewer = _mails.Find(1);", result, StringComparison.Ordinal);
        Assert.Contains($"  {AppFile}:20 Details.Once | public void Once() => _mails.Find(4);", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_WithoutCode_ShowsEveryLineToo()
    {
        await using var test = await TestGraph.CreateAsync(Graph());

        string result = await test.Queries.FindUsagesAsync("App.Mails.Find(int)");

        Assert.Contains($"[Method] App.Details.Handle() — {AppFile}:11,13,18", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_WithContext_ShowsTheCodeAroundEveryLine()
    {
        await using var test = await TestGraph.CreateAsync(Graph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.Mails.Find(int)", includeImplementations: false, context: 1);

        string expected = string.Join(Environment.NewLine,
            $"  {AppFile}:11,13,18 Details.Handle",
            "  9 | public void Handle()",
            "  10 | {",
            "  11 |     var reviewer = _mails.Find(1);",
            "  12 |     Log();",
            "  13 |     var owner = _mails.Find(2);",
            "  14 |     Log();",
            "  ...",
            "  17 |     Log();",
            "  18 |     var keeper = _mails.Find(3);",
            "  19 | }");
        Assert.Contains(expected, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_OfAProperty_TellsTheLinesThatWriteFromThoseThatRead()
    {
        await using var test = await TestGraph.CreateAsync(Graph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).FindUsagesAsync("App.Mails.Sent");

        Assert.Contains($"  {AppFile}:25,27 Details.Count [writes] [reads at 23,26] | _mails.Sent = 1;", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Impact_ShowsEveryLineOfADirectUser()
    {
        await using var test = await TestGraph.CreateAsync(Graph());

        string result = await new SlnmapQueries(test.Store, AnswerStyle.WithCode).ImpactAnalysisAsync("App.Mails.Find(int)");

        Assert.Contains($"  {AppFile}:11,13,18 Details.Handle | var reviewer = _mails.Find(1);", result, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryOrderOfArrival_GivesTheSameEdge()
    {
        RelationshipEdge At(string file, int start, bool isImplicit = false) =>
            new("a", "b", RelationshipKind.References) { Location = new EdgeLocation(file, start), IsImplicit = isImplicit };
        RelationshipEdge[] places = [At("A.cs", 30), At("A.cs", 10), At("A.cs", 20), At("A.cs", 5, isImplicit: true), At("B.cs", 1), At("A.cs", 20)];

        foreach (var order in Orders(places))
        {
            var merged = order.Aggregate(RelationshipEdge.Merge);
            Assert.Equal(new EdgeLocation("A.cs", 10), merged.Location);
            Assert.Equal([20, 30], merged.MoreSpans);
            Assert.False(merged.IsImplicit);
        }

        static IEnumerable<IEnumerable<T>> Orders<T>(IReadOnlyList<T> items) => items.Count == 0
            ? [[]]
            : items.SelectMany((item, i) => Orders<T>([.. items.Where((_, at) => at != i)]).Select(rest => rest.Prepend(item)));
    }

    [Fact]
    public async Task TheDatabase_KeepsEveryPlace_AndRewritesAnEdgeWhoseLaterPlaceMoved()
    {
        await using var test = await TestGraph.CreateAsync(Graph());
        var graph = await test.Store.LoadGraphAsync();
        Assert.True(Graph().EdgesEqual(graph));

        var find = Assert.Single(await test.Store.GetNodesByFqnAsync("App.Mails.Find(int)"));
        var calls = await test.Store.GetEdgesAsync(find.Id, EdgeDirection.Incoming, RelationshipKind.Calls);
        var several = Assert.Single(calls, static e => e.MoreSpans.Count == 2);
        Assert.Empty(Assert.Single(calls, e => e != several).MoreSpans);

        var moved = several with { MoreSpans = [several.MoreSpans[0], several.MoreSpans[1] + 1] };
        await test.Store.ReplaceEdgesAsync(RelationshipKind.Calls, calls.Select(e => e == several ? moved : e), new Dictionary<string, string>());
        var stored = await test.Store.GetEdgesAsync(find.Id, EdgeDirection.Incoming, RelationshipKind.Calls);
        Assert.Equal(moved.MoreSpans, Assert.Single(stored, e => e == several).MoreSpans);
    }

    [Fact]
    public async Task AGraphOfAnOlderVersion_StillAnswers_WithTheFirstLine()
    {
        await using var test = await TestGraph.CreateAsync(Graph());
        await using (var connection = new SqliteConnection($"Data Source={test.Store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE edges DROP COLUMN more_spans;";
            await command.ExecuteNonQueryAsync();
        }

        string result = await test.Queries.FindUsagesAsync("App.Mails.Find(int)");

        Assert.Contains($"[Method] App.Details.Handle() — {AppFile}:11", result, StringComparison.Ordinal);
        Assert.Equal(4, (await test.Store.LoadGraphAsync()).Edges.Count());
    }

    private CodeGraph Graph()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppFile)!);
        File.WriteAllText(AppFile, Source);

        var graph = new CodeGraph();
        SymbolNode Add(NodeKind kind, string name, string fqn, string from, string to)
        {
            int start = Source.IndexOf(from, StringComparison.Ordinal);
            var node = SymbolNode.Create(kind, name, fqn, AppFile, new SourceSpan(start, Source.IndexOf(to, start, StringComparison.Ordinal) + to.Length));
            graph.AddNode(node);
            return node;
        }

        void Refer(SymbolNode from, SymbolNode to, RelationshipKind kind, params string[] places)
        {
            foreach (string place in places)
            {
                graph.AddEdge(new RelationshipEdge(from.Id, to.Id, kind) { Location = new EdgeLocation(AppFile, Source.IndexOf(place, StringComparison.Ordinal)) });
            }
        }

        var find = Add(NodeKind.Method, "Find", "App.Mails.Find(int)", "public string Find", ";");
        var sent = Add(NodeKind.Property, "Sent", "App.Mails.Sent", "public int Sent", "}");
        var handle = Add(NodeKind.Method, "Handle", "App.Details.Handle()", "public void Handle", "    }");
        var once = Add(NodeKind.Method, "Once", "App.Details.Once()", "public void Once", ";");
        var count = Add(NodeKind.Method, "Count", "App.Details.Count()", "public void Count", "    }");
        Refer(handle, find, RelationshipKind.Calls, "Find(3)", "Find(1)", "Find(2)");
        Refer(once, find, RelationshipKind.Calls, "Find(4)");
        Refer(count, sent, RelationshipKind.References, "Sent > 3", "Sent = 1", "Sent);", "Sent = 2");
        Refer(count, sent, RelationshipKind.Writes, "Sent = 1", "Sent = 2");
        return graph;
    }
}
