using System.Diagnostics;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>`slnmap update` as a command: what it says, its exit codes, and the frontend's links after an endpoint went.</summary>
public sealed class UpdateCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Update_RealPipeline()
    {
        CopyDirectory(TestPaths.FixtureSolutionDirectory, _root);
        DotNet.Run("restore FixtureSolution.sln", _root);
        string db = Path.Combine(_root, "g.db");
        var none = Run("update", "--db", db);
        Assert.Equal(1, none.ExitCode);
        Assert.Contains("Run 'slnmap analyze <solution>' first.", none.Error, StringComparison.Ordinal);

        Assert.Equal(0, Run("analyze", "FixtureSolution.sln", "--db", db).ExitCode);
        Assert.Equal(0, Run("analyze-ts", Path.Combine(TestPaths.RepoRoot, "tests", "fixtures-ts", "cross-stack-fixture"), "--db", db).ExitCode);
        Assert.Equal(0, Run("link", "--db", db).ExitCode);
        Assert.Equal(6, await LinksAsync(db));
        Assert.Contains("No C# file changed", Run("update", "--db", db).Output, StringComparison.Ordinal);

        // An edit that no endpoint sees: the links stay, and stay as fresh as the graph.
        string shapes = Path.Combine(_root, "FixtureLib", "Shapes.cs");
        File.AppendAllText(shapes, "\npublic class Late;\n");
        var edit = Run("update", "--db", db);
        Assert.True(edit.ExitCode == 0, edit.Error);
        Assert.Contains("1 changed", edit.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("linked again", edit.Output, StringComparison.Ordinal);
        Assert.Equal(6, await LinksAsync(db));

        // One endpoint less: a call that went to three goes to two.
        string sellers = Path.Combine(_root, "FixtureWeb", "SellerEndpoints.cs");
        string text = File.ReadAllText(sellers);
        const string sms = "group.MapPost(\"/notify/sms\", NotifyBySms);";
        Assert.Contains(sms, text, StringComparison.Ordinal);
        File.WriteAllText(sellers, text.Replace(sms, string.Empty, StringComparison.Ordinal));
        var endpoint = Run("update", "--db", db);
        Assert.True(endpoint.ExitCode == 0, endpoint.Error);
        Assert.Contains("linked again", endpoint.Output, StringComparison.Ordinal);
        Assert.Equal(5, await LinksAsync(db));

        // While another one runs, this one leaves it to that.
        File.AppendAllText(shapes, "\n");
        using (new FileStream(db + ".updating", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Contains("Another update", Run("update", "--db", db).Output, StringComparison.Ordinal);
        }

        File.AppendAllText(Path.Combine(_root, "FixtureLib", "FixtureLib.csproj"), "\n");
        var project = Run("update", "--db", db);
        Assert.Equal(2, project.ExitCode);
        Assert.Contains("FixtureLib.csproj changed", project.Error, StringComparison.Ordinal);
        Assert.Contains("slnmap analyze", project.Error, StringComparison.Ordinal);
    }

    private static async Task<int> LinksAsync(string db)
    {
        await using var store = new SqliteGraphStore(db);
        var meta = await store.GetMetaAsync();
        Assert.True(string.CompareOrdinal(meta[MetaKeys.LinkerLastRun], meta[MetaKeys.LastAnalyzed]) >= 0, "the links are older than the graph");
        return (await store.LoadGraphAsync()).Edges.Count(static e => e.Kind == RelationshipKind.CallsEndpoint);
    }

    private (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        string configuration = AppContext.BaseDirectory.Replace('\\', '/').Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(TestPaths.RepoRoot, "src", "Slnmap.Cli", "bin", configuration, "net9.0", "slnmap.dll"));
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "slnmap did not end");
        return (process.ExitCode, output, error.Result);
    }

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
