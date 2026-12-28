using System.Diagnostics;
using System.Linq;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// `analyze-ts` verb error paths (reports/analyze-ts-verb-report.md Part 2/3), driven as a real
/// subprocess per the repo's CliErrorHandlingTests.cs convention: clean, actionable messages,
/// exit 1, never a stack trace. Node-absence and artifact-shape failures are simulated by
/// controlling the CHILD PROCESS's PATH — no test-only production hooks, no mocking.
/// </summary>
public sealed class AnalyzeTsCommandTests
{
    [Fact]
    public void MissingFrontendRoot_FailsCleanlyWithoutStackTrace()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"slnmap-ts-missing-root-{Guid.NewGuid():N}");
        var (exit, stdout, stderr) = RunCli("analyze-ts", missing, "--db", TempDbPath());

        Assert.Equal(1, exit);
        Assert.Contains("Frontend root not found", stderr, StringComparison.Ordinal);
        AssertNoStackTrace(stdout, stderr);
    }

    [Fact]
    public void MissingTsconfig_FailsCleanlyWithoutStackTrace()
    {
        string root = Path.Combine(Path.GetTempPath(), $"slnmap-ts-no-tsconfig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var (exit, stdout, stderr) = RunCli("analyze-ts", root, "--db", TempDbPath());

            Assert.Equal(1, exit);
            Assert.Contains("tsconfig not found", stderr, StringComparison.Ordinal);
            Assert.Contains("--tsconfig", stderr, StringComparison.Ordinal);
            AssertNoStackTrace(stdout, stderr);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NoNodeOnPath_FailsCleanlyWithTheInvestigationsExactMessage()
    {
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");
        string pathWithoutNode = StripDirectoriesContaining("node");

        var (exit, stdout, stderr) = RunCli(
            ["analyze-ts", fixtureDir, "--db", TempDbPath()],
            environment: new Dictionary<string, string?> { ["PATH"] = pathWithoutNode });

        Assert.Equal(1, exit);
        Assert.Contains("Node.js not found.", stderr, StringComparison.Ordinal);
        Assert.Contains("Node 18+", stderr, StringComparison.Ordinal);
        Assert.Contains("https://nodejs.org", stderr, StringComparison.Ordinal);
        AssertNoStackTrace(stdout, stderr);
    }

    [Fact]
    public void MalformedArtifact_FailsCleanlyWithoutIngestingAnything()
    {
        using var fakeExtractor = FakeSlnmapTs.WritingRawArtifact("{ this is not valid json");
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");
        string db = TempDbPath();

        var (exit, stdout, stderr) = RunCli(
            ["analyze-ts", fixtureDir, "--db", db],
            environment: fakeExtractor.PathPrependedEnvironment());

        Assert.Equal(1, exit);
        Assert.Contains("Malformed slnmap-ts artifact", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(db), "A malformed artifact must never produce a partial ingest.");
        AssertNoStackTrace(stdout, stderr);
    }

    [Fact]
    public void AnExtractorThatDoesNotFinish_IsStopped_AndTheAnswerSaysHowToGiveItLonger()
    {
        // A busy machine needs several times as long as an idle one, and the limit cannot tell that from a hang.
        using var fakeExtractor = FakeSlnmapTs.HangingAfter("npm warn exec slnmap-ts will be installed");
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");
        string db = TempDbPath();

        var (exit, stdout, stderr) = RunCli(
            ["analyze-ts", fixtureDir, "--db", db, "--timeout", "0.1"],
            environment: fakeExtractor.PathPrependedEnvironment());

        Assert.Equal(1, exit);
        Assert.Contains("slnmap-ts was stopped: no result after 0.1 minutes.", stderr, StringComparison.Ordinal);
        Assert.Contains("--timeout", stderr, StringComparison.Ordinal);
        Assert.Contains("npm warn exec slnmap-ts will be installed", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(db), "A run that was stopped must not touch the database.");
        AssertNoStackTrace(stdout, stderr);
    }

    [Fact]
    public void AnExtractorStartedThroughAnotherNode_IsStoppedToo()
    {
        // npx is a node that starts a shell that starts the extractor. On Windows the shell dies with that node, so the way from the
        // process slnmap started to the extractor is broken when its children are looked up afterwards; it went on, with 2 GB of memory.
        using var fakeExtractor = FakeSlnmapTs.HangingAfter("started", throughAnotherNode: true);
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");

        var (exit, _, stderr) = RunCli(
            ["analyze-ts", fixtureDir, "--db", TempDbPath(), "--timeout", "0.1"],
            environment: fakeExtractor.PathPrependedEnvironment());

        Assert.Equal(1, exit);
        Assert.Contains("slnmap-ts was stopped", stderr, StringComparison.Ordinal);
        int extractor = fakeExtractor.ProcessIdOfTheOneThatHangs();
        try
        {
            Assert.True(System.Threading.SpinWait.SpinUntil(() => !IsRunning(extractor), TimeSpan.FromSeconds(10)), $"The extractor ({extractor}) is still running.");
            // One that got away also keeps this test's pipes open, so by now it can have come to its end by itself.
            Assert.False(fakeExtractor.TheOneThatHangsCameToItsEnd(), "The extractor went on to its end.");
        }
        finally
        {
            if (IsRunning(extractor))
            {
                Process.GetProcessById(extractor).Kill();
            }
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("NaN")]
    [InlineData("soon")]
    [InlineData("1441")]
    public void ATimeLimitThatIsNone_IsRefused(string minutes)
    {
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");

        var (exit, stdout, stderr) = RunCli("analyze-ts", fixtureDir, "--db", TempDbPath(), "--timeout", minutes);

        Assert.NotEqual(0, exit);
        Assert.Contains($"--timeout needs a number of minutes above 0 and up to 1440, not '{minutes}'.", stderr, StringComparison.Ordinal);
        AssertNoStackTrace(stdout, stderr);
    }

    [Fact]
    public void TheTimeLimit_IsFifteenMinutes_UnlessGiven() =>
        Assert.Matches(@"--timeout <minutes>[^\r\n]*\[default: 15\]", RunCli("analyze-ts", "--help").Stdout);

    [Fact]
    public void ASuccessfulRun_PrintsElapsedForTheWholeCommand_BeforeSaved()
    {
        string artifact = """
            {
              "schemaVersion": 2,
              "producer": "slnmap-ts",
              "producerVersion": "0.3.1",
              "project": { "root": ".", "tsconfig": "tsconfig.json" },
              "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100, "byCategory": {} },
              "callSites": []
            }
            """;
        using var fakeExtractor = FakeSlnmapTs.WritingRawArtifact(artifact);
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");
        string db = TempDbPath();
        try
        {
            var (exit, stdout, stderr) = RunCli(["analyze-ts", fixtureDir, "--db", db], environment: fakeExtractor.PathPrependedEnvironment());

            Assert.True(exit == 0, $"{stdout}\n{stderr}");
            var lines = stdout.Split('\n').Select(static l => l.TrimEnd('\r')).ToList();
            int elapsed = lines.FindIndex(static l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^Elapsed:   \d+\.\ds$"));
            int saved = lines.FindIndex(static l => l.StartsWith("Saved:     ", StringComparison.Ordinal));
            Assert.True(elapsed >= 0 && saved == elapsed + 1, stdout);
        }
        finally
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

    [Fact]
    public void SchemaVersion1Artifact_RejectedWithTheCorrectiveMessage()
    {
        string v1Artifact = """
            {
              "schemaVersion": 1,
              "producer": "slnmap-ts",
              "producerVersion": "0.1.0",
              "project": { "root": ".", "tsconfig": "tsconfig.json" },
              "stats": { "resolvedCount": 0, "unresolvedCount": 0, "coveragePercent": 100 },
              "callSites": []
            }
            """;
        using var fakeExtractor = FakeSlnmapTs.WritingRawArtifact(v1Artifact);
        string fixtureDir = Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "frontend-fixture");
        string db = TempDbPath();

        var (exit, stdout, stderr) = RunCli(
            ["analyze-ts", fixtureDir, "--db", db],
            environment: fakeExtractor.PathPrependedEnvironment());

        Assert.Equal(1, exit);
        Assert.Contains("schemaVersion 1", stderr, StringComparison.Ordinal);
        Assert.Contains("slnmap-ts >= 0.2.0", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(db));
        AssertNoStackTrace(stdout, stderr);
    }

    private static void AssertNoStackTrace(string stdout, string stderr)
    {
        string combined = $"{stdout}\n{stderr}";
        Assert.DoesNotContain("Unhandled exception", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", combined, StringComparison.Ordinal);
        Assert.DoesNotContain(".cs:line", combined, StringComparison.Ordinal);
    }

    private static string TempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"slnmap-ts-verb-{Guid.NewGuid():N}.db");

    /// <summary>Removes every PATH entry containing an executable named <paramref name="baseName"/>
    /// — used to simulate "Node.js not found" without touching the real machine's PATH. Checks
    /// both the Windows (`.exe`) and Unix (bare name) forms unconditionally rather than branching
    /// on <see cref="OperatingSystem"/> — cheaper than getting the branch wrong, and this is
    /// exactly the kind of OS-specific detail that silently no-ops instead of failing loudly when
    /// missed (found on Ubuntu CI, reports/analyze-ts-verb-report.md's Part C incident: the
    /// original Windows-only "node.exe" check matched nothing on Linux, so PATH was never
    /// actually stripped and the test's real assertion never ran against the intended condition).</summary>
    private static string StripDirectoriesContaining(string baseName)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var kept = path
            .Split(Path.PathSeparator)
            .Where(dir => dir.Length == 0
                || (!File.Exists(Path.Combine(dir, baseName + ".exe")) && !File.Exists(Path.Combine(dir, baseName))));
        return string.Join(Path.PathSeparator, kept);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args) =>
        RunCli(args, environment: null);

    internal static (int ExitCode, string Stdout, string Stderr) RunCli(
        IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? environment)
    {
        string config = AppContext.BaseDirectory.Replace('\\', '/')
            .Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string cliDll = Path.Combine(TestPaths.RepoRoot, "src", "Slnmap.Cli", "bin", config, "net9.0", "slnmap.dll");
        Assert.True(File.Exists(cliDll), $"CLI not built at {cliDll}");

        string workDir = Path.Combine(Path.GetTempPath(), $"slnmap-ts-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(cliDll);
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    if (value is null)
                    {
                        psi.EnvironmentVariables.Remove(key);
                    }
                    else
                    {
                        psi.EnvironmentVariables[key] = value;
                    }
                }
            }

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start the slnmap CLI.");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException("slnmap CLI timed out.");
            }

            return (process.ExitCode, stdout, stderr);
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of a temp directory.
            }
        }
    }
}

