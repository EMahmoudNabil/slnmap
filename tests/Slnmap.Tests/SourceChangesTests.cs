using System.Text.Json;
using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// An agent asks about files it is editing. The answers have to say which files changed after the graph was
/// built, give places as they are now, leave out references that were deleted, and show the new lines that
/// name the symbol asked about. Before this, "no usages found" was said of a method called a minute ago, and
/// the source of one method was printed under the name of another.
/// </summary>
public sealed class SourceChangesTests : IDisposable
{
    private static readonly string Orders = """
        namespace Shop;

        public class Orders
        {
            public Order Load(int id)
            {
                return Read(id);
            }

            public Order Read(int id) => new();

            public void Save(Order order)
            {
                Read(1);
                order.Touch();
            }
        }
        """.ReplaceLineEndings("\n");

    private const string Page = "import { load } from './api';\n\nexport function Page() {\n  return load();\n}\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-changes", Guid.NewGuid().ToString("N"));

    public SourceChangesTests()
    {
        Write("api/Shop/Shop.csproj", "<Project />");
        Write("api/Shop/Orders.cs", Orders);
        Write("api/Shop/Order.cs", "namespace Shop;\npublic class Order { public void Touch() { } }\n");
        Write("api/Shop/Notes/Kept.cs", "namespace Shop.Notes;\n");
        Write("api/Shop/obj/Generated.cs", "// written by the build\n");
        Write("web/src/Page.tsx", Page);
        Write("web/src/api.ts", "export const load = () => 1;\n");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task UntouchedFiles_AreNotReported_NorAreOnesRewrittenWithTheSameText()
    {
        await using var live = await LiveAsync();
        Assert.Empty(live.Changes.Files);
        Assert.True(live.Changes.BackendChecked);
        Assert.True(live.Changes.FrontendChecked);

        // What going to another branch and back does: new times, same text.
        Write("api/Shop/Orders.cs", Orders);
        Write("web/src/Page.tsx", Page);
        await live.RefreshAsync();
        Assert.Empty(live.Changes.Files);
    }

    [Fact]
    public async Task EditedNewAndDeletedFiles_AreReported_OnBothSides_AndBuildOutputIsNot()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Orders.cs", "// first\n" + Orders);
        Write("api/Shop/New/Deep/Added.cs", "namespace Shop.New;\n");
        Write("api/Shop/obj/Generated.cs", "// written again\n");
        Write("api/Shop/obj/Other.cs", "// new build output\n");
        Write("api/Shop/readme.md", "not source");
        Write("web/src/Page.tsx", Page + "\n");
        Write("web/src/Button.tsx", "export const Button = () => null;\n");
        Write("web/node_modules/x/index.ts", "export {};\n");
        File.Delete(At("api/Shop/Order.cs"));

        await live.RefreshAsync();

        Assert.Equal(
            [
                ("api/Shop/New/Deep/Added.cs", SourceChangeKind.New),
                ("api/Shop/Order.cs", SourceChangeKind.Deleted),
                ("api/Shop/Orders.cs", SourceChangeKind.Edited),
                ("web/src/Button.tsx", SourceChangeKind.New),
                ("web/src/Page.tsx", SourceChangeKind.Edited),
            ],
            live.Changes.Files.Values.Select(f => (Relative(f.Path), f.Kind)).OrderBy(static f => f.Item1, StringComparer.Ordinal));

        // And back: the same server stops reporting them.
        Write("api/Shop/Orders.cs", Orders);
        Write("web/src/Page.tsx", Page);
        Write("api/Shop/Order.cs", "namespace Shop;\npublic class Order { public void Touch() { } }\n");
        Directory.Delete(At("api/Shop/New"), recursive: true);
        File.Delete(At("web/src/Button.tsx"));
        await live.RefreshAsync();
        Assert.Empty(live.Changes.Files);
    }

    [Fact]
    public async Task AMemberWithSeveralCalls_KeepsTheOnesTheEditLeft_WhereTheyAreNow()
    {
        string twice = Orders.Replace("        order.Touch();\n", "        order.Touch();\n        Read(2);\n        Read(3);\n", StringComparison.Ordinal);
        Write("api/Shop/Orders.cs", twice);
        await using var live = await LiveAsync(text: twice);
        async Task<string> RowAsync()
        {
            await live.RefreshAsync();
            string answer = await new SlnmapQueries(live).FindUsagesAsync("Shop.Orders.Read(int)");
            string row = Assert.Single(answer.Split('\n'), static l => l.Contains("Shop.Orders.Save(", StringComparison.Ordinal)).TrimEnd('\r');
            return row[(row.LastIndexOf(".cs:", StringComparison.Ordinal) + 4)..];
        }

        Assert.Equal("14,16,17", await RowAsync());

        Write("api/Shop/Orders.cs", "// above\n" + twice);
        Assert.Equal("15,17,18", await RowAsync());

        // The first call is gone: the member still calls it twice.
        Write("api/Shop/Orders.cs", twice.Replace("        Read(1);\n", string.Empty, StringComparison.Ordinal));
        Assert.Equal("15,16", await RowAsync());

        // A call that was edited is still a call, and one that was deleted is not.
        Write("api/Shop/Orders.cs", twice.Replace("Read(2)", "Read(20)", StringComparison.Ordinal).Replace("        Read(3);\n", string.Empty, StringComparison.Ordinal));
        Assert.Equal("14,16", await RowAsync());
    }

    [Fact]
    public async Task AFileLeftOutOfTheProject_IsNotNew_UntilItIsPutThereLater()
    {
        Write("api/Shop/Excluded.cs", "// not compiled\n");
        await using var live = await LiveAsync();
        Assert.Empty(live.Changes.Files);

        // Moved in while the server runs, with the old time it had elsewhere.
        Write("elsewhere/Moved.cs", "// from another place\n");
        File.SetCreationTimeUtc(At("elsewhere/Moved.cs"), DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(At("elsewhere/Moved.cs"), DateTime.UtcNow.AddDays(-3));
        File.Move(At("elsewhere/Moved.cs"), At("api/Shop/Moved.cs"));
        await live.RefreshAsync();
        Assert.Equal(["api/Shop/Moved.cs"], live.Changes.Files.Keys.Select(Relative));
    }

    [Fact]
    public async Task AnOlderFileMovedOverAKnownOne_IsReported()
    {
        await using var store = await StoreAsync();
        string other = At("elsewhere/Orders.cs");
        Write("elsewhere/Orders.cs", Orders.Replace("Load", "Fetch", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-3));
        File.Move(other, At("api/Shop/Orders.cs"), overwrite: true);

        // Moved before the server's first look, so only the folder's time tells.
        var live = new LiveGraphStore(store);
        await live.RefreshAsync();
        Assert.Equal(["api/Shop/Orders.cs"], live.Changes.Files.Keys.Select(Relative));
    }

    [Fact]
    public async Task AnEditMadeWhileTheGraphWasBeingBuilt_IsReported()
    {
        var started = DateTimeOffset.UtcNow.AddSeconds(-1);
        await using var store = await StoreAsync(readAt: started, analyzedAt: DateTimeOffset.UtcNow.AddMinutes(3));
        Write("api/Shop/Orders.cs", Orders + "\n");
        var live = new LiveGraphStore(store);
        await live.RefreshAsync();
        Assert.Equal(["api/Shop/Orders.cs"], live.Changes.Files.Keys.Select(Relative));
    }

    [Fact]
    public async Task AGraphReadWhereItsFilesAreNot_IsNotCompared()
    {
        await using var store = await StoreAsync();
        Directory.Move(At("api"), At("api-moved"));
        var live = new LiveGraphStore(store);
        await live.RefreshAsync();

        Assert.Empty(live.Changes.Files);
        Assert.False(live.Changes.BackendChecked);
        Assert.True(live.Changes.FrontendChecked);
    }

    [Fact]
    public async Task AFileFromOutsideTheProjects_DoesNotMakeItsNeighboursNew()
    {
        // A package can bring a source file; the folder it is in is not the solution's.
        Write("packages/tool/Helper.cs", "// from a package\n");
        await using var live = await LiveAsync("packages/tool/Helper.cs");
        Write("packages/tool/Another.cs", "// not ours\n");
        Write("packages/tool/Helper.cs", "// from a newer package\n");
        await live.RefreshAsync();
        Assert.Equal(["packages/tool/Helper.cs"], live.Changes.Files.Keys.Select(Relative));
    }

    [Fact]
    public async Task TheSourceOfASymbol_IsItsOwn_AfterLinesWereAddedAbove()
    {
        await using var live = await LiveAsync();
        string now = "// a\n// b\n// c\n" + Orders;
        Write("api/Shop/Orders.cs", now);
        await live.RefreshAsync();

        string answer = await new SlnmapQueries(live).GetSymbolSourceAsync("Shop.Orders.Save(Shop.Order)", 0);

        int line = now[..now.IndexOf("Save(", StringComparison.Ordinal)].Count(static c => c == '\n') + 1;
        Assert.Contains($"Orders.cs:{line} (Method", answer, StringComparison.Ordinal);
        Assert.Contains("order.Touch();", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Load", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARenamedMethod_IsSaidToBeGone_AndNotShownAsAnotherOne()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Orders.cs", Orders.Replace("Save(", "Store(", StringComparison.Ordinal));
        await live.RefreshAsync();

        string answer = await new SlnmapQueries(live).GetSymbolSourceAsync("Shop.Orders.Save(Shop.Order)", 0);

        Assert.Contains("is no longer written in", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Touch", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryTool_AnswersAboutARemovedMethod_WithoutAnotherOnesCode()
    {
        await using var live = await LiveAsync();
        int save = Orders.IndexOf("    public void Save", StringComparison.Ordinal);
        Write("api/Shop/Orders.cs", Orders[..save] + "}\n");
        await live.RefreshAsync();

        const string Save = "Shop.Orders.Save(Shop.Order)";
        var queries = new SlnmapQueries(live, AnswerStyle.WithCode);
        string explained = await queries.ExplainAsync(Save);
        Assert.Contains("no longer written in", explained, StringComparison.Ordinal);
        Assert.DoesNotContain("Read(int id)", explained, StringComparison.Ordinal);

        // Its calls went with it, and the lines around a usage do not come from the end of the file.
        Assert.DoesNotContain("Save", await queries.FindUsagesAsync("Shop.Orders.Read(int)", false, 0, 5), StringComparison.Ordinal);
        foreach (string answer in new[]
        {
            await queries.FindUsagesAsync(Save, true, 0, 5),
            await queries.ImpactAnalysisAsync(Save, 0),
            await queries.ImpactAnalysisAsync("Shop.Order.Touch()", 0),
            await queries.GetDependenciesAsync(Save, "incoming", 1, 0),
            await queries.FindTestsForSymbolAsync(Save, 0),
        })
        {
            Assert.False(ToolFailure.IsFailurePayload(answer));
        }
    }

    [Fact]
    public async Task ADeletedFile_LeavesItsSymbolsWithoutCode_NotWithSomeoneElses()
    {
        await using var live = await LiveAsync();
        File.Delete(At("api/Shop/Orders.cs"));
        await live.RefreshAsync();

        Assert.Contains("not found", await new SlnmapQueries(live).GetSymbolSourceAsync("Shop.Orders.Load(int)", 0), StringComparison.Ordinal);
        Assert.Contains("(deleted)", ChangeNote.For(live.Changes, null, string.Empty), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsagesOfAMethod_LeaveOutADeletedCall_KeepAnEditedOne_AndMoveTheRest()
    {
        await using var live = await LiveAsync();
        string now = "// a line above\n" + Orders
            .Replace("        return Read(id);", "        var order = Read(id + 1);\n        return order;", StringComparison.Ordinal)
            .Replace("        Read(1);\n", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Read(1)", now, StringComparison.Ordinal);
        Write("api/Shop/Orders.cs", now);
        await live.RefreshAsync();

        string read = await new SlnmapQueries(live, AnswerStyle.WithCode).FindUsagesAsync("Shop.Orders.Read(int)", false, 0);
        Assert.Contains("var order = Read(id + 1);", read, StringComparison.Ordinal);
        Assert.DoesNotContain("Save", read, StringComparison.Ordinal);

        string touch = await new SlnmapQueries(live, AnswerStyle.WithCode).FindUsagesAsync("Shop.Order.Touch()", false, 0);
        Assert.Contains($":{now[..now.IndexOf("order.Touch", StringComparison.Ordinal)].Count(static c => c == '\n') + 1} ", touch, StringComparison.Ordinal);
        Assert.Contains("order.Touch();", touch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheImpactOfAChange_GoesOnThroughCallsWrittenSince()
    {
        await using var live = await LiveAsync();

        // Read, which Load and Save call, now goes through a new class that touches the order.
        Write("api/Shop/Orders.cs", Orders.Replace("Read(int id) => new();", "Read(int id) => new Audit().Note(new());", StringComparison.Ordinal));
        Write("api/Shop/Audit.cs", """
            namespace Shop;

            // Touch is only mentioned here.
            public class Audit
            {
                public Order Note(Order order)
                {
                    order.Touch();
                    return order;
                }
            }
            """.ReplaceLineEndings("\n"));
        await live.RefreshAsync();

        string impact = await new SlnmapQueries(live, AnswerStyle.WithCode).ImpactAnalysisAsync("Shop.Order.Touch()", 0);
        Assert.Contains("Goes on through 2 line(s) written after the graph was built", impact, StringComparison.Ordinal);
        Assert.Contains("Audit.cs:8 Note (new)", impact, StringComparison.Ordinal);
        Assert.Contains("Orders.cs:10 Orders.Read", impact, StringComparison.Ordinal);

        // Load calls Read, so it is one of them; and nothing is called complete while a file is not compiled.
        Assert.Contains("3 dependent symbol(s)", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("Complete for", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("only mentioned", impact, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheImpactOfAChange_WithNoNewLineThatNamesIt_SaysNothingOfNewLines()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Orders.cs", Orders.Replace("Read(int id) => new();", "Read(int id) => new() { };", StringComparison.Ordinal));
        await live.RefreshAsync();

        string impact = await new SlnmapQueries(live, AnswerStyle.WithCode).ImpactAnalysisAsync("Shop.Order.Touch()", 0);
        Assert.Contains("1 dependent symbol(s)", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("written after", impact, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANameThatManyTypesHave_IsFollowedOnlyWhereTheTypeIsNamedToo()
    {
        await using var live = await LiveAsync(othersThatTouch: 4);
        Write("api/Shop/Screens.cs", "namespace Shop;\npublic class Screens { public void Go(Screen s) => s.Touch(); }\n");
        Write("api/Shop/Closing.cs", "namespace Shop;\npublic class Closing { public void Close(Order o) => o.Touch(); }\n");
        await live.RefreshAsync();

        string impact = await new SlnmapQueries(live, AnswerStyle.WithCode).ImpactAnalysisAsync("Shop.Order.Touch()", 0);
        Assert.Contains("Closing.cs", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("Screens.cs", impact, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreChangedLinesThanCanBeFollowed_AreSaidToBeLeftOut()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Huge.cs", "namespace Shop;\n" + string.Concat(Enumerable.Range(0, LinesWrittenSince.Cap + 5).Select(static i => $"var x{i} = order.Touch();\n")));
        await live.RefreshAsync();

        string impact = await new SlnmapQueries(live, AnswerStyle.WithCode).ImpactAnalysisAsync("Shop.Order.Touch()", 0);
        Assert.Contains("are not followed", impact, StringComparison.Ordinal);
        Assert.DoesNotContain("Goes on through", impact, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallInAMethodThatWasRenamed_IsStillAUsage()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Orders.cs", Orders
            .Replace("public void Save(", "public void Store(", StringComparison.Ordinal)
            .Replace("order.Touch();", "order.Touch(); // now", StringComparison.Ordinal));
        await live.RefreshAsync();

        string touch = await new SlnmapQueries(live, AnswerStyle.WithCode).FindUsagesAsync("Shop.Order.Touch()", false, 0);
        Assert.Contains("order.Touch(); // now", touch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATypeThatIsNotNamedOnTheEditedLine_StaysAUsage()
    {
        // "new()" and a lambda's parameter use a type without writing it: its absence proves nothing.
        await using var live = await LiveAsync();
        Write("api/Shop/Orders.cs", Orders.Replace("public Order Read(int id) => new();", "public dynamic Read(int id) =>  new();", StringComparison.Ordinal));
        await live.RefreshAsync();

        Assert.Contains("Read", await new SlnmapQueries(live).FindUsagesAsync("Shop.Order", false, 0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNote_NamesTheFiles_AndTheNewLinesThatNameTheSymbol_Once()
    {
        await using var live = await LiveAsync();
        Write("api/Shop/Added.cs", "namespace Shop;\n\npublic class Added\n{\n    public void Run(Order o) => o.Touch();\n    public void Touched() { }\n}\n");
        await live.RefreshAsync();

        string note = ChangeNote.For(live.Changes, Arguments("fqn", "Shop.Order.Touch()"), "No usages found.")!;
        Assert.StartsWith($"Note: 1 file changed after the graph was built: {At("api/Shop/Added.cs")} (new)", note, StringComparison.Ordinal);
        Assert.Contains("until 'slnmap analyze' runs again", note, StringComparison.Ordinal);
        Assert.Contains($"{At("api/Shop/Added.cs")}:5 | public void Run(Order o) => o.Touch();", note, StringComparison.Ordinal);
        Assert.DoesNotContain("Touched", note, StringComparison.Ordinal); // whole words only

        string shown = ChangeNote.For(live.Changes, Arguments("fqn", "Shop.Order.Touch()"), $"  {At("api/Shop/Added.cs")}:5 Run")!;
        Assert.EndsWith("No other changed line names 'Touch'.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(" names '", ChangeNote.For(live.Changes, Arguments("route", "/api/orders"), string.Empty), StringComparison.Ordinal);
        Assert.Null(ChangeNote.For(SourceChanges.Unknown, Arguments("fqn", "Shop.Order.Touch()"), string.Empty));
    }

    [Theory]
    [InlineData("Shop.Orders.Get(int)", "Get")]
    [InlineData("Orders.Get", "Get")]
    [InlineData("src/a/Box.tsx#Box", "Box")]
    [InlineData("Shop.Repository<T>.Find", "Find")]
    [InlineData("GET /api/orders/{id}", null)]
    [InlineData("%", null)]
    public void TheNameAskedFor_IsTheLastOneOfTheSymbol(string argument, string? expected) =>
        Assert.Equal(expected, ChangeNote.NameAskedFor(Arguments("target", argument)));

    [Fact]
    public async Task AGraphWithoutRecordedLines_StillReportsTheFile_AndSaysThatPlacesCanBeOff()
    {
        await using var live = await LiveAsync(withLines: false);
        Write("api/Shop/Orders.cs", "// above\n" + Orders);
        await live.RefreshAsync();

        string note = ChangeNote.For(live.Changes, Arguments("fqn", "Shop.Orders.Read(int)"), string.Empty)!;
        Assert.Contains("Line numbers in them can be off", note, StringComparison.Ordinal);
        Assert.DoesNotContain("changed line names", note, StringComparison.Ordinal); // not known, so not claimed
    }

    [Fact]
    public async Task SavingTheBackendAgain_KeepsWhatIsKnownOfTheFrontendsFiles()
    {
        await using var store = await StoreAsync();
        var graph = await store.LoadGraphAsync();
        await store.SaveAsync(graph, [SourceFile.Read(At("api/Shop/Orders.cs"))!], await store.GetMetaAsync());

        var files = await store.GetSourceFilesAsync();
        Assert.Equal(["api/Shop/Orders.cs", "web/src/Page.tsx", "web/src/api.ts"], files.Select(f => Relative(f.Path)).Order(StringComparer.Ordinal));
        Assert.Equal(LineFingerprints.Of(Page), Assert.Single(await store.GetFileLinesAsync([At("web/src/Page.tsx")])).Lines);

        // A frontend that is no longer in the graph leaves nothing behind.
        await store.SaveAsync(new CodeGraph(), [SourceFile.Read(At("api/Shop/Orders.cs"))!], await store.GetMetaAsync());
        Assert.Equal(["api/Shop/Orders.cs"], (await store.GetSourceFilesAsync()).Select(f => Relative(f.Path)));
    }

    private static Dictionary<string, JsonElement> Arguments(string name, string value) =>
        new(StringComparer.Ordinal) { [name] = JsonSerializer.SerializeToElement(value) };

    private async Task<LiveGraphStore> LiveAsync(string? alsoKnown = null, bool withLines = true, int othersThatTouch = 0, string? text = null)
    {
        var live = new LiveGraphStore(await StoreAsync(alsoKnown: alsoKnown, withLines: withLines, othersThatTouch: othersThatTouch, text: text));
        await live.RefreshAsync();
        return live;
    }

    /// <summary>The graph `analyze` and `analyze-ts` would store of the files, as far as these tests ask.</summary>
    private async Task<SqliteGraphStore> StoreAsync(
        DateTimeOffset? readAt = null, DateTimeOffset? analyzedAt = null, string? alsoKnown = null, bool withLines = true,
        int othersThatTouch = 0, string? text = null)
    {
        // Files older than the graph, as they are in real life; the clock of a file system can be coarse.
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetCreationTimeUtc(file, DateTime.UtcNow.AddHours(-1));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        }

        foreach (string folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-1));
        }

        var started = readAt ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.SolutionPath] = At("api/Shop.sln"),
            [MetaKeys.SourcesReadAt] = started.ToString("O"),
            [MetaKeys.LastAnalyzed] = (analyzedAt ?? started).ToString("O"),
            [MetaKeys.FrontendSourcesReadAt] = started.ToString("O"),
            [MetaKeys.FrontendLastAnalyzed] = started.ToString("O"),
        };

        string orders = At("api/Shop/Orders.cs"), order = At("api/Shop/Order.cs");
        var graph = new CodeGraph();
        SymbolNode Add(NodeKind kind, string name, string fqn, string file, string text, string at, string end)
        {
            int start = text.IndexOf(at, StringComparison.Ordinal);
            var node = SymbolNode.Create(kind, name, fqn, file, new SourceSpan(start, text.IndexOf(end, start, StringComparison.Ordinal) + end.Length), "public");
            graph.AddNode(node);
            return node;
        }

        string orderText = File.ReadAllText(order);
        graph.AddNode(SymbolNode.Create(NodeKind.Project, "Shop", "Shop", At("api/Shop/Shop.csproj")));
        var type = Add(NodeKind.Class, "Order", "Shop.Order", order, orderText, "Order", "} }");
        var touch = Add(NodeKind.Method, "Touch", "Shop.Order.Touch()", order, orderText, "Touch", "}");
        var load = Add(NodeKind.Method, "Load", "Shop.Orders.Load(int)", orders, Orders, "Load(", "    }");
        var read = Add(NodeKind.Method, "Read", "Shop.Orders.Read(int)", orders, Orders, "Read(int", ";");
        var save = Add(NodeKind.Method, "Save", "Shop.Orders.Save(Shop.Order)", orders, text ?? Orders, "Save(", "    }");
        void Use(SymbolNode from, SymbolNode to, RelationshipKind kind, string at)
        {
            if ((text ?? Orders).IndexOf(at, StringComparison.Ordinal) is >= 0 and var place)
            {
                graph.AddEdge(new RelationshipEdge(from.Id, to.Id, kind) { Location = new EdgeLocation(orders, place) });
            }
        }

        Use(load, read, RelationshipKind.Calls, "Read(id)");
        Use(save, read, RelationshipKind.Calls, "Read(1)");
        Use(save, read, RelationshipKind.Calls, "Read(2)");
        Use(save, read, RelationshipKind.Calls, "Read(3)");
        Use(save, touch, RelationshipKind.Calls, "Touch()");
        Use(read, type, RelationshipKind.References, "Order Read");

        for (int i = 0; i < othersThatTouch; i++)
        {
            graph.AddNode(SymbolNode.Create(NodeKind.Method, "Touch", $"Shop.Other{i}.Touch()", null, null, "public"));
        }

        foreach (string module in new[] { "src/Page.tsx", "src/api.ts" })
        {
            graph.AddNode(SymbolNode.Create(NodeKind.FrontendModule, Path.GetFileName(module), module, At("web/" + module)));
        }

        FileRecord Record(string path) => SourceFile.Read(At(path))! is var r && withLines ? r : r with { Lines = null };
        var store = new SqliteGraphStore(Path.Combine(_root, "graph.db"));
        string[] known = ["api/Shop/Orders.cs", "api/Shop/Order.cs", "api/Shop/Notes/Kept.cs", "api/Shop/obj/Generated.cs", .. alsoKnown is null ? Array.Empty<string>() : [alsoKnown]];
        await store.SaveAsync(graph, known.Select(Record), meta);
        await store.ReplaceFrontendFilesAsync([Record("web/src/Page.tsx"), Record("web/src/api.ts")]);
        return store;
    }

    private string At(string path) => Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));

    private string Relative(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }
}
