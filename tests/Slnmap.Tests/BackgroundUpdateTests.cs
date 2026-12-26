using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>`serve --auto-update`: when an update is started, when it is not, and what an answer says meanwhile.</summary>
public sealed class BackgroundUpdateTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "slnmap-tests", Guid.NewGuid().ToString("N") + ".cs");
    private int _runs;

    public BackgroundUpdateTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, "class A;");
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow.AddMinutes(-1));
    }

    public void Dispose() => File.Delete(_file);

    [Fact]
    public async Task ChangedFile_StartsOneUpdate_AndTheSameRefusalIsNotTriedAgain()
    {
        var updates = Updates(exitCode: 2, "Not updated: X.csproj changed.\nRun 'slnmap analyze X.sln'.");

        updates.Consider(Changed(_file));
        await updates.Running;
        updates.Consider(Changed(_file));
        await updates.Running;

        Assert.Equal(1, _runs);
        Assert.Equal("X.csproj changed", updates.Refusal);
        Assert.Contains("until 'slnmap analyze' runs again (X.csproj changed).", ChangeNote.For(Changed(_file), null, string.Empty, updates), StringComparison.Ordinal);

        // Another edit can be one that can be read.
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow.AddSeconds(-30));
        updates.Consider(Changed(_file));
        await updates.Running;
        Assert.Equal(2, _runs);
    }

    [Fact]
    public async Task WhileItRuns_TheAnswerSaysSo()
    {
        var updates = Updates(exitCode: 0, string.Empty);
        updates.Consider(Changed(_file));

        Assert.Contains("is not in the graph yet: it is being updated.", ChangeNote.For(Changed(_file), null, string.Empty, updates), StringComparison.Ordinal);
        await updates.Running;
        Assert.Null(updates.Refusal);
    }

    [Fact]
    public async Task FrontendFile_OrTooLittleMemory_StartsNone()
    {
        var updates = Updates(exitCode: 0, string.Empty);
        updates.Consider(Changed(Path.ChangeExtension(_file, ".tsx")));
        await updates.Running;
        Assert.Equal(0, _runs);

        var tight = Updates(exitCode: 0, string.Empty, free: 200L * 1024 * 1024);
        tight.Consider(Changed(_file));
        await tight.Running;
        Assert.Equal(0, _runs);
        Assert.Contains("updated when more memory is free", ChangeNote.For(Changed(_file), null, string.Empty, tight), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileBeingWritten_IsWaitedFor()
    {
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow);
        var updates = Updates(exitCode: 0, string.Empty, quietSeconds: 1);
        updates.Consider(Changed(_file));
        Assert.Equal(0, _runs);

        await updates.Running;
        Assert.Equal(1, _runs);
        Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(_file) >= TimeSpan.FromSeconds(1));
    }

    private static SourceChanges Changed(string path) =>
        new(new Dictionary<string, ChangedSource> { [path] = new(path, SourceChangeKind.Edited, static () => null) }, true, true);

    private BackgroundUpdate Updates(int exitCode, string error, long free = 8L * 1024 * 1024 * 1024, double quietSeconds = 0) =>
        new(
            _ =>
            {
                Interlocked.Increment(ref _runs);
                return Task.FromResult((exitCode, error));
            },
            () => free, TimeSpan.FromSeconds(quietSeconds), CancellationToken.None);
}
