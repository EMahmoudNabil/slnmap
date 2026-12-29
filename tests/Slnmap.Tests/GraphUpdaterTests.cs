using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Slnmap.Analysis;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// What `slnmap update` promises: the graph it leaves is, row for row, the one a new analysis of the same
/// files would store. Every edit here is applied to the files on disk and checked against such an analysis.
/// Most of them are cases that random edits found: each once left a wrong row.
/// </summary>
public sealed class GraphUpdaterTests(GraphUpdaterTests.Solution fixture) : IClassFixture<GraphUpdaterTests.Solution>, IAsyncLifetime
{
    private const string Shapes = "FixtureLib/Shapes.cs";
    private const string Chain = "FixtureLib/EvictionChain.cs";
    private const string Unused = "FixtureLib/UnusedSymbolsFixture.cs";

    public Task InitializeAsync() => fixture.StartOverAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task NothingChanged_ReadsNothing()
    {
        var update = await fixture.UpdateAsync();

        Assert.Null(update.NeedsAnalysis);
        Assert.Null(update.Patch);
    }

    [Fact]
    public async Task Comment_ReadsOnlyItsFile_AndMovesOnlyPlaces()
    {
        fixture.Edit(Shapes, static t => "// a comment\n" + t);

        var update = await fixture.UpdateAndCompareAsync();

        Assert.Equal(1, update.FilesRead);
        Assert.Empty(update.Patch!.RemovedNodes);
        Assert.False(update.EndpointsChanged);
    }

    [Fact]
    public async Task BodyEdit_AddsAndDropsItsReferences()
    {
        fixture.Edit("FixtureLib/Added.cs", static _ => "namespace Fixture.Lib;\npublic class Added\n{\n    public double Use(Circle c) => c.Area();\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Added.cs", static t => t.Replace("c.Area()", "1", StringComparison.Ordinal));
        var update = await fixture.UpdateAndCompareAsync();

        // The second is Shapes.cs: a symbol that lost its last reference is there only if reading its file says so.
        Assert.Equal(2, update.FilesRead);
        Assert.Contains(update.Patch!.RemovedEdges, static e => e.Kind == RelationshipKind.Calls);
    }

