using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Issue S-011: when the repository's HEAD has moved off the commit the graph was built from, every
/// MCP answer carries a one-line warning — a stale graph otherwise answers "no tests" or "unknown
/// endpoint" with full confidence. Silent when HEAD matches, when nothing was recorded, and when
/// HEAD can't be read; HEAD is read at most once per cache window, so queries stay fast.
/// </summary>
public sealed class StaleGraphNoteTests : IDisposable
{
    private const string BuiltSha = "1111111111111111111111111111111111111111";
    private const string NewSha = "2222222222222222222222222222222222222222";
    private const string FrontendSha = "3333333333333333333333333333333333333333";

    private static readonly string BackendRoot = Path.Combine(Path.GetTempPath(), "repos", "shop-api");
    private static readonly string FrontendRoot = Path.Combine(Path.GetTempPath(), "repos", "shop-web");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-stale-note", Guid.NewGuid().ToString("N"));

    public StaleGraphNoteTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task HeadMoved_WarnsWithBothCommitsAndTheRerun()
    {
        await using var store = await StoreAsync(backend: new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: true));
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, NewSha, "feature/returns", Dirty: null) };

        string? note = await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git));

        Assert.NotNull(note);
        Assert.DoesNotContain('\n', note); // one line
        Assert.StartsWith("Warning: the graph was built at 111111111111 on main (dirty); HEAD is now 222222222222 on feature/returns", note, StringComparison.Ordinal);
        Assert.Contains("results may be stale", note, StringComparison.Ordinal);
        Assert.EndsWith("Re-run 'slnmap analyze'.", note, StringComparison.Ordinal);
        Assert.Equal((BackendRoot, false), Assert.Single(git.Requests)); // HEAD only: no `git status` per query
    }

    [Fact]
    public async Task HeadMatches_NoWarning()
    {
        await using var store = await StoreAsync(backend: new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: false));
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, BuiltSha.ToUpperInvariant(), "another-branch-same-commit", Dirty: null) };

        Assert.Null(await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git)));
    }

    [Fact]
    public async Task NothingRecorded_NoWarning_AndGitIsNeverAsked()
    {
        await using var store = await StoreAsync();
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, NewSha, "main", Dirty: null) };

        Assert.Null(await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git)));
        Assert.Empty(git.Requests);
    }

    [Fact]
    public async Task HeadUnreadableNow_NoWarning()
    {
        // The repository moved, git was uninstalled, or it timed out: nothing to compare against.
        await using var store = await StoreAsync(backend: new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: false));

        Assert.Null(await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(new FakeGitReader { Head = null })));
    }

    [Fact]
    public async Task FrontendInAnotherRepository_GetsItsOwnLine()
    {
        await using var store = await StoreAsync(
            backend: new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: false),
            frontend: new GitProvenance(FrontendRoot, FrontendSha, "develop", Dirty: false));
        var git = new PerRootGitReader
        {
            [BackendRoot] = new GitProvenance(BackendRoot, BuiltSha, "main", null), // backend still current
            [FrontendRoot] = new GitProvenance(FrontendRoot, NewSha, "develop", null),
        };

        string? note = await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git));

        Assert.NotNull(note);
        Assert.DoesNotContain("the graph was built", note, StringComparison.Ordinal);
        Assert.Equal(
            "Warning: the frontend call sites were extracted at 333333333333 on develop; that repository's HEAD is now 222222222222 on develop — frontend results may be stale. Re-run 'slnmap analyze-ts'.",
            note);
    }

    [Fact]
    public async Task BothRepositoriesMoved_TwoLines()
    {
        await using var store = await StoreAsync(
            backend: new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: false),
            frontend: new GitProvenance(FrontendRoot, FrontendSha, "develop", Dirty: false));
        var git = new PerRootGitReader
        {
            [BackendRoot] = new GitProvenance(BackendRoot, NewSha, "main", null),
            [FrontendRoot] = new GitProvenance(FrontendRoot, NewSha, "develop", null),
        };

        string? note = await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git));

        Assert.NotNull(note);
        string[] lines = note.Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("Warning: the graph was built at 111111111111", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("Warning: the frontend call sites were extracted at 333333333333", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneRepositoryOneCommitForBoth_OneLineNamingBothReruns()
    {
        var built = new GitProvenance(BackendRoot, BuiltSha, "main", Dirty: false);
        await using var store = await StoreAsync(backend: built, frontend: built);
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, NewSha, "main", null) };

        string? note = await new SlnmapQueries(store).StaleGraphNoteAsync(new GitHeadCache(git));

        Assert.NotNull(note);
        Assert.DoesNotContain('\n', note);
        Assert.EndsWith("Re-run 'slnmap analyze' and 'slnmap analyze-ts'.", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeadCache_ReusesOneReadWithinTheWindow_ThenReadsAgain()
    {
        var time = new ManualTime();
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, BuiltSha, "main", null) };
        var cache = new GitHeadCache(git, time, TimeSpan.FromSeconds(5));

        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(BuiltSha, (await cache.GetHeadAsync(BackendRoot))?.Commit);
        }

        Assert.Single(git.Requests); // twenty queries, one git process

        // A checkout happens; within the window the cached HEAD is still served...
        git.Head = new GitProvenance(BackendRoot, NewSha, "main", null);
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(BuiltSha, (await cache.GetHeadAsync(BackendRoot))?.Commit);

        // ...and once it expires, the new HEAD shows.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(NewSha, (await cache.GetHeadAsync(BackendRoot))?.Commit);
        Assert.Equal(2, git.Requests.Count);

        // Each repository has its own entry.
        await cache.GetHeadAsync(FrontendRoot);
        Assert.Equal(3, git.Requests.Count);
    }

    [Fact]
    public async Task HeadCache_ConcurrentCallers_ShareOneRead()
    {
        var git = new FakeGitReader { Head = new GitProvenance(BackendRoot, BuiltSha, "main", null) };
        var cache = new GitHeadCache(git, new ManualTime());

        var heads = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => cache.GetHeadAsync(BackendRoot))));

        Assert.All(heads, static h => Assert.Equal(BuiltSha, h?.Commit));
        Assert.Single(git.Requests);
    }

    private async Task<SqliteGraphStore> StoreAsync(GitProvenance? backend = null, GitProvenance? frontend = null)
    {
        var store = new SqliteGraphStore(Path.Combine(_directory, $"graph-{Guid.NewGuid():N}.db"));
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.LastAnalyzed] = "2026-12-01T00:00:00.0000000+00:00",
        };
        GraphProvenance.Write(meta, ProvenanceSide.Backend, backend);
        GraphProvenance.Write(meta, ProvenanceSide.Frontend, frontend);

        var graph = new CodeGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Order", "Shop.Order", "Order.cs"));
        await store.SaveAsync(graph, [], meta);
        return store;
    }

    /// <summary>Answers per repository root.</summary>
    private sealed class PerRootGitReader : Dictionary<string, GitProvenance?>, IGitReader
    {
        public PerRootGitReader()
            : base(StringComparer.Ordinal)
        {
        }

        public Task<GitProvenance?> ReadAsync(string directory, bool includeDirty, CancellationToken cancellationToken = default) =>
            Task.FromResult(TryGetValue(directory, out var head) ? head : null);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
