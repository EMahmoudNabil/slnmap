using System.Diagnostics;

namespace Slnmap.Tests;

/// <summary>A real git repository in a throwaway folder, untouched by the git settings of the machine.</summary>
internal sealed class GitSandbox : IDisposable
{
    public GitSandbox(string? name = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "slnmap-git", Guid.NewGuid().ToString("N"), name ?? "repo");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string At(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text.ReplaceLineEndings("\n"));
    }

    /// <summary>Changes a file that is there; the text to replace has to be in it once.</summary>
    public void Edit(string path, string from, string to)
    {
        string text = File.ReadAllText(At(path));
        from = from.ReplaceLineEndings("\n");
        if (text.Split(from).Length != 2)
        {
            throw new InvalidOperationException($"'{from}' is not once in {path}.");
        }

        Write(path, text.Replace(from, to, StringComparison.Ordinal));
    }

    public GitSandbox Init()
    {
        Git("init", "--quiet", "--initial-branch=main");
        return this;
    }

    public void Commit(string message = "x")
    {
        Git("add", "--all");
        Git("commit", "--quiet", "--message", message);
    }

    public string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in (string[])["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", "-c", "core.hooksPath=none", .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        using var git = Process.Start(start)!;
        var problem = git.StandardError.ReadToEndAsync();
        string output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {problem.Result}");
    }

    public void Dispose()
    {
        try
        {
            string folder = Path.GetDirectoryName(Root)!;
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
            }

            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