    [Fact]
    public async Task SeveralCallsInOneMember_AreAllKept_AsTheyComeAndGo()
    {
        const string File = "FixtureLib/Added.cs";
        async Task<string> LinesAsync()
        {
            var graph = await fixture.Store.LoadGraphAsync();
            var area = Assert.Single(graph.Nodes, static n => n.Fqn == "Fixture.Lib.Circle.Area()");
            var use = Assert.Single(graph.Nodes, static n => n.Name == "Use" && n.Fqn.StartsWith("Fixture.Lib.Added.", StringComparison.Ordinal));
            var call = Assert.Single(graph.IncomingEdges(area.Id, RelationshipKind.Calls), e => e.SourceId == use.Id);
            string text = fixture.Read(File);
            Assert.All(call.Locations, l => Assert.StartsWith("Area()", text[l.SpanStart..], StringComparison.Ordinal));
            return string.Join(',', call.Locations.Select(l => text[..l.SpanStart].Count(static c => c == '\n') + 1));
        }

        fixture.Edit(File, static _ => "namespace Fixture.Lib;\npublic class Added\n{\n    public double Use(Circle c) =>\n        c.Area()\n        + c.Area()\n        + 1\n        + c.Area();\n}\n");
        await fixture.UpdateAndCompareAsync();
        Assert.Equal("5,6,8", await LinesAsync());

        // Only a later one changes: the edge and its first place are the same as before.
        fixture.Edit(File, static t => t.Replace("+ 1\n        + c.Area()", "+ c.Area()", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();
        Assert.Equal("5,6,7", await LinesAsync());

        fixture.Edit(File, static t => t.Replace("        c.Area()\n        + c.Area()", "        2\n        + 3", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();
        Assert.Equal("7", await LinesAsync());
    }

    [Fact]
    public async Task RemovedType_IsGoneForItsUsers_AndBackWhenItReturns()
    {
        fixture.Delete(Shapes);
        await fixture.UpdateAndCompareAsync();

        fixture.PutBack(Shapes);
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task RenamedFile_KeepsItsSymbols()
    {
        string text = fixture.Read(Shapes);
        fixture.Delete(Shapes);
        fixture.Edit("FixtureLib/ZShapes.cs", _ => text);

        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task FileMovedToAnotherProject_IsSeenByOthers()
    {
        string text = fixture.Read(Shapes);
        fixture.Delete(Shapes);
        fixture.Edit("FixtureWeb/Shapes.cs", _ => text);
        await fixture.UpdateAndCompareAsync();

        // The same types in two projects, then only the first again.
        fixture.PutBack(Shapes);
        await fixture.UpdateAndCompareAsync();
        fixture.Delete("FixtureWeb/Shapes.cs");
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task HiddenInterface_IsImplementedAgain_WhenItIsPublicAgain()
    {
        fixture.Edit(Chain, static t => t.Replace("public interface", "private interface", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();

        fixture.PutBack(Chain);
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task ExtensionThatBecomesVisible_TakesTheCallsOfTheLibraryMethod()
    {
        const string file = "FixtureWeb/ConventionInfrastructure.cs";
        fixture.Edit(file, static t => t.Replace("public static RouteHandlerBuilder MapGet", "private static RouteHandlerBuilder MapGet", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();

        fixture.PutBack(file);
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task PartialType_FollowsItsParts()
    {
        // The new part sorts before the file that has the type, and has no member of its own.
        fixture.Edit("FixtureLib/Split.cs", static _ => "namespace Fixture.Lib;\npublic partial class Split\n{\n    public int One() => 1;\n}\n");
        await fixture.UpdateAndCompareAsync();
        fixture.Edit("FixtureLib/ASplit.cs", static _ => "namespace Fixture.Lib;\npartial class Split\n{\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Delete("FixtureLib/Split.cs");
        await fixture.UpdateAndCompareAsync();
    }

    [Theory]
    [InlineData("FixtureWeb/AProgram.cs")]
    [InlineData("FixtureWeb/ZProgram.cs")]
    public async Task ProgramOfTopLevelStatements_IsAPartialTypeToo(string part)
    {
        fixture.Edit(part, static _ => "public partial class Program\n{\n    public static int Extra() => 1;\n}\n");
        await fixture.UpdateAndCompareAsync();
        fixture.Edit("FixtureWeb/Program.cs", static t => "// a comment\n" + t);
        await fixture.UpdateAndCompareAsync();
        fixture.Edit(part, static t => t.Replace("Extra", "Other", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();

        fixture.Delete(part);
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task PartInAnotherProject_HidesTheOtherParts_AndNoLongerWhenItIsBack()
    {
        const string part = "namespace Fixture.Lib;\npublic partial class Parts\n{\n    public int Two() => 2;\n}\n";
        fixture.Edit("FixtureLib/Parts.cs", static _ => "namespace Fixture.Lib;\npublic partial class Parts\n{\n    public int One() => 1;\n}\n");
        fixture.Edit("FixtureLib/PartsMore.cs", static _ => part);
        fixture.Edit("FixtureApp/HoldsParts.cs", static _ => "using Fixture.Lib;\nnamespace Fixture.App;\npublic class HoldsParts\n{\n    public Parts Held { get; } = new();\n}\n");
        fixture.Edit("FixtureApp/UsesParts.cs", static _ => "namespace Fixture.App;\npublic class UsesParts\n{\n    public int Sum(HoldsParts h) => h.Held.One();\n}\n");
        await fixture.UpdateAndCompareAsync();

        // Now there are two types of that name, and the one that UsesParts sees has no One(). That file does not name the type.
        fixture.Delete("FixtureLib/PartsMore.cs");
        fixture.Edit("FixtureApp/PartsMore.cs", static _ => part);
        await fixture.UpdateAndCompareAsync();

        fixture.Delete("FixtureApp/PartsMore.cs");
        fixture.Edit("FixtureLib/PartsMore.cs", static _ => part);
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task NameWrittenBeforeItsType_IsBoundWhenTheTypeComes()
    {
        fixture.Edit("FixtureLib/Early.cs", static _ => "using Later = Fixture.Lib.Coming;\nnamespace Fixture.Lib;\npublic class Early\n{\n    public Coming? A;\n    public void B(Later x) => x.Go();\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Coming.cs", static _ => "namespace Fixture.Lib;\npublic class Coming\n{\n    public void Go() { }\n}\n");
        var update = await fixture.UpdateAndCompareAsync();

        Assert.Equal(2, update.FilesRead);
    }

    [Fact]
    public async Task CallThatFitsNoOverload_GetsTheTypeOfTheOneThatIsLeft()
    {
        fixture.Edit("FixtureLib/PickNumber.cs", static _ => "namespace Fixture.Lib;\npublic static class PickNumber\n{\n    public static int Pick(this string s, int n) => n;\n}\n");
        fixture.Edit("FixtureLib/PickCircle.cs", static _ => "namespace Fixture.Lib;\npublic static class PickCircle\n{\n    public static Circle Pick(this string s, Circle c) => c;\n}\n");
        fixture.Edit("FixtureLib/PicksWrong.cs", static _ => "namespace Fixture.Lib;\npublic class PicksWrong\n{\n    public double Use()\n    {\n        var picked = \"a\".Pick(true);\n        return picked.Area();\n    }\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Delete("FixtureLib/PickNumber.cs");
        await fixture.UpdateAndCompareAsync();
        fixture.PutBack("FixtureLib/PicksWrong.cs");
    }

    [Fact]
    public async Task OrderOfTheFiles_DecidesNothing()
    {
        // Also where the code does not compile: a type written twice, a call that fits none of two overloads.
        // (Not for a record's parameters written twice: the compiler keeps one property, of the file it reads first.)
        string twice = fixture.Read("FixtureLib/PropertyWrites.cs").Replace("public record TicketKey(int Number, string Prefix);", string.Empty, StringComparison.Ordinal);
        fixture.Edit("FixtureLib/Again.cs", _ => twice);
        fixture.Edit("FixtureLib/PickNumber.cs", static _ => "namespace Fixture.Lib;\npublic static class PickNumber\n{\n    public static int Pick(this string s, int n) => n;\n    public static int Wrong() => \"a\".Pick(true);\n}\n");
        fixture.Edit("FixtureLib/PickCircle.cs", static _ => "namespace Fixture.Lib;\npublic static class PickCircle\n{\n    public static Circle Pick(this string s, Circle c) => c;\n}\n");

        await fixture.CompareWithReversedAsync();
    }

    [Fact]
    public async Task ParametersOfARecord_InAnotherOrder_ReachTheArgumentsOfItsCallers()
    {
        fixture.Edit("FixtureLib/Parcel.cs", static _ => "namespace Fixture.Lib;\npublic record Parcel(int Weight, int Height)\n{\n    public const int Max = 9;\n}\n");
        fixture.Edit("FixtureLib/ParcelUser.cs", static _ => "namespace Fixture.Lib;\npublic class ParcelUser\n{\n    public Parcel Make() => new(1, Height: 2);\n    public Parcel First() => new Parcel(1, 2);\n    public int Limit() => Parcel.Max;\n}\n");
        fixture.Edit("FixtureLib/HeavyParcel.cs", static _ => "namespace Fixture.Lib;\npublic record HeavyParcel(int Kilos) : Parcel(Kilos, 1);\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Parcel.cs", static t => t.Replace("int Weight, int Height", "int Height, int Weight", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Parcel.cs", static t => t.Replace("const int Max = 9", "static readonly Parcel Max = new(9, 9)", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Parcel.cs", static t => t.Replace("(int Height, int Weight)\n{", "\n{\n    public int Height { get; init; }", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task BaseListEdit_ReachesTheUsersOfDerivedTypes()
    {
        fixture.Edit("FixtureLib/Tree.cs", static _ => "namespace Fixture.Lib;\npublic class Root { public virtual void Run() { } }\npublic class Middle : Root { }\npublic class Leaf : Middle { public override void Run() { } }\n");
        fixture.Edit("FixtureLib/TreeUser.cs", static _ => "namespace Fixture.Lib;\npublic class TreeUser\n{\n    public void Use(Middle m) => m.Run();\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Edit("FixtureLib/Tree.cs", static t => t.Replace("Middle : Root", "Middle", StringComparison.Ordinal));
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task BaseThatTheCompilerRefuses_IsMissedWhenItGoes()
    {
        // A static class has no base, so no edge says that this file names one.
        fixture.Edit("FixtureLib/Refused.cs", static _ => "namespace Fixture.Lib;\npublic class Refused\n{\n}\n");
        fixture.Edit("FixtureLib/Refusing.cs", static _ => "namespace Fixture.Lib;\npublic static class Refusing : Refused\n{\n}\n");
        await fixture.UpdateAndCompareAsync();

        fixture.Delete("FixtureLib/Refused.cs");
        await fixture.UpdateAndCompareAsync();
    }

    [Fact]
    public async Task ChangedConstant_ChangesTheRoutesThatUseIt()
    {
        fixture.Edit("FixtureWeb/Routes.cs", static _ => "namespace Fixture.Web;\npublic static class Routes\n{\n    public const string Orders = \"/update-orders\";\n}\n");
        fixture.Edit("FixtureWeb/OrderRoutes.cs", static _ => "using Microsoft.AspNetCore.Builder;\nnamespace Fixture.Web;\npublic static class OrderRoutes\n{\n    public static void Map(WebApplication app) => app.MapGet(Routes.Orders, () => \"x\");\n}\n");
        Assert.True((await fixture.UpdateAndCompareAsync()).EndpointsChanged);

        fixture.Edit("FixtureWeb/Routes.cs", static t => t.Replace("/update-orders", "/update-other", StringComparison.Ordinal));
        var update = await fixture.UpdateAndCompareAsync();

        Assert.True(update.EndpointsChanged);
        Assert.Contains(update.Patch!.Nodes, static n => n.Kind == NodeKind.Endpoint && n.Fqn.Contains("/update-other", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FixtureLib/FixtureLib.csproj", "FixtureLib.csproj changed")]
    [InlineData("FixtureLib/Globals.cs", "has global usings and changed")]
    [InlineData("FixtureLib/Patterns.cs", "a source generator may write something else")]
    public async Task WhatOnlyAnAnalysisCanTell_IsSaid_AndChangesNothing(string file, string reason)
    {
        fixture.Edit(file, t => Path.GetFileName(file) switch
        {
            "Globals.cs" => "global using System.Text;\n",
            "Patterns.cs" => "namespace Fixture.Lib;\npublic static partial class Patterns\n{\n    [System.Text.RegularExpressions.GeneratedRegex(\"a+\")]\n    private static partial System.Text.RegularExpressions.Regex A();\n}\n",
            _ => t + "\n",
        });

        var update = await fixture.UpdateAsync();

        Assert.Contains(reason, update.NeedsAnalysis, StringComparison.Ordinal);
        Assert.Null(update.Patch);
    }

    private const string Patterns = "FixtureLib/Patterns.cs";
    private const string PatternsCode =
        "namespace Fixture.Lib;\npublic static partial class Patterns\n{\n    [System.Text.RegularExpressions.GeneratedRegex(\"a+\")]\n    private static partial System.Text.RegularExpressions.Regex A();\n}\n";

    /// <summary>After a merge of hundreds of files the answer is mostly no, and it was said only when all of them had been read.</summary>
    [Fact]
    public async Task WhatAGeneratorReads_IsSaidBeforeAnyFileIsRead()
    {
        fixture.Edit(Shapes, static t => t + "\npublic class OneMore\n{\n}\n");
        fixture.Edit(Patterns, static _ => PatternsCode);
        var calls = new List<string>();

        var update = await GraphUpdater.ComputeAsync(CallsOf.Record(fixture.Store, calls), AnalysisOptions.Default);

        Assert.Contains("a source generator may write something else", update.NeedsAnalysis, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(IGraphStore.GetNodesInFilesAsync), calls);
    }

    [Fact]
    public async Task AFileWhoseOtherPartIsGenerated_NeedsAnAnalysis_UnlessOnlyABodyChanged()
    {
        fixture.Edit(Patterns, static _ => PatternsCode.Replace("}\n", "    public static int Count()\n    {\n        return 1;\n    }\n}\n", StringComparison.Ordinal));
        await fixture.AnalyzeAgainAsync();
        Assert.Single(await fixture.Store.GetDisclosuresAsync(DisclosureKinds.PartialType), static p => Path.GetFileName(p.FilePath) == "Patterns.cs");

        fixture.Edit(Patterns, static t => t.Replace("return 1;", "return 2;", StringComparison.Ordinal));
        Assert.Null((await GraphUpdater.ComputeAsync(fixture.Store, AnalysisOptions.Default)).NeedsAnalysis);

        fixture.Edit(Patterns, static t => t.Replace("int Count()", "long Count()", StringComparison.Ordinal));
        Assert.Contains("a source generator may write something else", (await fixture.UpdateAsync()).NeedsAnalysis, StringComparison.Ordinal);
    }

    /// <summary>A store that writes down what it is asked.</summary>
    public class CallsOf : System.Reflection.DispatchProxy
    {
        private IUpdatableGraphStore _store = null!;
        private List<string> _calls = null!;

        public static IUpdatableGraphStore Record(IUpdatableGraphStore store, List<string> calls)
        {
            var proxy = Create<IUpdatableGraphStore, CallsOf>();
            ((CallsOf)(object)proxy)._store = store;
            ((CallsOf)(object)proxy)._calls = calls;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            lock (_calls)
            {
                _calls.Add(targetMethod!.Name);
            }

            return targetMethod.Invoke(_store, args);
        }
    }

    [Fact]
    public async Task PatchForAnotherGraph_IsNotWritten()
    {
        fixture.Edit(Unused, static t => t + "\n");
        var update = await GraphUpdater.ComputeAsync(fixture.Store, AnalysisOptions.Default);

        Assert.False(await fixture.Store.ApplyAsync(update.Patch! with { LastAnalyzed = "another" }));
        Assert.True(await fixture.Store.ApplyAsync(update.Patch!));
    }

    /// <summary>A copy of the test solution, opened once; <see cref="StartOverAsync"/> brings back its files and its graph.</summary>
    public sealed class Solution : IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));
        private readonly Dictionary<string, string?> _touched = new(StringComparer.Ordinal);
        private MSBuildWorkspace _workspace = null!;
        private Microsoft.CodeAnalysis.Solution _clean = null!;
        private AnalysisSnapshot _cleanSnapshot = null!;

        public SqliteGraphStore Store { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            CopyDirectory(TestPaths.FixtureSolutionDirectory, _root);
            DotNet.Run("restore FixtureSolution.sln", _root);
            var first = await new RoslynSolutionAnalyzer().AnalyzeAsync(Path.Combine(_root, "FixtureSolution.sln"));
            _workspace = MSBuildWorkspace.Create();
            _clean = await _workspace.OpenSolutionAsync(Path.Combine(_root, "FixtureSolution.sln"));
            _cleanSnapshot = first;
        }

        public async Task DisposeAsync()
        {
            _workspace.Dispose();
            await Store.DisposeAsync();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        public async Task StartOverAsync()
        {
            foreach (string file in _touched.Keys.ToList())
            {
                PutBack(file);
            }

            _touched.Clear();
            if (Store is not null)
            {
                await Store.DisposeAsync();
            }

            Store = new SqliteGraphStore(Path.Combine(_root, "graph.db"));
            await Store.SaveAsync(_cleanSnapshot.Graph, _cleanSnapshot.Files, new Dictionary<string, string> { [MetaKeys.LastAnalyzed] = "first" });
            await Store.SaveProjectsAsync(_cleanSnapshot.Projects!);
        }

        /// <summary>Stores a new analysis of the files as they are now, with what the source generators write for them.</summary>
        public async Task AnalyzeAgainAsync()
        {
            var now = await SolutionAnalysisEngine.AnalyzeAsync(SolutionNow(), previous: null, warningSink: null, progress: null, CancellationToken.None);
            await Store.SaveAsync(now.Graph, now.Files, new Dictionary<string, string> { [MetaKeys.LastAnalyzed] = "again" });
            await Store.SaveProjectsAsync(_cleanSnapshot.Projects!);
        }

        public string Read(string file) => File.ReadAllText(PathOf(file)).Replace("\r\n", "\n", StringComparison.Ordinal);

        public void Edit(string file, Func<string, string> change)
        {
            string path = PathOf(file);
            Remember(file);
            string before = File.Exists(path) ? Read(file) : string.Empty;
            string after = change(before);
            Assert.NotEqual(before, after);
            File.WriteAllText(path, after);
        }

        public void Delete(string file)
        {
            Remember(file);
            File.Delete(PathOf(file));
        }

        public void PutBack(string file)
        {
            if (_touched[file] is { } text)
            {
                File.WriteAllText(PathOf(file), text);
            }
            else
            {
                File.Delete(PathOf(file));
            }
        }

        public async Task<GraphUpdate> UpdateAsync()
        {
            var update = await GraphUpdater.ComputeAsync(Store, AnalysisOptions.Default);
            if (update.Patch is { } patch)
            {
                Assert.True(await Store.ApplyAsync(patch));
            }

            return update;
        }

        public async Task<GraphUpdate> UpdateAndCompareAsync()
        {
            var update = await UpdateAsync();
            Assert.Null(update.NeedsAnalysis);
            var expected = await SolutionAnalysisEngine.AnalyzeAsync(SolutionNow(), previous: null, warningSink: null, progress: null, CancellationToken.None);
            AssertSame(expected.Graph, await Store.LoadGraphAsync());
            Assert.Equal(
                expected.Files.ToDictionary(static f => f.Path, static f => f.ContentHash).OrderBy(static f => f.Key, StringComparer.Ordinal),
                (await Store.GetFileHashesAsync()).OrderBy(static f => f.Key, StringComparer.Ordinal));
            Assert.Equal(expected.Stats with { DocumentsAnalyzed = 0, DocumentsSkipped = 0 }, update.Stats! with { DocumentsAnalyzed = 0, DocumentsSkipped = 0 });
            return update;
        }

        public async Task CompareWithReversedAsync()
        {
            var solution = SolutionNow();
            var reversed = solution;
            foreach (var document in solution.Projects.SelectMany(static p => p.Documents.Reverse()))
            {
                reversed = reversed.RemoveDocument(document.Id).AddDocument(DocumentId.CreateNewId(document.Project.Id), document.Name, await document.GetTextAsync(), filePath: document.FilePath);
            }

            var expected = await SolutionAnalysisEngine.AnalyzeAsync(solution, previous: null, warningSink: null, progress: null, CancellationToken.None);
            var actual = await SolutionAnalysisEngine.AnalyzeAsync(reversed, previous: null, warningSink: null, progress: null, CancellationToken.None);
            AssertSame(expected.Graph, actual.Graph);
        }

        private static void AssertSame(CodeGraph expected, CodeGraph actual)
        {
            static string Place(SymbolNode n) => $"{n.Fqn} at {Path.GetFileName(n.FilePath)}:{n.Span}";
            Assert.Empty(expected.Nodes.Select(Place).Except(actual.Nodes.Select(Place)));
            Assert.Equal(expected.Nodes.Select(static n => n.ToString()).Order(StringComparer.Ordinal), actual.Nodes.Select(static n => n.ToString()).Order(StringComparer.Ordinal));
            var names = expected.Nodes.Concat(actual.Nodes).DistinctBy(static n => n.Id).ToDictionary(static n => n.Id, static n => n.Fqn, StringComparer.Ordinal);
            string Row(RelationshipEdge e) => $"{names.GetValueOrDefault(e.SourceId, e.SourceId)} {e.Kind} {names.GetValueOrDefault(e.TargetId, e.TargetId)} at {Path.GetFileName(e.Location?.FilePath)}:{e.Location?.SpanStart}";
            Assert.Empty(expected.Edges.Select(Row).Except(actual.Edges.Select(Row)));
            Assert.Empty(actual.Edges.Select(Row).Except(expected.Edges.Select(Row)));
            Assert.Equal(expected.Edges.Select(static e => e.ToString()).Order(StringComparer.Ordinal), actual.Edges.Select(static e => e.ToString()).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Disclosures.Select(static d => d.ToString()).Order(StringComparer.Ordinal), actual.Disclosures.Select(static d => d.ToString()).Order(StringComparer.Ordinal));
            Assert.True(expected.FactsEqual(actual));
        }

        /// <summary>The opened solution with the touched files as they are on disk; opening it again for each check would take seconds.</summary>
        private Microsoft.CodeAnalysis.Solution SolutionNow()
        {
            var solution = _clean;
            foreach (string file in _touched.Keys)
            {
                string path = PathOf(file);
                var known = solution.GetDocumentIdsWithFilePath(path);
                if (!File.Exists(path))
                {
                    solution = known.Aggregate(solution, static (s, id) => s.RemoveDocument(id));
                    continue;
                }

                var text = SourceText.From(File.ReadAllText(path));
                if (known.Length > 0)
                {
                    solution = known.Aggregate(solution, (s, id) => s.WithDocumentText(id, text));
                    continue;
                }

                var project = solution.Projects.First(p => path.StartsWith(Path.GetDirectoryName(p.FilePath) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), text, filePath: path);
            }

            return solution;
        }

        private void Remember(string file) => _touched.TryAdd(file, File.Exists(PathOf(file)) ? File.ReadAllText(PathOf(file)) : null);

        private string PathOf(string file) => Path.Combine(_root, file.Replace('/', Path.DirectorySeparatorChar));

        private static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.EnumerateFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            }

            foreach (string folder in Directory.EnumerateDirectories(from).Where(static d => Path.GetFileName(d) is not ("bin" or "obj")))
            {
                CopyDirectory(folder, Path.Combine(to, Path.GetFileName(folder)));
            }
        }
    }
}
