using System.Linq;
using Slnmap.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// `analyze-ts --exclude &lt;glob&gt;` (repeatable) and `--exclude-tests` reach the extractor
/// as `--exclude` pairs, the summary says how many files were left out, the run records it for the
/// MCP listings — and with neither flag nothing new is sent, so an extractor that predates the
/// option keeps working. The real-extractor test runs THIS commit's src/slnmap-ts build through a
/// PATH shim (as CI's `npm link` does), never a published npm version.
/// </summary>
public sealed class AnalyzeTsExcludeTests
{
    private static readonly string FixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");

    private const string ArtifactWithExclusions = """
        {
          "schemaVersion": 2,
          "producer": "slnmap-ts",
          "producerVersion": "0.3.1",
          "project": { "root": ".", "tsconfig": "tsconfig.json" },
          "exclusions": {
            "patterns": ["src/legacy/**", "**/__tests__/**", "**/cypress/**"],
            "excludedFileCount": 3,
            "unmatchedPatterns": ["src/legacy/**", "**/cypress/**"]
          },
          "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
          "callSites": []
        }
        """;

    private const string ArtifactWithoutExclusions = """
        {
          "schemaVersion": 2,
          "producer": "slnmap-ts",
          "producerVersion": "0.3.1",
          "project": { "root": ".", "tsconfig": "tsconfig.json" },
          "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
          "callSites": []
        }
        """;

    // ---- pure helpers ------------------------------------------------------------------------

    [Fact]
    public void ExcludeGlobs_NothingAsked_IsEmpty()
    {
        Assert.Empty(TsArtifactFacts.ExcludeGlobs(null, excludeTests: false));
        Assert.Empty(TsArtifactFacts.ExcludeGlobs(["", "   "], excludeTests: false));
    }

    [Fact]
    public void ExcludeGlobs_UserGlobsFirst_TrimmedAndDeduplicated_ThenTheTestGlobs()
    {
        var globs = TsArtifactFacts.ExcludeGlobs([" src/legacy/** ", "src/legacy/**", "**/*.test.*"], excludeTests: true);

        Assert.Equal("src/legacy/**", globs[0]);
        Assert.Equal("**/*.test.*", globs[1]);
        Assert.Equal(globs.Count, globs.Distinct(StringComparer.Ordinal).Count());
        Assert.All(TsArtifactFacts.TestFileGlobs, g => Assert.Contains(g, globs));
        Assert.Equal(1 + TsArtifactFacts.TestFileGlobs.Count, globs.Count);
    }

    [Fact]
    public void Parse_ReadsExclusions_AndAnArtifactWithoutThem_StillParses()
    {
        var withExclusions = TsArtifactFacts.Parse(ArtifactWithExclusions);
        Assert.NotNull(withExclusions.Exclusions);
        Assert.Equal(3, withExclusions.Exclusions!.ExcludedFileCount);
        Assert.Equal(["src/legacy/**", "**/cypress/**"], withExclusions.Exclusions.UnmatchedPatterns);

        // A slnmap-ts that predates --exclude writes no 'exclusions' object.
        Assert.Null(TsArtifactFacts.Parse(ArtifactWithoutExclusions).Exclusions);
    }

    // ---- the CLI, against a recording fake extractor -----------------------------------------

    [Fact]
    public void WithoutExcludeFlags_NoExcludeArgumentReachesTheExtractor()
    {
        using var fake = FakeSlnmapTs.WritingRawArtifact(ArtifactWithoutExclusions);
        string db = TempDbPath();
        try
        {
            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--db", db], fake.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");
            var args = fake.RecordedArguments();
            Assert.NotNull(args);
            Assert.DoesNotContain("--exclude", args!);
            Assert.DoesNotContain("Excluded:", stdout, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(db);
        }
    }

