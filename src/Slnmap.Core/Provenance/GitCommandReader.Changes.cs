using System.Globalization;
using System.Text.RegularExpressions;

namespace Slnmap.Core.Provenance;

public sealed partial class GitCommandReader
{
    /// <summary>
    /// Ceiling for every git command of <see cref="ReadChangesAsync"/>. A diff reads each file that differs, and someone
    /// waits for the answer: on a busy machine a late one is worth more than none.
    /// </summary>
    public static readonly TimeSpan DiffTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The files whose lines are worth reading: what the graph is made of.</summary>
    private static readonly string[] SourcePatterns =
        ["*.cs", "*.ts", "*.tsx", "*.js", "*.jsx", "*.mts", "*.cts", "*.mjs", "*.cjs"];

    /// <summary>
    /// What is different in the work tree that contains <paramref name="directory"/>. With
    /// <paramref name="baseRef"/>, since HEAD left it (<c>git merge-base</c>), so that what others put on that
    /// branch meanwhile does not count; without, since HEAD. Uncommitted and untracked files are always in it.
    /// Returns the reason instead when git cannot tell. Never throws, except when cancelled.
    /// </summary>
    public async Task<(GitChanges? Changes, string? Problem)> ReadChangesAsync(
        string directory, string? baseRef = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!Directory.Exists(directory))
        {
            return (null, $"{directory} is not on this machine.");
        }

        string? git = Path.IsPathRooted(_gitExecutable) ? _gitExecutable : ResolveOnPath(_gitExecutable);
        if (git is null || !File.Exists(git))
        {
            return (null, "git was not found on PATH.");
        }

        // Never "no such repository" or "no such commit" of a git that did not get to say so.
        string noAnswer = $"git could not be run in {directory}, or did not answer within {DiffTimeout.TotalSeconds:0} seconds.";
        if (await RunAsync(git, directory, ["rev-parse", "--show-toplevel", "HEAD", "--show-prefix"], DiffTimeout, cancellationToken).ConfigureAwait(false) is not { } where)
        {
            return (null, noAnswer);
        }

        string[] lines = where.ExitCode == 0 ? where.Stdout.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n') : [];
        if (lines.Length < 3 || !IsSha(lines[1]))
        {
            return (null, $"{directory} is not in a git repository with a commit.");
        }

        string root = RootAsNamed(directory, Path.GetFullPath(lines[0]), lines[2]);
        string commit = lines[1];
        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            // A name that starts with a dash would be read as an option.
            var named = baseRef.StartsWith('-') ? (ExitCode: 1, Stdout: string.Empty)
                : await RunAsync(git, root, ["rev-parse", "--verify", "--quiet", $"{baseRef}^{{commit}}"], DiffTimeout, cancellationToken).ConfigureAwait(false);
            if (named is not { } found)
            {
                return (null, noAnswer);
            }

            if (found.ExitCode != 0 || !IsSha(found.Stdout.Trim()))
            {
                return (null, $"there is no commit '{baseRef}' in {root}.");
            }

            if (await RunAsync(git, root, ["merge-base", found.Stdout.Trim(), "HEAD"], DiffTimeout, cancellationToken).ConfigureAwait(false) is not { } common)
            {
                return (null, noAnswer);
            }

            if (common.ExitCode != 0 || !IsSha(common.Stdout.Trim()))
            {
                return (null, $"HEAD and '{baseRef}' have no commit in common in {root} (a shallow clone does not have it: fetch the whole history).");
            }