/// <summary>
/// A fake `slnmap-ts` PATH shim: a temp directory holding a `slnmap-ts.cmd`/`slnmap-ts` script
/// (via `node`, always genuinely present in these tests — only the EXTRACTOR is faked, not
/// Node itself) that writes a fixed, caller-supplied string to whatever `--out &lt;path&gt;` it
/// is invoked with, ignoring every other argument. Lets artifact-shape failure paths
/// (malformed JSON, schemaVersion 1) be exercised as real subprocess/PATH-resolution tests
/// rather than unit tests of TsArtifactFacts.Parse — analyze-ts's own PATH-first lookup
/// (reports/analyze-ts-verb-report.md Part 2) finds this shim before any real, globally-linked
/// `slnmap-ts`, exactly the same technique <see cref="AnalyzeTsCommandTests.NoNodeOnPath_FailsCleanlyWithTheInvestigationsExactMessage"/>
/// uses for Node.
/// </summary>
public sealed class FakeSlnmapTs : IDisposable
{
    private readonly string _directory;
    private readonly string _artifactContent;

    private FakeSlnmapTs(string directory, string artifactContent)
    {
        _directory = directory;
        _artifactContent = artifactContent;
    }

    public static FakeSlnmapTs WritingRawArtifact(string artifactContent)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"slnmap-ts-fake-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        File.WriteAllText(Path.Combine(directory, "fake-extract.mjs"), """
            import fs from 'node:fs';
            const args = process.argv.slice(2);
            if (process.env.FAKE_SLNMAP_TS_ARGS_FILE) {
              fs.writeFileSync(process.env.FAKE_SLNMAP_TS_ARGS_FILE, JSON.stringify(args));
            }
            if (process.env.FAKE_SLNMAP_TS_FAIL_STDERR) {
              process.stderr.write(process.env.FAKE_SLNMAP_TS_FAIL_STDERR);
              process.exit(1);
            }
            if (process.env.FAKE_SLNMAP_TS_HANG_STDERR) {
              if (process.env.FAKE_SLNMAP_TS_NESTED) {
                // The way npx starts a package's command: through a shell, with its own input and output.
                const { spawnSync } = await import('node:child_process');
                delete process.env.FAKE_SLNMAP_TS_NESTED;
                spawnSync(`node "${process.argv[1]}"`, { shell: true, stdio: 'inherit' });
                process.exit(1);
              }
              fs.writeFileSync(process.env.FAKE_SLNMAP_TS_PID_FILE, String(process.pid));
              process.stderr.write(process.env.FAKE_SLNMAP_TS_HANG_STDERR);
              await new Promise((resolve) => setTimeout(resolve, 20_000));
              fs.writeFileSync(process.env.FAKE_SLNMAP_TS_PID_FILE + '.end', '');
            }
            const outIndex = args.indexOf('--out');
            const outPath = args[outIndex + 1];
            fs.writeFileSync(outPath, process.env.FAKE_SLNMAP_TS_ARTIFACT ?? '{}');
            """);

        // Windows finds this shim via its own PATHEXT-aware resolution (a bare ".cmd" is enough);
        // Unix needs a same-named, no-extension, executable-bit-set script instead — ResolveOnPath
        // (src/Slnmap.Cli/Program.cs) looks for the literal name "slnmap-ts" with no extension on
        // non-Windows. Writing both unconditionally (rather than branching on the current OS) is
        // exactly the same "don't guess which platform's rule applies" fix as
        // StripDirectoriesContaining above — the original single-shim version only worked on
        // Windows and silently never got resolved on Ubuntu CI, so the intended artifact-shape
        // failure never actually happened; the CLI fell through to a real, live npx pull instead.
        File.WriteAllText(Path.Combine(directory, "slnmap-ts.cmd"), """
            @echo off
            node "%~dp0fake-extract.mjs" %*
            """);

        string unixShimPath = Path.Combine(directory, "slnmap-ts");
        File.WriteAllText(unixShimPath, "#!/bin/sh\nexec node \"$(dirname \"$0\")/fake-extract.mjs\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                unixShimPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return new FakeSlnmapTs(directory, artifactContent);
    }

    /// <summary>A fake that prints <paramref name="stderr"/> and exits 1 — an extractor failure
    /// (e.g. an older slnmap-ts rejecting an option it doesn't know).</summary>
    public static FakeSlnmapTs FailingWith(string stderr)
    {
        var fake = WritingRawArtifact("{}");
        fake._failStderr = stderr;
        return fake;
    }

    /// <summary>A fake that prints <paramref name="stderr"/> and then goes on for 20 seconds without a result, itself or, as
    /// under npx, in a node of its own.</summary>
    public static FakeSlnmapTs HangingAfter(string stderr, bool throughAnotherNode = false)
    {
        var fake = WritingRawArtifact("{}");
        fake._hangStderr = stderr;
        fake._nested = throughAnotherNode ? "1" : null;
        return fake;
    }

    public int ProcessIdOfTheOneThatHangs() => int.Parse(File.ReadAllText(ProcessIdFile), System.Globalization.CultureInfo.InvariantCulture);

    public bool TheOneThatHangsCameToItsEnd() => File.Exists(ProcessIdFile + ".end");

    private string? _failStderr;

    private string? _hangStderr;

    private string? _nested;

    private string ProcessIdFile => Path.Combine(_directory, "pid");

    private string ArgumentsFile => Path.Combine(_directory, "args.json");

    /// <summary>The argv the shim was last invoked with (after `slnmap-ts`), or null if never run.</summary>
    public IReadOnlyList<string>? RecordedArguments() =>
        File.Exists(ArgumentsFile)
            ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ArgumentsFile))
            : null;

    /// <summary>PATH with this shim's directory prepended, plus the artifact content the shim
    /// writes on invocation — passed to the child process as environment overrides.</summary>
    public IReadOnlyDictionary<string, string?> PathPrependedEnvironment()
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return new Dictionary<string, string?>
        {
            ["PATH"] = _directory + Path.PathSeparator + path,
            ["FAKE_SLNMAP_TS_ARTIFACT"] = _artifactContent,
            ["FAKE_SLNMAP_TS_ARGS_FILE"] = ArgumentsFile,
            ["FAKE_SLNMAP_TS_FAIL_STDERR"] = _failStderr,
            ["FAKE_SLNMAP_TS_HANG_STDERR"] = _hangStderr,
            ["FAKE_SLNMAP_TS_NESTED"] = _nested,
            ["FAKE_SLNMAP_TS_PID_FILE"] = ProcessIdFile,
        };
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
