using System.Linq;
using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The React/TypeScript structure (module imports, hook usage, component renders) in the graph:
/// the artifact's additive <c>structure</c> section is validated and turned into nodes and edges,
/// an artifact without it still loads, and — against this commit's real extractor and a small demo
/// app — <c>find_symbol</c>, <c>find_usages</c>, <c>get_dependencies</c> and <c>impact_analysis</c>
/// answer "who renders this component / uses this hook / imports this file".
/// </summary>
public sealed class FrontendStructureTests
{
    private static readonly string FixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "react-fixture");

    private const string LegacyArtifact = """
        {
          "schemaVersion": 2, "producer": "slnmap-ts", "producerVersion": "0.3.1",
          "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
          "callSites": []
        }
        """;

    private static string ArtifactWithStructure(string structure) => $$"""
        {
          "schemaVersion": 2, "producer": "slnmap-ts", "producerVersion": "0.3.1",
          "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
          "callSites": [],
          "structure": {{structure}}
        }
        """;

    private const string SmallStructure = """
        {
          "modules": ["src/a.tsx", "src/b.ts"],
          "symbols": [
            { "kind": "component", "name": "A", "fqn": "src/a.tsx#A", "file": "src/a.tsx", "line": 1, "column": 1, "spanStart": 0, "spanEnd": 10, "exported": true },
            { "kind": "hook", "name": "useB", "fqn": "src/b.ts#useB", "file": "src/b.ts", "line": 1, "column": 1, "spanStart": 0, "spanEnd": 10, "exported": false }
          ],
          "edges": [
            { "kind": "usesHook", "from": "src/a.tsx#A", "to": "src/b.ts#useB", "file": "src/a.tsx", "line": 3, "spanStart": 30 },
            { "kind": "imports", "from": "src/a.tsx", "to": "src/b.ts", "file": "src/a.tsx", "line": 1, "spanStart": 0 },
            { "kind": "futureKind", "from": "src/a.tsx", "to": "src/b.ts", "file": "src/a.tsx", "line": 1, "spanStart": 0 },
            { "kind": "renders", "from": "src/a.tsx#A", "to": "src/nowhere.tsx#Missing", "file": "src/a.tsx", "line": 4, "spanStart": 40 }
          ],
          "unresolved": [
            { "category": "dynamic-component", "reason": "'Icon' is a parameter", "file": "src/a.tsx", "line": 5, "column": 6, "spanStart": 50, "spanEnd": 54 }
          ],
          "stats": { "modules": 2, "components": 1, "hooks": 1, "unresolvedCount": 1, "byCategory": { "dynamic-component": 1 } }
        }
        """;

    // ---- the artifact ------------------------------------------------------------------------

    [Fact]
    public void AnArtifactWithoutAStructureSection_StillLoads_AndBuildsOnlyCallSiteNodes()
    {
        var artifact = TsArtifactFacts.Parse(LegacyArtifact);

        Assert.Null(artifact.Structure);
        Assert.Empty(TsArtifactFacts.BuildNodes(artifact, Path.GetTempPath()));
        Assert.Equal(TsArtifactFacts.NodeKinds, TsArtifactFacts.NodeKindsFor(artifact));
        Assert.All(TsArtifactFacts.BuildStructureEdges(artifact, Path.GetTempPath()).Values, Assert.Empty);
    }

    [Fact]
    public void TheStructureSection_BecomesModuleComponentHookAndUnresolvedNodes()
    {
        string root = Path.Combine(Path.GetTempPath(), "frontend-root");
        var artifact = TsArtifactFacts.Parse(ArtifactWithStructure(SmallStructure));

        var nodes = TsArtifactFacts.BuildNodes(artifact, root);

        var module = Assert.Single(nodes, n => n.Kind == NodeKind.FrontendModule && n.Fqn == "src/a.tsx");
        Assert.Equal("a.tsx", module.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "src", "a.tsx")), module.FilePath);

        var component = Assert.Single(nodes, n => n.Kind == NodeKind.FrontendComponent);
        Assert.Equal("src/a.tsx#A", component.Fqn);
        Assert.Equal("A", component.Name);
        Assert.Equal("exported", component.MemberFlags);
        Assert.Equal(new SourceSpan(0, 10), component.Span);

        var hook = Assert.Single(nodes, n => n.Kind == NodeKind.FrontendHook);
        Assert.Equal("src/b.ts#useB", hook.Fqn);
        Assert.Null(hook.MemberFlags);

        var unresolved = Assert.Single(nodes, n => n.Kind == NodeKind.UnresolvedReference);
        Assert.Equal("dynamic-component src/a.tsx:5:6", unresolved.Fqn);
        Assert.Equal("dynamic-component: 'Icon' is a parameter", unresolved.Name);

        Assert.Equal(TsArtifactFacts.NodeKinds.Concat(TsArtifactFacts.StructureNodeKinds), TsArtifactFacts.NodeKindsFor(artifact));
    }

    [Fact]
    public void StructureEdges_AreGroupedPerKind_LocatedAtTheReference_AndSkipUnknownKindsAndEndpoints()
    {
        string root = Path.Combine(Path.GetTempPath(), "frontend-root");
        var artifact = TsArtifactFacts.Parse(ArtifactWithStructure(SmallStructure));

        var edges = TsArtifactFacts.BuildStructureEdges(artifact, root);

        Assert.Equal(TsArtifactFacts.StructureEdgeKinds.Order(), edges.Keys.Order());
        var uses = Assert.Single(edges[RelationshipKind.UsesHook]);
        Assert.Equal(SymbolNode.CreateId(NodeKind.FrontendComponent, "src/a.tsx#A"), uses.SourceId);
        Assert.Equal(SymbolNode.CreateId(NodeKind.FrontendHook, "src/b.ts#useB"), uses.TargetId);
        Assert.Equal(new EdgeLocation(Path.GetFullPath(Path.Combine(root, "src", "a.tsx")), 30), uses.Location);
        var import = Assert.Single(edges[RelationshipKind.Imports]);
        Assert.Equal(SymbolNode.CreateId(NodeKind.FrontendModule, "src/a.tsx"), import.SourceId);
        Assert.Empty(edges[RelationshipKind.Renders]); // its target is not a node of the section
        Assert.Empty(edges[RelationshipKind.ReExports]);
    }

    [Theory]
    [InlineData("""{ "modules": ["a.ts"], "symbols": [], "edges": [] }""", "'modules', 'symbols', 'edges' and 'unresolved'")]
    [InlineData("""{ "modules": [""], "symbols": [], "edges": [], "unresolved": [] }""", "structure.modules[0]")]
    [InlineData("""{ "modules": [], "symbols": [{ "kind": "widget", "name": "W", "fqn": "a#W", "file": "a.ts" }], "edges": [], "unresolved": [] }""", "unrecognized kind 'widget'")]
    [InlineData("""{ "modules": [], "symbols": [], "edges": [{ "kind": "renders", "from": "a#A", "file": "a.ts" }], "unresolved": [] }""", "structure.edges[0]")]
    [InlineData("""{ "modules": [], "symbols": [], "edges": [], "unresolved": [{ "category": "dynamic-hook", "file": "a.ts" }] }""", "structure.unresolved[0]")]
    public void AMalformedStructureSection_IsACleanError(string structure, string expected)
    {
        var e = Assert.Throws<TsArtifactException>(() => TsArtifactFacts.Parse(ArtifactWithStructure(structure)));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    // ---- the CLI with a fake extractor -------------------------------------------------------

    [Fact]
    public async Task NoStructure_IsSentToTheExtractorOnlyWhenAsked_AndAnArtifactWithoutStructureKeepsWhatTheGraphHolds()
    {
        string db = TempDbPath();
        try
        {
            await CreateAnalyzedDbAsync(db);

            using (var withStructure = FakeSlnmapTs.WritingRawArtifact(ArtifactWithStructure(SmallStructure)))
            {
                var run = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--db", db], withStructure.PathPrependedEnvironment());
                Assert.True(run.ExitCode == 0, $"{run.Stdout}\n{run.Stderr}");
                Assert.DoesNotContain("--no-structure", withStructure.RecordedArguments()!);
                Assert.Contains("Structure: 2 modules, 1 components, 1 hooks; 1 import, 0 render, 1 hook-use edges, 1 unresolved", run.Stdout, StringComparison.Ordinal);
            }

            await using (var store = new SqliteGraphStore(db))
            {
                var graph = await store.LoadGraphAsync();
                Assert.Equal(2, graph.Nodes.Count(n => n.Kind == NodeKind.FrontendModule));
                Assert.Equal(2, graph.Edges.Count(e => e.Kind is RelationshipKind.Imports or RelationshipKind.UsesHook));
                Assert.Equal("1", (await store.GetMetaAsync())[MetaKeys.FrontendStructureUnresolved]);
            }

            using (var without = FakeSlnmapTs.WritingRawArtifact(LegacyArtifact))
            {
                var run = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--no-structure", "--db", db], without.PathPrependedEnvironment());
                Assert.True(run.ExitCode == 0, $"{run.Stdout}\n{run.Stderr}");
                Assert.Contains("--no-structure", without.RecordedArguments()!);
                Assert.DoesNotContain("Structure:", run.Stdout, StringComparison.Ordinal);
            }

            await using (var store = new SqliteGraphStore(db))
            {
                var graph = await store.LoadGraphAsync();
                Assert.Equal(2, graph.Nodes.Count(n => n.Kind == NodeKind.FrontendModule));
                Assert.Equal(2, graph.Edges.Count(e => e.Kind is RelationshipKind.Imports or RelationshipKind.UsesHook));
            }
        }
        finally
        {
            TryDelete(db);
        }
    }

    [Fact]
    public void FilesAFrameworkGenerated_AreDropped_WithTheirEdgesAndCounts()
    {
        const string structure = """
            {
              "modules": ["src/app/page.tsx", ".next/types/validator.ts", "apps/web/.next/types/routes.ts", "src/my.next/a.ts"],
              "symbols": [
                { "kind": "component", "name": "Page", "fqn": "src/app/page.tsx#Page", "file": "src/app/page.tsx", "line": 1, "column": 1, "spanStart": 0, "spanEnd": 10, "exported": true }
              ],
              "edges": [
                { "kind": "imports", "from": ".next/types/validator.ts", "to": "src/app/page.tsx", "file": ".next/types/validator.ts", "line": 3, "spanStart": 30 },
                { "kind": "imports", "from": "src/my.next/a.ts", "to": "src/app/page.tsx", "file": "src/my.next/a.ts", "line": 1, "spanStart": 0 }
              ],
              "unresolved": [
                { "category": "dynamic-import", "reason": "generated", "file": ".next/types/validator.ts", "line": 5, "column": 6, "spanStart": 50, "spanEnd": 54 }
              ],
              "stats": { "modules": 4, "components": 1, "hooks": 0, "unresolvedCount": 1, "byCategory": { "dynamic-import": 1 } }
            }
            """;

        var parsed = TsArtifactFacts.Parse(ArtifactWithStructure(structure)).Structure!;

        Assert.Equal(["src/app/page.tsx", "src/my.next/a.ts"], parsed.Modules!);
        Assert.Equal("src/my.next/a.ts", Assert.Single(parsed.Edges!).From);
        Assert.Empty(parsed.Unresolved!);
        Assert.Equal(2, parsed.Stats!.Modules);
        Assert.Equal(0, parsed.Stats.UnresolvedCount);
    }

    // ---- the real extractor on a demo app, through the tools ---------------------------------

    [Fact]
    public async Task RealExtractor_DemoApp_AnswersRenderHookAndImportQuestionsThroughTheExistingTools()
    {
        string db = TempDbPath();
        try
        {
            await CreateAnalyzedDbAsync(db);
            using (var extractor = LocalSlnmapTs.Create())
            {
                var run = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--db", db, "--verbose"], extractor.PathPrependedEnvironment());
                Assert.True(run.ExitCode == 0, $"{run.Stdout}\n{run.Stderr}");
                Assert.Contains("Structure: 11 modules, 7 components, 2 hooks; 12 import, 5 render, 3 hook-use edges, 4 unresolved", run.Stdout, StringComparison.Ordinal);
            }

            await using var store = new SqliteGraphStore(db);
            var queries = new SlnmapQueries(store);

            var byKind = (await store.LoadGraphAsync()).Nodes.GroupBy(n => n.Kind).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(11, byKind[NodeKind.FrontendModule]);
            Assert.Equal(4, byKind[NodeKind.UnresolvedReference]);

            // find_symbol: components and hooks are symbols, filterable by kind.
            string found = await queries.FindSymbolAsync("OrderRow", "FrontendComponent", 0, default);
            Assert.Contains("[FrontendComponent] src/features/orders/OrderRow.tsx#OrderRow", found, StringComparison.Ordinal);
            string unresolved = await queries.FindSymbolAsync("dynamic-", "UnresolvedReference", 0, default);
            Assert.Contains("3 match(es)", unresolved, StringComparison.Ordinal); // two components, one import()

            // find_usages: who renders it — file:line of the JSX tag, however it was imported.
            string renders = await queries.FindUsagesAsync("src/features/orders/OrderRow.tsx#OrderRow", false, 0, default);
            Assert.Contains("1 usage(s)", renders, StringComparison.Ordinal);
            Assert.Contains("[FrontendComponent] src/features/orders/OrderList.tsx#OrderList", renders, StringComparison.Ordinal);
            Assert.Contains("OrderList.tsx:11 [renders]", renders, StringComparison.Ordinal);

            // ...through a barrel and a path alias: OrdersPage renders OrderList, imported from the barrel.
            string viaBarrel = await queries.FindUsagesAsync("src/features/orders/OrderList.tsx#OrderList", false, 0, default);
            Assert.Contains("[FrontendComponent] src/pages/OrdersPage.tsx#OrdersPage", viaBarrel, StringComparison.Ordinal);
            Assert.Contains("OrdersPage.tsx:9 [renders]", viaBarrel, StringComparison.Ordinal);

            // who uses this hook (a call through the hooks barrel)
            string hookUsers = await queries.FindUsagesAsync("src/hooks/useCustomers.ts#useCustomers", false, 0, default);
            Assert.Contains("2 usage(s)", hookUsers, StringComparison.Ordinal);
            Assert.Contains("src/hooks/useOrders.ts#useOrders", hookUsers, StringComparison.Ordinal);
            Assert.Contains("src/pages/OrdersPage.tsx#OrdersPage", hookUsers, StringComparison.Ordinal);
            Assert.Contains("[uses-hook]", hookUsers, StringComparison.Ordinal);

            // who imports this module: the barrel re-exports it, the barrel's importers import the barrel
            string importers = await queries.FindUsagesAsync("src/hooks/useOrders.ts", false, 0, default);
            Assert.Contains("[FrontendModule] src/hooks/index.ts", importers, StringComparison.Ordinal);
            Assert.Contains("[re-exports]", importers, StringComparison.Ordinal);
            string barrelImporters = await queries.FindUsagesAsync("src/hooks/index.ts", false, 0, default);
            Assert.Contains("src/features/orders/OrderList.tsx", barrelImporters, StringComparison.Ordinal);
            Assert.Contains("src/pages/OrdersPage.tsx", barrelImporters, StringComparison.Ordinal);
            Assert.Contains("[imports]", barrelImporters, StringComparison.Ordinal);

            // get_dependencies: what a page renders and which hooks it calls
            string deps = await queries.GetDependenciesAsync("src/pages/OrdersPage.tsx#OrdersPage", "outgoing", 1, 0, default);
            Assert.Contains("Renders (2):", deps, StringComparison.Ordinal);
            Assert.Contains("[FrontendComponent] src/components/Layout.tsx#Layout", deps, StringComparison.Ordinal);
            Assert.Contains("UsesHook (1):", deps, StringComparison.Ordinal);

            // impact_analysis: changing the leaf hook reaches the components that use it, and their parents
            string impact = await queries.ImpactAnalysisAsync("src/hooks/useCustomers.ts#useCustomers", default);
            Assert.Contains("(frontend)", impact, StringComparison.Ordinal);
            Assert.Contains("[FrontendHook] src/hooks/useOrders.ts#useOrders @depth 1", impact, StringComparison.Ordinal);
            Assert.Contains("[FrontendComponent] src/pages/OrdersPage.tsx#OrdersPage @depth 1", impact, StringComparison.Ordinal);
            Assert.Contains("[FrontendComponent] src/features/orders/OrderList.tsx#OrderList @depth 2", impact, StringComparison.Ordinal);
            Assert.Contains("[FrontendComponent] src/App.tsx#App @depth 2", impact, StringComparison.Ordinal);

            // ...and a file's importers, through the barrel
            string fileImpact = await queries.ImpactAnalysisAsync("src/features/orders/OrderRow.tsx", default);
            Assert.Contains("[FrontendModule] src/features/orders/index.ts @depth 1", fileImpact, StringComparison.Ordinal);
            Assert.Contains("[FrontendModule] src/pages/OrdersPage.tsx @depth 2", fileImpact, StringComparison.Ordinal);

            // a second run replaces the structure rather than doubling it
            using var again = LocalSlnmapTs.Create();
            var rerun = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--db", db], again.PathPrependedEnvironment());
            Assert.True(rerun.ExitCode == 0, $"{rerun.Stdout}\n{rerun.Stderr}");
            var graph = await store.LoadGraphAsync();
            Assert.Equal(11, graph.Nodes.Count(n => n.Kind == NodeKind.FrontendModule));
            Assert.Equal(5, graph.Edges.Count(e => e.Kind == RelationshipKind.Renders));
        }
        finally
        {
            TryDelete(db);
        }
    }

    private static async Task CreateAnalyzedDbAsync(string db)
    {
        await using var store = new SqliteGraphStore(db);
        await store.InitializeAsync();
        await store.SaveAsync(
            new CodeGraph(),
            [],
            new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = DateTimeOffset.UtcNow.ToString("O") });
    }

    private static string TempDbPath() => Path.Combine(Path.GetTempPath(), $"slnmap-structure-{Guid.NewGuid():N}.db");

    private static void TryDelete(string db)
    {
        foreach (string file in new[] { db, db + "-wal", db + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // Best-effort cleanup of a temp file.
            }
        }
    }
}