            commit = common.Stdout.Trim();
        }

        // A repository's own config must not run anything (fsmonitor, an external diff, a textconv) nor change the format.
        string[] diff = ["-c", "core.fsmonitor=false", "-c", "core.quotepath=off", "diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=all"];
        var names = RunAsync(git, root, [.. diff, "--name-status", "-z", commit], DiffTimeout, cancellationToken);
        var untracked = RunAsync(git, root, ["-c", "core.fsmonitor=false", "ls-files", "--others", "--exclude-standard", "-z"], DiffTimeout, cancellationToken);
        var patch = RunAsync(git, root, [.. diff, "--unified=0", "--src-prefix=a/", "--dst-prefix=b/", commit, "--", .. SourcePatterns], DiffTimeout, cancellationToken);
        await Task.WhenAll(names, untracked, patch).ConfigureAwait(false);
        if (await names.ConfigureAwait(false) is not { ExitCode: 0 } changed
            || await untracked.ConfigureAwait(false) is not { ExitCode: 0 } others
            || await patch.ConfigureAwait(false) is not { ExitCode: 0 } hunks)
        {
            return (null, $"git could not compare {root} with {commit[..12]}.");
        }

        var linesOf = ParsePatch(hunks.Stdout);
        var files = new SortedDictionary<string, GitChangedFile>(StringComparer.Ordinal);
        string[] fields = changed.Stdout.Split('\0');
        for (int i = 0; i + 1 < fields.Length; i += 2)
        {
            var kind = fields[i] switch { "A" => GitChangeKind.Added, "D" => GitChangeKind.Deleted, _ => GitChangeKind.Edited };
            files[fields[i + 1]] = new GitChangedFile(fields[i + 1], kind, kind == GitChangeKind.Edited ? linesOf.GetValueOrDefault(fields[i + 1]) ?? [] : []);
        }

        foreach (string path in others.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // Deleted in the index and written again: the file is there, so it is not a deleted one.
            files[path] = new GitChangedFile(path, GitChangeKind.Added, []);
        }

        return (new GitChanges(root, commit, [.. files.Values]), null);
    }

    /// <summary>
    /// The root by the name the caller knows its folder by. Git answers with links resolved, and the paths of
    /// the graph are the ones the solution was opened with.
    /// </summary>
    private static string RootAsNamed(string directory, string resolvedRoot, string prefix)
    {
        string? named = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        foreach (string _ in prefix.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            named = Path.GetDirectoryName(named);
        }

        return named is not null && (Directory.Exists(Path.Combine(named, ".git")) || File.Exists(Path.Combine(named, ".git"))) ? named : resolvedRoot;
    }

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(?<first>\d+)(?:,(?<count>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    /// <summary>The changed lines of each file of a <c>git diff --unified=0</c>, by the file's path now.</summary>
    private static Dictionary<string, IReadOnlyList<GitChangedLines>> ParsePatch(string patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var files = new Dictionary<string, IReadOnlyList<GitChangedLines>>(StringComparer.Ordinal);
        List<GitChangedLines>? lines = null;
        List<string> removed = [];
        bool inHeader = false;
        foreach (string raw in patch.Split('\n'))
        {
            // Only in front of a hunk: a removed line "-- x" is written "--- x", and an added one can look like a header too.
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                (inHeader, lines) = (true, null);
            }
            else if (inHeader && raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                lines = PathOf(raw[4..]) is { } path ? [] : null;
                if (lines is not null)
                {
                    files[PathOf(raw[4..])!] = lines;
                }
            }
            else if (lines is not null && HunkHeader().Match(raw) is { Success: true } hunk)
            {
                inHeader = false;
                int count = hunk.Groups["count"] is { Success: true } written ? int.Parse(written.Value, CultureInfo.InvariantCulture) : 1;
                removed = [];
                lines.Add(new GitChangedLines(int.Parse(hunk.Groups["first"].Value, CultureInfo.InvariantCulture), count, removed));
            }
            else if (!inHeader && raw.StartsWith('-'))
            {
                removed.Add(raw[1..].TrimEnd('\r'));
            }
        }

        return files;
    }

    /// <summary>"b/src/A.cs" → "src/A.cs"; null for /dev/null. Git ends a path with a space in it with a tab, and quotes one with a quote.</summary>
    private static string? PathOf(string written)
    {
        string path = written.TrimEnd('\r').TrimEnd('\t');
        if (path.Length > 1 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        return path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : null;
    }
}
