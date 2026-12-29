using System.Diagnostics;
using System.Text.Json;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>`slnmap changes`, driven as a real process: exit 0 = answered, 2 = it could not be told, with the reason on stderr.</summary>
public sealed class ChangesCommandTests : IDisposable
{
    private readonly GitSandbox _repo = new GitSandbox().Init();

    public ChangesCommandTests()
    {
        _repo.Write("api/Shop/Limits.cs", "namespace Shop;\n\npublic static class Limits\n{\n    public static void Check(int count) { }\n}\n");
        _repo.Write(".gitignore", "*.db*\n");
        _repo.Commit();
    }

    public void Dispose() => _repo.Dispose();

    private string Database => _repo.At("graph.db");

    [Fact]
    public async Task Answers_AsText_AndAsJson()
    {
        await using (await ChangesTests.SaveGraphAsync(_repo))
        {
        }

        _repo.Edit("api/Shop/Limits.cs", "{ }", "{ _ = count; }");

        var text = Run("changes", "--db", Database);
        Assert.Equal((0, string.Empty), (text.Exit, text.Error));
        Assert.Contains("1 file(s), 1 symbol(s)", text.Output, StringComparison.Ordinal);
        Assert.Contains("  api/Shop/Limits.cs:5 Limits.Check", text.Output, StringComparison.Ordinal);

        var json = Run("changes", "--db", Database, "--base", "main", "--json");
        Assert.Equal((0, string.Empty), (json.Exit, json.Error));
        using var answer = JsonDocument.Parse(json.Output); // nothing but the JSON on stdout
        var symbol = Assert.Single(answer.RootElement.GetProperty("symbols").EnumerateArray());
        Assert.Equal(("Limits.Check", 5), (symbol.GetProperty("name").GetString(), symbol.GetProperty("line").GetInt32()));
        Assert.True(answer.RootElement.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task WhatCannotBeTold_IsExit2_WithTheReason()
    {
        var missing = Run("changes", "--db", Database);
        Assert.Equal((2, string.Empty), (missing.Exit, missing.Output));
        Assert.Contains("slnmap analyze", missing.Error, StringComparison.Ordinal);

        await using (await ChangesTests.SaveGraphAsync(_repo))
        {
        }

        var wrongBase = Run("changes", "--db", Database, "--base", "nope", "--json");
        Assert.Equal((2, string.Empty), (wrongBase.Exit, wrongBase.Output));
        Assert.Contains("no commit 'nope'", wrongBase.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyGraph_AndAFileThatIsNone_AreExit2_NotACrash()
    {
        await using (var store = new SqliteGraphStore(Database))
        {
            await store.SaveAsync(new CodeGraph(), [], new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" });
        }

        Assert.Equal(2, Run("changes", "--db", Database).Exit);

        File.WriteAllText(_repo.At("broken.db"), "this is not a database, and long enough to be looked at as one");
        var broken = Run("changes", "--db", _repo.At("broken.db"));
        Assert.Equal(2, broken.Exit);
        Assert.DoesNotContain("   at ", broken.Error, StringComparison.Ordinal);
    }

    private (int Exit, string Output, string Error) Run(params string[] arguments)
    {
        string config = AppContext.BaseDirectory.Replace('\\', '/').Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _repo.Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(TestPaths.RepoRoot, "src", "Slnmap.Cli", "bin", config, "net9.0", "slnmap.dll"));
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "slnmap did not end.");
        return (process.ExitCode, output, error.Result.Trim());
    }
}
