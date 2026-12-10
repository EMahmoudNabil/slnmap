using System.Diagnostics;
using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Graph provenance through the real CLI: `analyze` records the commit of the repository containing
/// the solution, `analyze-ts` that of the frontend root (each records nothing — dropping its earlier
/// record — outside one), and `status` prints what was recorded, flagged when HEAD has moved since.
/// </summary>
public sealed class GraphProvenanceCliTests : IDisposable
{
    private const string FakeSha = "1111111111111111111111111111111111111111";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-provenance-cli", Guid.NewGuid().ToString("N"));

    public GraphProvenanceCliTests() => Directory.CreateDirectory(_root);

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
    public async Task Analyze_InsideAGitCheckout_RecordsItsHead()
    {
        DotNet.Run($"restore \"{TestPaths.FixtureSolution}\"", TestPaths.RepoRoot);
        var expected = await new GitCommandReader().ReadAsync(TestPaths.FixtureSolutionDirectory, includeDirty: false);
        string db = Path.Combine(_root, "graph.db");

        var (exit, stdout, stderr) = RunCli("analyze", TestPaths.FixtureSolution, "--db", db);
        Assert.True(exit == 0, $"analyze failed: {stdout}\n{stderr}");

        // The summary also states how much memory the run needed — the format only; the figure is
        // this machine's (CliFormat.PeakMemory is tested on fixed numbers).
        Assert.Matches(@"(?m)^Memory:    \d+(\.\d)? (GB|MB|KB) (peak|at the end)", stdout);

        var meta = await ReadMetaAsync(db);
        var recorded = GraphProvenance.Read(meta, ProvenanceSide.Backend);
        if (expected is null)
        {
            Assert.Null(recorded); // a source drop or no git here: silence
            return;
        }

        Assert.NotNull(recorded);
        Assert.Equal(expected.Commit, recorded.Commit);
        Assert.Equal(expected.Branch, recorded.Branch);
        Assert.Equal(expected.RepoRoot, recorded.RepoRoot);
        if (meta.TryGetValue(MetaKeys.GitDirty, out var dirty))
        {
            Assert.Contains(dirty, new[] { "true", "false" });
        }

        // Recorded at the current HEAD, so status shows it unflagged.
        var status = RunCli("status", "--db", db);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains($"Backend commit: {expected.ShortCommit} on {expected.Branch ?? "detached HEAD"}", status.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("HEAD is now", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Analyze_OutsideAnyRepository_RecordsNothing_AndDropsAnEarlierRecord()
    {
        string solution = CopyFixtureSolution();
        if (GraphProvenanceTests.IsInsideGitWorkTree(solution))
        {
            return; // this machine's temp directory sits inside a repository
        }

        DotNet.Run($"restore \"{solution}\"", Path.GetDirectoryName(solution)!);
        string db = Path.Combine(_root, "graph.db");

        // An earlier run recorded both producers; this one runs where git has nothing to say.
        var earlier = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphProvenance.Write(earlier, ProvenanceSide.Backend, new GitProvenance(TestPaths.RepoRoot, FakeSha, "main", Dirty: false));
        GraphProvenance.Write(earlier, ProvenanceSide.Frontend, new GitProvenance(TestPaths.RepoRoot, FakeSha, "main", Dirty: false));
        await using (var seed = new SqliteGraphStore(db))
        {
            await seed.SaveAsync(new CodeGraph(), [], earlier);
        }

        var (exit, stdout, stderr) = RunCli("analyze", solution, "--db", db);

        Assert.True(exit == 0, $"analyze failed: {stdout}\n{stderr}");
        var meta = await ReadMetaAsync(db);
        Assert.Null(GraphProvenance.Read(meta, ProvenanceSide.Backend));
        Assert.DoesNotContain(meta.Keys, static k => k.StartsWith("git_", StringComparison.Ordinal));
        Assert.NotNull(GraphProvenance.Read(meta, ProvenanceSide.Frontend)); // analyze-ts's record is not analyze's to drop

        var status = RunCli("status", "--db", db);
        Assert.DoesNotContain("Backend commit:", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnalyzeTs_OutsideAnyRepository_DropsTheFrontendRecord_AndKeepsTheBackends()
    {
        // analyze-ts writes the meta table in place rather than rebuilding it, so the frontend record
        // an earlier run left must be removed explicitly when this run has none.
        string frontendRoot = Path.Combine(_root, "web");
        Directory.CreateDirectory(frontendRoot);
        File.WriteAllText(Path.Combine(frontendRoot, "tsconfig.json"), "{}");
        if (GraphProvenanceTests.IsInsideGitWorkTree(frontendRoot))
        {
            return; // this machine's temp directory sits inside a repository
        }

        string db = Path.Combine(_root, "graph.db");
        var earlier = new Dictionary<string, string>(StringComparer.Ordinal);
        var backend = new GitProvenance(TestPaths.RepoRoot, FakeSha, "main", Dirty: false);
        GraphProvenance.Write(earlier, ProvenanceSide.Backend, backend);
        GraphProvenance.Write(earlier, ProvenanceSide.Frontend, new GitProvenance(TestPaths.RepoRoot, FakeSha, "develop", Dirty: true));
        var analyzed = new CodeGraph(); // status reports an empty graph as an error
        analyzed.AddNode(SymbolNode.Create(NodeKind.Class, "Order", "Shop.Order", "Order.cs"));
        await using (var seed = new SqliteGraphStore(db))
        {
            await seed.SaveAsync(analyzed, [], earlier);
        }

        using var extractor = FakeSlnmapTs.WritingRawArtifact("""
            {
              "schemaVersion": 2,
              "producer": "slnmap-ts",
              "producerVersion": "0.3.1",
              "project": { "root": ".", "tsconfig": "tsconfig.json" },
              "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
              "callSites": []
            }
            """);
        var (exit, stdout, stderr) = AnalyzeTsCommandTests.RunCli(["analyze-ts", frontendRoot, "--db", db], extractor.PathPrependedEnvironment());

        Assert.True(exit == 0, $"analyze-ts failed: {stdout}\n{stderr}");
        var meta = await ReadMetaAsync(db);
        Assert.Null(GraphProvenance.Read(meta, ProvenanceSide.Frontend));
        Assert.DoesNotContain(meta.Keys, static k => k.StartsWith("frontend_git_", StringComparison.Ordinal));
        Assert.Equal(backend, GraphProvenance.Read(meta, ProvenanceSide.Backend)); // analyze's record is not analyze-ts's to drop

        var status = RunCli("status", "--db", db);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("Backend commit:", status.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Frontend commit:", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_PrintsBothRecords_AndFlagsAMovedHead()
    {
        // The backend repository is gone (HEAD unreadable): the record is shown alone. The frontend
        // was recorded in this checkout at a commit it is not on: flagged when git can tell.
        string vanishedRepo = Path.Combine(_root, "moved-away");
        string db = await SeedAsync(
            new GitProvenance(vanishedRepo, "0123456789abcdef0123456789abcdef01234567", "feature/orders", Dirty: true),
            new GitProvenance(TestPaths.RepoRoot, FakeSha, Branch: null, Dirty: false));

        var (exit, stdout, stderr) = RunCli("status", "--db", db);

        Assert.True(exit == 0, $"status failed: {stdout}\n{stderr}");
        string backendLine = Assert.Single(stdout.Split('\n'), static l => l.StartsWith("Backend commit:", StringComparison.Ordinal)).TrimEnd('\r');
        Assert.Equal("Backend commit: 0123456789ab on feature/orders (dirty)", backendLine);

        string frontendLine = Assert.Single(stdout.Split('\n'), static l => l.StartsWith("Frontend commit:", StringComparison.Ordinal)).TrimEnd('\r');
        Assert.StartsWith("Frontend commit: 111111111111 on detached HEAD", frontendLine, StringComparison.Ordinal);
        var head = await new GitCommandReader().ReadAsync(TestPaths.RepoRoot, includeDirty: false);
        if (head is not null)
        {
            Assert.EndsWith($"HEAD is now {head.Describe()}; results may be stale, re-run 'slnmap analyze-ts'", frontendLine, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Status_NothingRecorded_PrintsNoCommitLines()
    {
        string db = await SeedAsync(backend: null, frontend: null);

        var (exit, stdout, _) = RunCli("status", "--db", db);

        Assert.Equal(0, exit);
        Assert.Contains("Last analyzed:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Backend commit:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Frontend commit:", stdout, StringComparison.Ordinal);
    }

    private async Task<string> SeedAsync(GitProvenance? backend, GitProvenance? frontend)
    {
        string db = Path.Combine(_root, $"seed-{Guid.NewGuid():N}.db");
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.SolutionPath] = Path.Combine(_root, "Shop.sln"),
            [MetaKeys.LastAnalyzed] = "2026-12-01T00:00:00.0000000+00:00",
        };
        GraphProvenance.Write(meta, ProvenanceSide.Backend, backend);
        GraphProvenance.Write(meta, ProvenanceSide.Frontend, frontend);
        var graph = new CodeGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Order", "Shop.Order", "Order.cs"));
        await using var store = new SqliteGraphStore(db);
        await store.SaveAsync(graph, [], meta);
        return db;
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadMetaAsync(string db)
    {
        await using var store = new SqliteGraphStore(db);
        return await store.GetMetaAsync();
    }

    private string CopyFixtureSolution()
    {
        string destination = Path.Combine(_root, "FixtureSolution");
        foreach (string file in Directory.EnumerateFiles(TestPaths.FixtureSolutionDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(TestPaths.FixtureSolutionDirectory, file);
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

        return Path.Combine(destination, "FixtureSolution.sln");
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        string config = AppContext.BaseDirectory.Replace('\\', '/')
            .Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string cliDll = Path.Combine(TestPaths.RepoRoot, "src", "Slnmap.Cli", "bin", config, "net9.0", "slnmap.dll");
        Assert.True(File.Exists(cliDll), $"CLI not built at {cliDll}");

        var psi = new ProcessStartInfo("dotnet")
        {
            // Never the repo or the fixture copy: a stray default slnmap.db must not land there.
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the slnmap CLI.");
        var stderrTask = ProcessOutput.ReadUntilAsync(process.StandardError, predicate: null, TimeSpan.FromSeconds(180));
        string stdout = ProcessOutput.ReadUntilAsync(process.StandardOutput, predicate: null, TimeSpan.FromSeconds(180)).GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("slnmap CLI timed out.");
        }

        return (process.ExitCode, stdout, stderr);
    }
}
