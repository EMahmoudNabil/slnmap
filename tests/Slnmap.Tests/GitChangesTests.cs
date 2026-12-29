using Slnmap.Core.Provenance;
using Xunit;

namespace Slnmap.Tests;

/// <summary>What git says is different, read from real repositories: files, lines, and the reason when it cannot tell.</summary>
public sealed class GitChangesTests : IDisposable
{
    private readonly GitSandbox _repo = new GitSandbox().Init();

    public GitChangesTests()
    {
        _repo.Write("src/A.cs", "one\ntwo\nthree\nfour\nfive\n");
        _repo.Write("src/B.cs", "b\n");
        _repo.Write("notes.md", "text\n");
        _repo.Commit();
    }

    public void Dispose() => _repo.Dispose();

    private async Task<GitChanges> ReadAsync(string? baseRef = null, string directory = "src")
    {
        var (changes, problem) = await new GitCommandReader().ReadChangesAsync(_repo.At(directory), baseRef);
        Assert.Null(problem);
        return changes!;
    }

    [Fact]
    public async Task NothingChanged_IsAnEmptyAnswer_NotAProblem()
    {
        var changes = await ReadAsync();
        Assert.Empty(changes.Files);
        Assert.Equal(_repo.Git("rev-parse", "HEAD").Trim(), changes.Commit);
        Assert.Equal(_repo.Root, changes.Root);
    }

    [Fact]
    public async Task EditedStagedUntrackedAndDeletedFiles_AreAllThere_WithTheLinesOfTheEditedOnes()
    {
        _repo.Edit("src/A.cs", "two\n", "2\nand\n");
        _repo.Write("notes.md", "other text\n");
        _repo.Write("src/Staged.cs", "s\n");
        _repo.Git("add", "src/Staged.cs");
        _repo.Write("src/New.cs", "n\n");
        File.Delete(_repo.At("src/B.cs"));

        var changes = await ReadAsync();

        Assert.Equal(
            [
                ("notes.md", GitChangeKind.Edited), ("src/A.cs", GitChangeKind.Edited), ("src/B.cs", GitChangeKind.Deleted),
                ("src/New.cs", GitChangeKind.Added), ("src/Staged.cs", GitChangeKind.Added),
            ],
            changes.Files.Select(static f => (f.Path, f.Kind)));
        var lines = Assert.Single(changes.Files[1].Lines);
        Assert.Equal((2, 2), (lines.First, lines.Count));
        Assert.Equal(["two"], lines.Removed);
        Assert.Empty(changes.Files[0].Lines); // not source code: that it changed is enough
    }

    [Fact]
    public async Task RemovedLines_ComeWithTheirText_AndTheLineTheyWereAfter()
    {
        _repo.Edit("src/A.cs", "two\nthree\n", string.Empty);
        var lines = Assert.Single(Assert.Single((await ReadAsync()).Files).Lines);
        Assert.Equal((1, 0), (lines.First, lines.Count));
        Assert.Equal(["two", "three"], lines.Removed);
    }

    /// <summary>A removed "-- x" is written "--- x" and an added "++ b/x" is written "+++ b/x", as the header of a file is.</summary>
    [Fact]
    public async Task LinesThatLookLikeTheHeaderOfADiff_AreLines()
    {
        _repo.Write("src/A.cs", "one\n-- a/src/B.cs\nthree\n");
        _repo.Commit();
        _repo.Write("src/A.cs", "one\n++ b/src/B.cs\nthree\nfour\n");

        var file = Assert.Single((await ReadAsync()).Files);
        Assert.Equal("src/A.cs", file.Path);
        Assert.Equal([(2, 1), (4, 1)], file.Lines.Select(static l => (l.First, l.Count)));
        Assert.Equal(["-- a/src/B.cs"], file.Lines[0].Removed);
    }

    [Theory]
    [InlineData("src/With space.cs")]
    [InlineData("src/Größe عربي.cs")]
    public async Task PathsOfEveryKind_KeepTheirLines(string path)
    {
        _repo.Write(path, "one\ntwo\n");
        _repo.Commit();
        _repo.Edit(path, "two", "2");

        var file = Assert.Single((await ReadAsync()).Files);
        Assert.Equal(path, file.Path);
        Assert.Equal(2, Assert.Single(file.Lines).First);
    }

    [Fact]
    public async Task WithABase_ItIsWhatHappenedSinceTheBranchLeftIt_AndNotWhatOthersPutThere()
    {
        _repo.Git("switch", "--quiet", "--create", "feature");
        _repo.Edit("src/A.cs", "five", "5");
        _repo.Commit();
        _repo.Git("switch", "--quiet", "main");
        _repo.Write("src/ByOthers.cs", "o\n");
        _repo.Commit();
        _repo.Git("switch", "--quiet", "feature");
        _repo.Write("src/New.cs", "n\n");

        var changes = await ReadAsync("main");
        Assert.Equal(["src/A.cs", "src/New.cs"], changes.Files.Select(static f => f.Path));
        Assert.Equal(_repo.Git("merge-base", "main", "feature").Trim(), changes.Commit);
        Assert.Equal(["src/New.cs"], (await ReadAsync()).Files.Select(static f => f.Path));
    }

    /// <summary>A rename is a file that went and one that came: the graph knows the symbols by the path they have now.</summary>
    [Fact]
    public async Task ARenamedFile_IsADeletedAndAnAddedOne()
    {
        _repo.Git("mv", "src/A.cs", "src/C.cs");
        Assert.Equal(
            [("src/A.cs", GitChangeKind.Deleted), ("src/C.cs", GitChangeKind.Added)],
            (await ReadAsync()).Files.Select(static f => (f.Path, f.Kind)));
    }

    [Theory]
    [InlineData("no-such-branch")]
    [InlineData("--output=stolen.txt")]
    public async Task ABaseThatIsNotThere_IsSaid_AndNeverReadAsAnOption(string baseRef)
    {
        var (changes, problem) = await new GitCommandReader().ReadChangesAsync(_repo.Root, baseRef);
        Assert.Null(changes);
        Assert.Contains($"no commit '{baseRef}'", problem, StringComparison.Ordinal);
        Assert.False(File.Exists(_repo.At("stolen.txt")));
    }

    [Fact]
    public async Task BranchesWithNothingInCommon_AreSaidToBe()
    {
        _repo.Git("switch", "--quiet", "--orphan", "other");
        _repo.Write("src/A.cs", "x\n");
        _repo.Commit();
        var (changes, problem) = await new GitCommandReader().ReadChangesAsync(_repo.Root, "main");
        Assert.Null(changes);
        Assert.Contains("no commit in common", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutARepositoryOrAFolderOrGit_TheReasonIsGiven()
    {
        using var plain = new GitSandbox();
        Assert.Contains("not in a git repository", (await new GitCommandReader().ReadChangesAsync(plain.Root)).Problem, StringComparison.Ordinal);
        Assert.Contains("not in a git repository", (await new GitCommandReader().ReadChangesAsync(plain.Init().Root)).Problem, StringComparison.Ordinal); // no commit yet
        Assert.Contains("not on this machine", (await new GitCommandReader().ReadChangesAsync(plain.At("gone"))).Problem, StringComparison.Ordinal);
        _repo.Write("no-program", "text\n");
        Assert.Contains("could not be run", (await new GitCommandReader(_repo.At("no-program")).ReadChangesAsync(_repo.Root)).Problem, StringComparison.Ordinal); // not: no repository
        Assert.Contains("git was not found", (await new GitCommandReader("no-such-git").ReadChangesAsync(_repo.Root)).Problem, StringComparison.Ordinal);
    }
}