    [Fact]
    public async Task ExcludeAndExcludeTests_ArePassedThrough_SummarizedAndRecorded()
    {
        using var fake = FakeSlnmapTs.WritingRawArtifact(ArtifactWithExclusions);
        string db = TempDbPath();
        try
        {
            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(
                ["analyze-ts", FixtureDir, "--exclude", "src/legacy/**", "--exclude-tests", "--db", db],
                fake.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");

            var args = fake.RecordedArguments()!;
            var expectedGlobs = TsArtifactFacts.ExcludeGlobs(["src/legacy/**"], excludeTests: true);
            var passedGlobs = args.Select((arg, i) => (arg, i)).Where(p => p.arg == "--exclude").Select(p => args[p.i + 1]).ToList();
            Assert.Equal(expectedGlobs, passedGlobs);

            Assert.Contains("Excluded:  3 file(s) not walked (--exclude-tests + 1 --exclude glob(s))", stdout, StringComparison.Ordinal);
            // A user glob that matched nothing is named; an unused built-in test glob is not.
            Assert.Contains("Note: --exclude 'src/legacy/**' matched no files", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("'**/cypress/**' matched no files", stdout, StringComparison.Ordinal);

            await using var store = new SqliteGraphStore(db);
            var meta = await store.GetMetaAsync();
            Assert.Equal("3", meta[MetaKeys.FrontendExcludedFiles]);
            Assert.Equal(string.Join('\n', expectedGlobs), meta[MetaKeys.FrontendExcludePatterns]);
        }
        finally
        {
            TryDelete(db);
        }
    }

    [Fact]
    public async Task APlainRun_ClearsTheLastRunsExclusions_AndKeepsTheRestOfTheGraph()
    {
        // analyze-ts updates the meta table in place, so "this run excluded nothing" has to remove
        // the last run's keys explicitly — otherwise the listings would keep claiming files were
        // left out of a graph that now has them all.
        using var fake = FakeSlnmapTs.WritingRawArtifact(ArtifactWithoutExclusions);
        string db = TempDbPath();
        try
        {
            var handler = SymbolNode.Create(NodeKind.Class, "OrdersHandler", "Shop.OrdersHandler", "OrdersHandler.cs", new SourceSpan(0, 10));
            await SeedAsync(db, handler, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetaKeys.FrontendExcludePatterns] = "**/__tests__/**\ne2e",
                [MetaKeys.FrontendExcludedFiles] = "3",
                [MetaKeys.LinkerLastRun] = "2026-01-01T00:00:00.0000000+00:00",
            });

            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(["analyze-ts", FixtureDir, "--db", db], fake.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");
            await using var store = new SqliteGraphStore(db);
            var meta = await store.GetMetaAsync();
            Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludePatterns));
            Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludedFiles));
            Assert.Equal("2026-01-01T00:00:00.0000000+00:00", meta[MetaKeys.LinkerLastRun]); // not this verb's to drop
            Assert.True(meta.ContainsKey(MetaKeys.FrontendLastAnalyzed));
            Assert.True((await store.LoadGraphAsync()).ContainsNode(handler.Id));
        }
        finally
        {
            TryDelete(db);
        }
    }

    [Fact]
    public async Task AnExcludeRun_WhoseExtractorReportsNoCount_RecordsThePatterns_AndDropsTheLastRunsCount()
    {
        // The count is the extractor's to report; an old count must not sit beside new patterns.
        using var fake = FakeSlnmapTs.WritingRawArtifact(ArtifactWithoutExclusions);
        string db = TempDbPath();
        try
        {
            await SeedAsync(db, node: null, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetaKeys.FrontendExcludePatterns] = "e2e",
                [MetaKeys.FrontendExcludedFiles] = "3",
            });

            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(
                ["analyze-ts", FixtureDir, "--exclude", "src/legacy/**", "--db", db], fake.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");
            Assert.Contains("Excluded:  unknown", stdout, StringComparison.Ordinal);
            await using var store = new SqliteGraphStore(db);
            var meta = await store.GetMetaAsync();
            Assert.Equal("src/legacy/**", meta[MetaKeys.FrontendExcludePatterns]);
            Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludedFiles));
        }
        finally
        {
            TryDelete(db);
        }
    }

    [Fact]
    public void AnExtractorThatPredatesExclude_GetsACorrectiveHint()
    {
        using var fake = FakeSlnmapTs.FailingWith("slnmap-ts: unknown option '--exclude'\n");
        string db = TempDbPath();
        try
        {
            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(
                ["analyze-ts", FixtureDir, "--exclude-tests", "--db", db],
                fake.PathPrependedEnvironment());

            Assert.Equal(1, exit);
            Assert.Contains("slnmap-ts extraction failed.", stderr, StringComparison.Ordinal);
            Assert.Contains("This slnmap-ts predates --exclude.", stderr, StringComparison.Ordinal);
            Assert.False(File.Exists(db), "a failed extraction must not ingest anything");
            _ = stdout;
        }
        finally
        {
            TryDelete(db);
        }
    }

    // ---- the CLI, against this commit's real extractor ---------------------------------------

    [Fact]
    public async Task RealExtractor_ExcludeTests_LeavesTestCodeOutOfTheGraph_AndAPlainRunPutsItBack()
    {
        string root = WriteFrontendProject();
        using var extractor = LocalSlnmapTs.Create();
        string db = TempDbPath();
        try
        {
            var excluded = AnalyzeTsCommandTests.RunCli(["analyze-ts", root, "--exclude-tests", "--db", db], extractor.PathPrependedEnvironment());
            Assert.True(excluded.ExitCode == 0, $"{excluded.Stdout}\n{excluded.Stderr}");
            Assert.Contains("Excluded:  2 file(s) not walked (--exclude-tests)", excluded.Stdout, StringComparison.Ordinal);

            await using (var store = new SqliteGraphStore(db))
            {
                var nodes = (await store.LoadGraphAsync()).Nodes
                    .Where(n => n.Kind is NodeKind.FrontendCallSite or NodeKind.UnresolvedCallSite)
                    .ToList();
                Assert.Equal(3, nodes.Count); // the three call sites in src/services/ordersService.ts
                Assert.All(nodes, n => Assert.Contains("src/services/ordersService.ts", n.Fqn, StringComparison.Ordinal));
                Assert.Equal("2", (await store.GetMetaAsync())[MetaKeys.FrontendExcludedFiles]);
            }

            var plain = AnalyzeTsCommandTests.RunCli(["analyze-ts", root, "--db", db], extractor.PathPrependedEnvironment());
            Assert.True(plain.ExitCode == 0, $"{plain.Stdout}\n{plain.Stderr}");
            Assert.DoesNotContain("Excluded:", plain.Stdout, StringComparison.Ordinal);

            await using (var store = new SqliteGraphStore(db))
            {
                var nodes = (await store.LoadGraphAsync()).Nodes
                    .Where(n => n.Kind is NodeKind.FrontendCallSite or NodeKind.UnresolvedCallSite)
                    .ToList();
                Assert.Equal(5, nodes.Count);
                Assert.Contains(nodes, n => n.Fqn.Contains("src/services/__tests__/ordersService.test.ts", StringComparison.Ordinal));
                Assert.Contains(nodes, n => n.Fqn.Contains("e2e/orders.spec.ts", StringComparison.Ordinal));

                // Each run states its own exclusions: this one excluded nothing.
                var meta = await store.GetMetaAsync();
                Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludedFiles));
                Assert.False(meta.ContainsKey(MetaKeys.FrontendExcludePatterns));
            }
        }
        finally
        {
            TryDelete(db);
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RealExtractor_UserGlobs_DirectoryFormAndUnmatchedNote()
    {
        string root = WriteFrontendProject();
        using var extractor = LocalSlnmapTs.Create();
        string db = TempDbPath();
        try
        {
            var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(
                ["analyze-ts", root, "--exclude", "e2e", "--exclude", "src/legacy/**", "--db", db],
                extractor.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");
            Assert.Contains("Frontend:  2 call sites resolved, 2 unresolved", stdout, StringComparison.Ordinal);
            Assert.Contains("Excluded:  1 file(s) not walked (2 --exclude glob(s))", stdout, StringComparison.Ordinal);
            Assert.Contains("Note: --exclude 'src/legacy/**' matched no files", stdout, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(db);
            TryDeleteDirectory(root);
        }
    }

    /// <summary>A small app: three call sites in a service (two resolved, one built from a
    /// parameter), a Jest mock in __tests__ and a Playwright-style request in an e2e spec — the
    /// two kinds of test code found dominating a real frontend's unresolved list.</summary>
    private static string WriteFrontendProject()
    {
        string root = Path.Combine(Path.GetTempPath(), $"slnmap-ts-exclude-{Guid.NewGuid():N}");
        var files = new Dictionary<string, string>
        {
            ["tsconfig.json"] = """
                {
                  "compilerOptions": { "target": "ES2020", "module": "ESNext", "moduleResolution": "Bundler", "strict": true },
                  "include": ["src", "e2e"]
                }
                """,
            ["src/services/apiClient.ts"] = """
                import axios from 'axios';
                const apiClient = axios.create({ baseURL: '/api' });
                export default apiClient;
                """,
            ["src/services/ordersService.ts"] = """
                import apiClient from './apiClient';
                export const listOrders = () => apiClient.get('/orders');
                export const getOrder = (id: string) => apiClient.get(`/orders/${id}`);
                export const getAnything = (path: string) => apiClient.get(path);
                """,
            ["src/services/__tests__/ordersService.test.ts"] = """
                const mockClient = { get: (_url: string) => Promise.resolve(null) };
                export const run = () => mockClient.get('/orders');
                """,
            ["e2e/orders.spec.ts"] = """
                export async function ordersLoad(request: any) {
                  return request.get('/api/orders');
                }
                """,
        };

        foreach (var (relative, content) in files)
        {
            string full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return root;
    }

    private static string TempDbPath() => Path.Combine(Path.GetTempPath(), $"slnmap-ts-exclude-{Guid.NewGuid():N}.db");

    /// <summary>A graph as an earlier `analyze` + `analyze-ts --exclude` left it.</summary>
    private static async Task SeedAsync(string db, SymbolNode? node, IReadOnlyDictionary<string, string> meta)
    {
        var graph = new CodeGraph();
        if (node is not null)
        {
            graph.AddNode(node);
        }

        await using var store = new SqliteGraphStore(db);
        await store.SaveAsync(graph, [], meta);
    }

    private static void TryDelete(string path)
    {
        foreach (string file in new[] { path, path + "-wal", path + "-shm" })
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }
}

/// <summary>
/// A `slnmap-ts` PATH shim running THIS repo's built extractor (src/slnmap-ts/dist/cli.js), so a
/// test exercises the code in this commit regardless of what is published on npm or linked
/// globally — the same reason CI runs `npm link`, without touching the machine's global state.
/// </summary>
public sealed class LocalSlnmapTs : IDisposable
{
    private readonly string _directory;

    private LocalSlnmapTs(string directory) => _directory = directory;

    public static LocalSlnmapTs Create()
    {
        string cliJs = Path.Combine(TestPaths.RepoRoot, "src", "slnmap-ts", "dist", "cli.js");
        Assert.True(File.Exists(cliJs), $"slnmap-ts not built at {cliJs} — run `npm run build` in src/slnmap-ts.");

        string directory = Path.Combine(Path.GetTempPath(), $"slnmap-ts-local-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "slnmap-ts.cmd"), $"@echo off\r\nnode \"{cliJs}\" %*\r\n");

        string unixShimPath = Path.Combine(directory, "slnmap-ts");
        File.WriteAllText(unixShimPath, $"#!/bin/sh\nexec node \"{cliJs}\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                unixShimPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return new LocalSlnmapTs(directory);
    }

    public IReadOnlyDictionary<string, string?> PathPrependedEnvironment()
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return new Dictionary<string, string?> { ["PATH"] = _directory + Path.PathSeparator + path };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }
}
