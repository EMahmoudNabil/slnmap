using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// `analyze` / `analyze-ts` record the commit, branch and dirty flag of the repository
/// they read, so a stale graph can say it is stale. Recording is best-effort — no git, no
/// repository or a failing git records nothing and never fails the run — and a run that records
/// nothing must also drop what an earlier run recorded.
/// </summary>
public sealed class GraphProvenanceTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherSha = "fedcba9876543210fedcba9876543210fedcba98";

    [Fact]
    public async Task Record_WritesCommitBranchDirtyAndRoot()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "kept" };
        var git = new FakeGitReader { Head = new GitProvenance("/repos/shop", Sha, "feature/orders", Dirty: true) };

        var recorded = await GraphProvenance.RecordAsync(meta, ProvenanceSide.Backend, git, "/repos/shop/src");

        Assert.NotNull(recorded);
        Assert.Equal(Sha, meta[MetaKeys.GitCommit]);
        Assert.Equal("feature/orders", meta[MetaKeys.GitBranch]);
        Assert.Equal("true", meta[MetaKeys.GitDirty]);
        Assert.Equal("/repos/shop", meta[MetaKeys.GitRepoRoot]);
        Assert.Equal("kept", meta[MetaKeys.LastAnalyzed]);
        Assert.Equal(("/repos/shop/src", true), Assert.Single(git.Requests)); // the dirty flag is asked for at analysis time
        Assert.DoesNotContain(meta.Keys, static k => k.StartsWith("frontend_git_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Record_DetachedHeadAndUnknownDirty_LeaveThoseKeysOut()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        var git = new FakeGitReader { Head = new GitProvenance("/repos/shop", Sha, Branch: null, Dirty: null) };

        await GraphProvenance.RecordAsync(meta, ProvenanceSide.Backend, git, "/repos/shop");

        Assert.Equal(Sha, meta[MetaKeys.GitCommit]);
        Assert.False(meta.ContainsKey(MetaKeys.GitBranch));
        Assert.False(meta.ContainsKey(MetaKeys.GitDirty));

        var read = GraphProvenance.Read(meta, ProvenanceSide.Backend);
        Assert.NotNull(read);
        Assert.Null(read.Branch);
        Assert.Equal("0123456789ab on detached HEAD", read.Describe());
    }

    [Fact]
    public async Task Record_NoGit_RecordsNothing_AndDropsAnEarlierRunsRecord()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphProvenance.Write(meta, ProvenanceSide.Backend, new GitProvenance("/repos/shop", OtherSha, "main", Dirty: false));
        GraphProvenance.Write(meta, ProvenanceSide.Frontend, new GitProvenance("/repos/web", OtherSha, "main", Dirty: false));

        var recorded = await GraphProvenance.RecordAsync(meta, ProvenanceSide.Backend, new FakeGitReader { Head = null }, "/not/a/repo");

        Assert.Null(recorded);
        Assert.Null(GraphProvenance.Read(meta, ProvenanceSide.Backend));
        Assert.DoesNotContain(meta.Keys, static k => k.StartsWith("git_", StringComparison.Ordinal));
        Assert.NotNull(GraphProvenance.Read(meta, ProvenanceSide.Frontend)); // the other producer's record is not this run's to drop
    }

    [Fact]
    public async Task Record_ReaderThrows_RecordsNothing_NeverFailsTheRun()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        var git = new FakeGitReader { Throw = new InvalidOperationException("git exploded") };

        var recorded = await GraphProvenance.RecordAsync(meta, ProvenanceSide.Frontend, git, "/repos/web");

        Assert.Null(recorded);
        Assert.Empty(meta);
    }

    [Fact]
    public async Task Record_Frontend_UsesItsOwnKeys()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphProvenance.Write(meta, ProvenanceSide.Backend, new GitProvenance("/repos/shop", Sha, "main", Dirty: false));
        var git = new FakeGitReader { Head = new GitProvenance("/repos/web", OtherSha, "develop", Dirty: false) };

        await GraphProvenance.RecordAsync(meta, ProvenanceSide.Frontend, git, "/repos/web/app");

        Assert.Equal(OtherSha, meta[MetaKeys.FrontendGitCommit]);
        Assert.Equal("develop", meta[MetaKeys.FrontendGitBranch]);
        Assert.Equal("false", meta[MetaKeys.FrontendGitDirty]);
        Assert.Equal("/repos/web", meta[MetaKeys.FrontendGitRepoRoot]);
        Assert.Equal(Sha, meta[MetaKeys.GitCommit]); // backend untouched
        Assert.Equal(new GitProvenance("/repos/web", OtherSha, "develop", false), GraphProvenance.Read(meta, ProvenanceSide.Frontend));
    }

    [Theory]
    [InlineData(ProvenanceSide.Backend)]
    [InlineData(ProvenanceSide.Frontend)]
    public void KeysOf_IsExactlyWhatAFullRecordWrites_ForThatSideOnly(ProvenanceSide side)
    {
        // An in-place writer removes the keys of this list a run did not write; one missing here
        // would let an earlier run's value outlive it.
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphProvenance.Write(meta, side, new GitProvenance("/repos/shop", Sha, "main", Dirty: true));

        Assert.Equal(meta.Keys.Order(StringComparer.Ordinal), GraphProvenance.KeysOf(side).Order(StringComparer.Ordinal));

        var other = side == ProvenanceSide.Backend ? ProvenanceSide.Frontend : ProvenanceSide.Backend;
        Assert.Empty(GraphProvenance.KeysOf(side).Intersect(GraphProvenance.KeysOf(other)));
    }

    [Fact]
    public void Read_NothingRecorded_IsNull()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "2026-12-01T00:00:00Z" };

        Assert.Null(GraphProvenance.Read(meta, ProvenanceSide.Backend));
        Assert.Null(GraphProvenance.Read(meta, ProvenanceSide.Frontend));
    }

    [Fact]
    public void Describe_ShortensTheCommit_AndMarksDirty()
    {
        Assert.Equal("0123456789ab on main (dirty)", new GitProvenance("/r", Sha, "main", Dirty: true).Describe());
        Assert.Equal("0123456789ab on main", new GitProvenance("/r", Sha, "main", Dirty: false).Describe());
        Assert.True(new GitProvenance("/r", Sha, "main", true).SameCommitAs(new GitProvenance("/x", Sha.ToUpperInvariant(), null, null)));
    }

    [Fact]
    public void ParseRevParse_ReadsRootCommitAndBranch()
    {
        string root = Path.GetTempPath();
        var onBranch = GitCommandReader.ParseRevParseOutput($"{root}\n{Sha}\nrefs/heads/feature/orders\n");
        Assert.NotNull(onBranch);
        Assert.Equal(Path.GetFullPath(root), onBranch.RepoRoot);
        Assert.Equal(Sha, onBranch.Commit);
        Assert.Equal("feature/orders", onBranch.Branch);
        Assert.Null(onBranch.Dirty);

        var detached = GitCommandReader.ParseRevParseOutput($"{root}\r\n{Sha.ToUpperInvariant()}\r\nHEAD\r\n");
        Assert.NotNull(detached);
        Assert.Null(detached.Branch);
        Assert.Equal(Sha, detached.Commit); // normalized to lower case

        string sha256 = string.Concat(Enumerable.Repeat("ab", 32));
        Assert.Equal(sha256, GitCommandReader.ParseRevParseOutput($"{root}\n{sha256}\nrefs/heads/main")?.Commit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("fatal: not a git repository (or any of the parent directories): .git")]
    [InlineData("/repo\nHEAD\nrefs/heads/main")] // unborn branch: no SHA
    [InlineData("/repo\n0123456\nrefs/heads/main")] // abbreviated, not a full SHA
    [InlineData("/repo\n0123456789abcdef0123456789abcdef01234567")] // a line missing
    public void ParseRevParse_AnythingElse_IsNull(string stdout) =>
        Assert.Null(GitCommandReader.ParseRevParseOutput(stdout));

    [Fact]
    public async Task GitReader_InsideThisCheckout_ReadsTheRepositoryContainingTheDirectory()
    {
        if (!IsInsideGitWorkTree(TestPaths.RepoRoot))
        {
            return; // a source drop, not a checkout: nothing to read
        }

        var fromRoot = await new GitCommandReader().ReadAsync(TestPaths.RepoRoot, includeDirty: true);
        if (fromRoot is null)
        {
            return; // git is not installed here; the no-git tests below still run
        }

        Assert.Matches("^[0-9a-f]{40}([0-9a-f]{24})?$", fromRoot.Commit);
        Assert.True(File.Exists(Path.Combine(fromRoot.RepoRoot, "Slnmap.sln")), fromRoot.RepoRoot);
        Assert.NotNull(fromRoot.Dirty);

        // From a subdirectory (where a solution usually sits): the same repository and commit.
        var fromFixture = await new GitCommandReader().ReadAsync(TestPaths.FixtureSolutionDirectory, includeDirty: false);
        Assert.NotNull(fromFixture);
        Assert.Equal(fromRoot.RepoRoot, fromFixture.RepoRoot);
        Assert.Equal(fromRoot.Commit, fromFixture.Commit);
        Assert.Equal(fromRoot.Branch, fromFixture.Branch);
        Assert.Null(fromFixture.Dirty); // not asked for
    }

    [Fact]
    public async Task GitReader_OutsideAnyRepository_IsSilent()
    {
        string directory = Path.Combine(Path.GetTempPath(), "slnmap-provenance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (IsInsideGitWorkTree(directory))
            {
                return; // this machine's temp directory sits inside a repository
            }

            Assert.Null(await new GitCommandReader().ReadAsync(directory, includeDirty: true));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GitReader_GitNotInstalled_IsSilent()
    {
        var reader = new GitCommandReader("slnmap-no-such-git-" + Guid.NewGuid().ToString("N"));

        Assert.Null(await reader.ReadAsync(TestPaths.RepoRoot, includeDirty: true));
    }

    [Fact]
    public async Task GitReader_MissingDirectory_IsSilent()
    {
        string missing = Path.Combine(Path.GetTempPath(), "slnmap-provenance-missing", Guid.NewGuid().ToString("N"));

        Assert.Null(await new GitCommandReader().ReadAsync(missing, includeDirty: false));
    }

    /// <summary>Whether <paramref name="directory"/> or a parent holds a <c>.git</c> entry (a directory, or a worktree's file).</summary>
    internal static bool IsInsideGitWorkTree(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            string dotGit = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>An <see cref="IGitReader"/> answering from a settable value, recording every request.</summary>
internal sealed class FakeGitReader : IGitReader
{
    private readonly Lock _gate = new();
    private readonly List<(string Directory, bool IncludeDirty)> _requests = [];

    public GitProvenance? Head { get; set; }

    public Exception? Throw { get; set; }

    public IReadOnlyList<(string Directory, bool IncludeDirty)> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public Task<GitProvenance?> ReadAsync(string directory, bool includeDirty, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _requests.Add((directory, includeDirty));
        }

        return Throw is { } e ? Task.FromException<GitProvenance?>(e) : Task.FromResult(Head);
    }
}
