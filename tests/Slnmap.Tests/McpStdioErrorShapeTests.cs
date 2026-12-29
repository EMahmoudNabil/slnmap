using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The office-audit repro, replayed end-to-end through a real stdio JSON-RPC handshake against
/// the built CLI: a `find_usages` call with a parameter it does not have — which used to return the opaque protocol-level
/// `isError` "An error occurred invoking 'find_usages'." — must now reach the client as a NORMAL
/// result whose payload is the canonical corrective shape. Also proves the choke point end to
/// end for genuinely unexpected in-handler exceptions (the graph db corrupted mid-session):
/// sanitized internal_error to the client, never a stack trace in the payload.
/// </summary>
public sealed class McpStdioErrorShapeTests : IClassFixture<AnalyzedFixtureGraphStore>, IDisposable
{
    private readonly AnalyzedFixtureGraphStore _fixture;
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "slnmap-stdio-shape", Guid.NewGuid().ToString("N"));

    public McpStdioErrorShapeTests(AnalyzedFixtureGraphStore fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_directory);
    }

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
    public async Task OfficeRepro_WrongParameterName_ReachesTheClientAsTheCorrectiveShape()
    {
        using var server = StartServer(_fixture.Store.DatabasePath);
        await server.InitializeAsync();

        var response = await server.CallToolAsync("find_usages", "{\"member\": \"Fixture.Lib.Circle.Area()\"}");

        // Rule 1: a NORMAL result — no protocol-level error flag.
        Assert.False(response.TryGetProperty("error", out _), "got a JSON-RPC error instead of a result");
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), "failure still uses isError");

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        var payload = McpFailureShapeTests.AssertFailureShape(text, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);

        // Rules 3/4: the offending parameter, the valid list, and a corrective sentence.
        Assert.Equal("member", payload.GetProperty("invalid_parameter").GetString());
        // v0.16.0 added the optional includeImplementations, then offset (paging); fqn is still the only required one.
        Assert.Equal(["fqn", "includeImplementations", "offset", "context"], payload.GetProperty("valid_parameters").EnumerateArray().Select(static p => p.GetString()!).ToArray());
        Assert.Contains("unknown parameter 'member'", payload.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("fqn (required", payload.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherNameForWhatIsAskedAbout_IsAnsweredLikeTheRightOne()
    {
        using var server = StartServer(_fixture.Store.DatabasePath);
        await server.InitializeAsync();

        static string TextOf(JsonElement response) => response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        string right = TextOf(await server.CallToolAsync("find_usages", "{\"fqn\": \"Fixture.Lib.Circle.Area()\"}"));
        string other = TextOf(await server.CallToolAsync("find_usages", "{\"symbol\": \"Fixture.Lib.Circle.Area()\"}"));

        Assert.DoesNotContain("invalid_parameter", right, StringComparison.Ordinal);
        Assert.Equal(right, other);
    }

    [Fact]
    public async Task UnknownParameterOnOptionalOnlyTool_IsNoLongerSilentlyIgnored()
    {
        using var server = StartServer(_fixture.Store.DatabasePath, "--tools", "all");
        await server.InitializeAsync();

        // Used to return the FULL unfiltered map as if the filter had applied — the field story's
        // "failure shaped exactly like a success".
        var response = await server.CallToolAsync("get_project_dependencies", "{\"projekt\": \"FixtureLib\"}");

        string text = response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        var payload = McpFailureShapeTests.AssertFailureShape(text, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
        Assert.Equal("projekt", payload.GetProperty("invalid_parameter").GetString());
    }

    [Fact]
    public async Task InHandlerException_ReachesTheClientAsSanitizedInternalError()
    {
        // A private copy of the analyzed db, corrupted AFTER the server has started: the store
        // opens connections per operation, so the next call throws deep inside the handler.
        string db = Path.Combine(_directory, "midcorrupt.db");
        File.Copy(_fixture.Store.DatabasePath, db);
        using var server = StartServer(db);
        await server.InitializeAsync();

        var healthy = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        Assert.False(ToolFailure.IsFailurePayload(
            healthy.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!));

        File.WriteAllBytes(db, "garbage, not a sqlite database"u8.ToArray());

        var response = await server.CallToolAsync("find_usages", "{\"fqn\": \"Fixture.Lib.Circle\"}");
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), "failure still uses isError");

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        var payload = McpFailureShapeTests.AssertFailureShape(text, ToolFailure.CodeInternalError, ToolFailure.HintRetry);
        Assert.Contains("re-run 'slnmap analyze'", payload.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotRestoredGraph_PrefixesEverySuccess_AndLeavesFailurePayloadsParseable()
    {
        // v0.14.0: a graph built from an unrestored project carries a project_not_restored
        // disclosure; the choke point prefixes the warning to every successful answer.
        string db = Path.Combine(_directory, "not-restored.db");
        File.Copy(_fixture.Store.DatabasePath, db);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO disclosures (kind, detail, file, span_start) VALUES ($kind, $detail, 'FixtureWeb.csproj', 0)";
            insert.Parameters.AddWithValue("$kind", Slnmap.Core.Graph.DisclosureKinds.ProjectNotRestored);
            insert.Parameters.AddWithValue("$detail", Slnmap.Core.Graph.DisclosureKinds.ProjectNotRestoredDetail(
                "FixtureWeb", "no references resolved; restore never ran or failed"));
            await insert.ExecuteNonQueryAsync();
        }

        using var server = StartServer(db);
        await server.InitializeAsync();

        var success = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        string text = success.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith("Warning: incomplete graph. 1 project(s)", text, StringComparison.Ordinal);
        Assert.Contains("FixtureWeb", text, StringComparison.Ordinal);
        Assert.Contains("Circle", text, StringComparison.Ordinal); // the answer itself follows the note

        var failure = await server.CallToolAsync("find_usages", "{\"member\": \"Fixture.Lib.Circle.Area()\"}");
        string failureText = failure.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        McpFailureShapeTests.AssertFailureShape(failureText, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
    }

    [Fact]
    public async Task StaleGraph_HeadMovedOffTheRecordedCommit_PrefixesEverySuccess_AndLeavesFailurePayloadsParseable()
    {
        // A graph recorded at a commit this checkout is not on. Needs a real HEAD to
        // compare against — the slnmap checkout the tests run from.
        var head = await new Slnmap.Core.Provenance.GitCommandReader().ReadAsync(TestPaths.RepoRoot, includeDirty: false);
        if (head is null)
        {
            return; // a source drop or no git here; StaleGraphNoteTests covers the logic without git
        }

        const string recorded = "1111111111111111111111111111111111111111";
        // Nothing is recorded of the files (a graph from elsewhere), so the commit is all there is to compare.
        string db = await CopyWithProvenanceAsync("stale.db", head.RepoRoot, recorded, "DELETE FROM files; DELETE FROM file_lines;");
        using var server = StartServer(db);
        await server.InitializeAsync();

        string expected = $"Warning: the graph was built at 111111111111 on feature/demo (dirty); HEAD is now {head.Describe()}";
        var success = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        string text = success.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith(expected, text, StringComparison.Ordinal);
        Assert.Contains("Circle", text, StringComparison.Ordinal); // the answer itself follows the note

        // The answers a stale graph gets most wrong — a negative — carry it too.
        var negative = await server.CallToolAsync("find_symbol", "{\"query\": \"NoSuchSymbolAnywhere\"}");
        string negativeText = negative.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith(expected, negativeText, StringComparison.Ordinal);
        Assert.Contains("No symbols match", negativeText, StringComparison.Ordinal);

        var failure = await server.CallToolAsync("find_usages", "{\"member\": \"Fixture.Lib.Circle.Area()\"}");
        string failureText = failure.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        McpFailureShapeTests.AssertFailureShape(failureText, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
    }

    [Fact]
    public async Task HeadMoved_ButTheFilesAreTheSame_NoWarning()
    {
        // A commit that touched no source file, or a branch with the same code: the graph is not stale.
        var head = await new Slnmap.Core.Provenance.GitCommandReader().ReadAsync(TestPaths.RepoRoot, includeDirty: false);
        string db = await CopyWithProvenanceAsync("same-files.db", head?.RepoRoot ?? TestPaths.RepoRoot, "1111111111111111111111111111111111111111");
        using var server = StartServer(db);
        await server.InitializeAsync();

        var success = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        string text = success.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.DoesNotContain("Warning:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Note:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatIsNotWhatTheGraphWasBuiltFrom_IsNamedInEverySuccess_AndLeavesFailurePayloadsParseable()
    {
        // The fixture is shared, so the record is changed instead of the file.
        string db = await CopyWithProvenanceAsync(
            "edited.db", TestPaths.RepoRoot, "1111111111111111111111111111111111111111",
            "UPDATE meta SET value = '2020-01-01T00:00:00.0000000+00:00' WHERE key IN ('last_analyzed', 'sources_read_at');"
            + "UPDATE files SET content_hash = 'other' WHERE path LIKE '%PropertyWrites.cs';");
        using var server = StartServer(db);
        await server.InitializeAsync();

        var success = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        string text = success.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith("Note: 1 file changed after the graph was built: ", text, StringComparison.Ordinal);
        Assert.Contains("PropertyWrites.cs", text.Split('\n')[0], StringComparison.Ordinal);
        Assert.DoesNotContain("HEAD is now", text, StringComparison.Ordinal);

        var failure = await server.CallToolAsync("find_usages", "{\"member\": \"Fixture.Lib.Circle.Area()\"}");
        string failureText = failure.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        McpFailureShapeTests.AssertFailureShape(failureText, ToolFailure.CodeInvalidParameter, ToolFailure.HintFixCall);
    }

    [Fact]
    public async Task StaleGraph_HeadStillOnTheRecordedCommit_NoWarning()
    {
        var head = await new Slnmap.Core.Provenance.GitCommandReader().ReadAsync(TestPaths.RepoRoot, includeDirty: false);
        if (head is null)
        {
            return;
        }

        string db = await CopyWithProvenanceAsync("fresh.db", head.RepoRoot, head.Commit);
        using var server = StartServer(db);
        await server.InitializeAsync();

        var success = await server.CallToolAsync("find_symbol", "{\"query\": \"Circle\"}");
        string text = success.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.DoesNotContain("Warning: the graph was built", text, StringComparison.Ordinal);
        Assert.Contains("Circle", text, StringComparison.Ordinal);
    }

    /// <summary>A private copy of the analyzed fixture db whose meta says it was built at <paramref name="commit"/> in <paramref name="repoRoot"/>.</summary>
    private async Task<string> CopyWithProvenanceAsync(string name, string repoRoot, string commit, string? alsoRun = null)
    {
        string db = Path.Combine(_directory, name);
        File.Copy(_fixture.Store.DatabasePath, db);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        Slnmap.Core.Provenance.GraphProvenance.Write(
            meta,
            Slnmap.Core.Provenance.ProvenanceSide.Backend,
            new Slnmap.Core.Provenance.GitProvenance(repoRoot, commit, "feature/demo", Dirty: true));
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False");
        await connection.OpenAsync();
        foreach (var (key, value) in meta)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value)";
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$value", value);
            await insert.ExecuteNonQueryAsync();
        }

        if (alsoRun is not null)
        {
            await using var change = connection.CreateCommand();
            change.CommandText = alsoRun;
            await change.ExecuteNonQueryAsync();
        }

        return db;
    }

    [Fact]
    public async Task CoreTools_AreTheOnlyOnesOffered_AndTheServerSaysWhenToUseThem()
    {
        using var core = StartServer(_fixture.Store.DatabasePath);
        var initialized = await core.InitializeAsync();
        Assert.Equal(McpServerHost.Instructions + McpServerHost.MoreTools, initialized.GetProperty("result").GetProperty("instructions").GetString());
        Assert.Equal(McpServerHost.CoreTools.Order(StringComparer.Ordinal), (await core.ToolNamesAsync()).Order(StringComparer.Ordinal));

        using var all = StartServer(_fixture.Store.DatabasePath, "--tools", "all");
        initialized = await all.InitializeAsync();
        Assert.Equal(McpServerHost.Instructions, initialized.GetProperty("result").GetProperty("instructions").GetString());
        Assert.Equal(AllTools, (await all.ToolNamesAsync()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true, "--full")]
    [InlineData(true, "--full", "--tools", "all")]
    [InlineData(false, "--full", "--tools", "core")]
    [InlineData(false, "--tools", "core")]
    public async Task Scripts_ThatReadFullAnswers_KeepEveryTool_UnlessTheyAskForTheCoreOnes(bool every, params string[] options)
    {
        using var server = StartServer(_fixture.Store.DatabasePath, options);
        await server.InitializeAsync();
        Assert.Equal(every ? AllTools : McpServerHost.CoreTools.Order(StringComparer.Ordinal), (await server.ToolNamesAsync()).Order(StringComparer.Ordinal));
    }

    /// <summary>An agent that has only the core tools must not be sent to one of the others without being told where it is.</summary>
    [Fact]
    public void WhatTheCoreToolsSayAboutThemselves_NamesNoToolThatIsNotOffered()
    {
        var others = AllTools.Except(McpServerHost.CoreTools).ToList();
        Assert.Equal(14, others.Count);
        foreach (var tool in Tools().Where(static t => McpServerHost.CoreTools.Contains(t.Name)))
        {
            Assert.DoesNotContain(others, other => tool.Texts.Any(text => text.Contains(other, StringComparison.Ordinal)));
        }

        Assert.DoesNotContain(others, static other => (McpServerHost.Instructions + McpServerHost.MoreTools).Contains(other, StringComparison.Ordinal));
    }

    /// <summary>Claude Code keeps tools behind a search until one is asked for; the three that answer most questions say that they are not to be.</summary>
    [Fact]
    public async Task TheMainTools_AskToBeLoadedAtOnce_AndTheOthersDoNot()
    {
        using var server = StartServer(_fixture.Store.DatabasePath, "--tools", "all");
        await server.InitializeAsync();

        var loaded = (await server.ToolsAsync())
            .Where(static t => t.TryGetProperty("_meta", out var meta) && meta.TryGetProperty("anthropic/alwaysLoad", out var always) && always.GetBoolean())
            .Select(static t => t.GetProperty("name").GetString()!);

        Assert.Equal(["explain", "find_usages", "impact_analysis"], loaded.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> AllTools => Tools().Select(static t => t.Name).Order(StringComparer.Ordinal);

    private static IEnumerable<(string Name, List<string> Texts)> Tools() =>
        from method in typeof(McpServerHost).Assembly.GetTypes().SelectMany(static t => t.GetMethods())
        let tool = method.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolAttribute>()
        where tool is not null
        select (tool.Name!, method.GetParameters().Select(static p => p.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>())
            .Append(method.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>())
            .Select(static d => d?.Description ?? string.Empty).ToList());

    private static StdioServer StartServer(string databasePath, params string[] more)
    {
        string config = AppContext.BaseDirectory.Replace('\\', '/')
            .Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string cliDll = Path.Combine(TestPaths.RepoRoot, "src", "Slnmap.Cli", "bin", config, "net9.0", "slnmap.dll");
        Assert.True(File.Exists(cliDll), $"CLI not built at {cliDll}");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--db");
        psi.ArgumentList.Add(databasePath);
        foreach (string argument in more)
        {
            psi.ArgumentList.Add(argument);
        }

        return new StdioServer(Process.Start(psi) ?? throw new InvalidOperationException("Failed to start slnmap serve."));
    }

    /// <summary>Minimal line-delimited JSON-RPC client over the server's stdio (issue-#10-safe: bounded reads).</summary>
    private sealed class StdioServer(Process process) : IDisposable
    {
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(120);
        private int _nextId;

        public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
            [.. (await ToolsAsync()).Select(static t => t.GetProperty("name").GetString()!)];

        public async Task<IReadOnlyList<JsonElement>> ToolsAsync()
        {
            int id = ++_nextId;
            await SendAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/list\",\"params\":{{}}}}");
            var response = await ReadResponseAsync(id);
            return [.. response.GetProperty("result").GetProperty("tools").EnumerateArray()];
        }

        public async Task<JsonElement> InitializeAsync()
        {
            await SendAsync("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"shape-test","version":"1.0"}}}""");
            var response = await ReadResponseAsync(0);
            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            return response;
        }

        public async Task<JsonElement> CallToolAsync(string tool, string argumentsJson)
        {
            int id = ++_nextId;
            await SendAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"{tool}\",\"arguments\":{argumentsJson}}}}}");
            return await ReadResponseAsync(id);
        }

        private async Task SendAsync(string json)
        {
            await process.StandardInput.WriteLineAsync(json);
            await process.StandardInput.FlushAsync();
        }

        private async Task<JsonElement> ReadResponseAsync(int id)
        {
            string output = await ProcessOutput.ReadUntilAsync(
                process.StandardOutput,
                line => line.Contains($"\"id\":{id}", StringComparison.Ordinal),
                ReadTimeout);
            string line = output.Split('\n')[^1];
            return JsonDocument.Parse(line).RootElement.Clone();
        }

        public void Dispose()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            process.Dispose();
        }
    }
}
