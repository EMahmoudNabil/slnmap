using System.Diagnostics;
using System.Text;

namespace Slnmap.Core.Provenance;

/// <summary>
/// Reads git state by running the git CLI with a short timeout — two processes at most:
/// <c>git rev-parse --show-toplevel HEAD --symbolic-full-name HEAD</c> (root, commit and branch in
/// one call) and, when asked, <c>git status --porcelain</c> for the dirty flag. The git CLI rather
/// than reading <c>.git</c> by hand: worktrees, packed refs and the reftable format all just work,
/// and the dirty flag needs git's index comparison anyway. Every failure — git missing, not a
/// repository, no commit yet, a timeout — is a <see langword="null"/> result, never an exception.
/// </summary>
public sealed partial class GitCommandReader : IGitReader
{
    /// <summary>Ceiling for <c>git rev-parse</c>, which reads a handful of files: anything near it means a hung git.</summary>
    public static readonly TimeSpan RevParseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Ceiling for <c>git status</c>, which walks the work tree; on a timeout the dirty flag is unknown.</summary>
    public static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(10);

    private const string BranchRefPrefix = "refs/heads/";

    private readonly string _gitExecutable;

    /// <summary>Uses the <c>git</c> found on PATH.</summary>
    public GitCommandReader()
        : this("git")
    {
    }

    /// <param name="gitExecutable">
    /// A bare command name, resolved on PATH, or a full path. Tests pass a name that does not exist
    /// to prove the no-git path stays silent.
    /// </param>
    public GitCommandReader(string gitExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gitExecutable);
        _gitExecutable = gitExecutable;
    }

    public async Task<GitProvenance?> ReadAsync(string directory, bool includeDirty, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        string? git = Path.IsPathRooted(_gitExecutable) ? _gitExecutable : ResolveOnPath(_gitExecutable);
        if (git is null || !File.Exists(git))
        {
            return null;
        }

        var head = await RunAsync(git, directory, ["rev-parse", "--show-toplevel", "HEAD", "--symbolic-full-name", "HEAD"], RevParseTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (head is not { ExitCode: 0 } || ParseRevParseOutput(head.Value.Stdout) is not { } provenance)
        {
            return null;
        }

        if (!includeDirty)
        {
            return provenance;
        }

        // core.fsmonitor=false: a repository's own config can name an fsmonitor hook that
        // `git status` would execute — slnmap reads arbitrary checkouts, so it never runs one.
        var status = await RunAsync(git, provenance.RepoRoot, ["-c", "core.fsmonitor=false", "status", "--porcelain"], StatusTimeout, cancellationToken)
            .ConfigureAwait(false);
        return status is { ExitCode: 0 } done
            ? provenance with { Dirty = !string.IsNullOrWhiteSpace(done.Stdout) }
            : provenance;
    }

    /// <summary>
    /// Parses the three lines <c>git rev-parse --show-toplevel HEAD --symbolic-full-name HEAD</c>
    /// prints: the work-tree root, HEAD's SHA, and <c>refs/heads/&lt;branch&gt;</c> (or <c>HEAD</c>
    /// when detached). <see langword="null"/> for anything else.
    /// </summary>
    public static GitProvenance? ParseRevParseOutput(string stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        string[] lines = stdout.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 3 || !IsSha(lines[1]))
        {
            return null;
        }

        string root;
        try
        {
            root = Path.GetFullPath(lines[0]);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string? branch = lines[2].StartsWith(BranchRefPrefix, StringComparison.Ordinal) && lines[2].Length > BranchRefPrefix.Length
            ? lines[2][BranchRefPrefix.Length..]
            : null;
        return new GitProvenance(root, lines[1].ToLowerInvariant(), branch, Dirty: null);
    }

    /// <summary>A full SHA-1 (40) or SHA-256 (64) object name.</summary>
    private static bool IsSha(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    /// <summary>
    /// PATH (+ PATHEXT on Windows) resolution to a full path. Starting a bare name would let
    /// Windows' CreateProcess look in the current directory first — a <c>git.exe</c> planted in
    /// an analyzed checkout must never run — so only absolute PATH entries are searched.
    /// </summary>
    private static string? ResolveOnPath(string name)
    {
        string[] extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (directory.Length == 0 || !Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            foreach (string extension in extensions)
            {
                string candidate = Path.Combine(directory, name + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<(int ExitCode, string Stdout)?> RunAsync(
        string git, string workingDirectory, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(git)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true, // never inherit stdin: under `slnmap serve` it is the MCP stream
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Read-only and non-interactive: no index.lock taken behind the user's back, no credential
        // prompt, and an inherited GIT_DIR (slnmap run from a git hook) can't redirect the read
        // away from the repository that actually contains the directory.
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (string variable in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
        {
            psi.Environment.Remove(variable);
        }

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (process is null)
        {
            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                cancellationToken.ThrowIfCancellationRequested();
                return null; // timed out
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already exited.
        }
    }
}
