using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// Shortens a tool's answer without dropping anything a reader needs. An agent pays for every
/// character, and on a real solution most of them repeat: the same absolute directory on every row,
/// and the namespace of every parameter type. Applied once, where every tool call passes
/// (<see cref="ShapedFailureTool"/>), so the queries keep producing full names and paths.
/// </summary>
/// <remarks>
/// A shortened name still works as input: <see cref="SlnmapQueries"/> resolves a parameter list written
/// with short type names, and lists the candidates when two overloads differ only by namespace.
/// <c>slnmap serve --full</c> turns this off for scripts that read the output.
/// </remarks>
internal static partial class AnswerCompactor
{
    /// <summary>Fewer repeats than this cost less than the line that explains them.</summary>
    private const int MinimumPaths = 2;

    /// <summary>
    /// The tools whose rows are symbols from the graph. The others print source code or expressions as
    /// written, where "Name(System.X)" is text to leave alone.
    /// </summary>
    private static readonly HashSet<string> ToolsListingSymbols = new(StringComparer.Ordinal)
    {
        "find_symbol", "get_dependencies", "impact_analysis", "find_usages", "find_implementations",
        "find_tests_for_symbol", "find_unused_symbols", "get_attribute_usages", "find_callers_of_external",
        "list_endpoints", "find_endpoint", "explain",
    };

    /// <param name="answer">What the tool answered, with names and paths in full.</param>
    /// <param name="toolName">The tool that answered.</param>
    /// <param name="solutionPath">The solution the graph was built from.</param>
    /// <param name="frontendRoot">The repository of the frontend, which is often not under the solution's directory.</param>
    public static string Compact(string answer, string toolName, string? solutionPath, string? frontendRoot = null)
    {
        bool listsSymbols = ToolsListingSymbols.Contains(toolName);
        string text = listsSymbols ? ShortenParameterTypes(answer) : answer;
        string solutionRoot = solutionPath is null ? string.Empty : DirectoryOf(solutionPath);
        string otherRoot = (frontendRoot ?? string.Empty).TrimEnd('/', '\\');

        (string relative, int inSolution) = MakePathsRelative(text, solutionRoot);
        (relative, int inFrontend) = MakePathsRelative(relative, otherRoot);
        if (inSolution + inFrontend < MinimumPaths)
        {
            return text;
        }

        string note = inFrontend == 0 ? solutionRoot : inSolution == 0 ? otherRoot : $"{solutionRoot}, frontend ones to {otherRoot}";
        return $"{(listsSymbols ? DropRepeatedPaths(relative) : relative)}{Environment.NewLine}(paths are relative to {note})";
    }

    /// <summary>"src/a/Box.tsx#Box — src/a/Box.tsx:12" → "src/a/Box.tsx#Box — line 12": a React symbol is named by its file.</summary>
    private static string DropRepeatedPaths(string answer) =>
        RepeatedPath().Replace(answer, static row =>
            row.Groups["symbol"].Value + (row.Groups["line"].Success ? $" — line {row.Groups["line"].Value}" : string.Empty));

    /// <summary>"Get(Ns.Order, System.Threading.CancellationToken)" → "Get(Order, CancellationToken)", on every line but the first.</summary>
    private static string ShortenParameterTypes(string answer)
    {
        int firstRow = answer.IndexOf('\n', StringComparison.Ordinal) + 1;
        return firstRow == 0
            ? answer
            : answer[..firstRow] + string.Join('\n', answer[firstRow..].Split('\n').Select(static line =>
            {
                // What follows the separator is a line of code, to be shown as it is written.
                int code = line.IndexOf(SlnmapQueries.CodeSeparator, StringComparison.Ordinal);
                string symbol = code < 0 ? line : line[..code];
                return ParameterList().Replace(symbol, static list => Qualifier().Replace(list.Value, string.Empty)) + (code < 0 ? string.Empty : line[code..]);
            }));
    }

    /// <summary>Path.GetDirectoryName for a path of either system: a graph can be read on another one than it was made on.</summary>
    private static string DirectoryOf(string path) => path[..Math.Max(path.LastIndexOfAny(['/', '\\']), 0)].TrimEnd('/', '\\');

    private static (string Text, int Count) MakePathsRelative(string answer, string root)
    {
        // "/api" or "/app", as in a container, is also how a route starts, and saves next to nothing.
        bool windows = root.Length > 1 && root[1] == ':';
        if (root.Length <= 3 || (!windows && root.LastIndexOf('/') <= 0))
        {
            return (answer, 0);
        }

        // Not in the middle of a longer path: "/home/me/work/repo/A.cs" is not under "/work/repo".
        var underRoot = new Regex(
            @"(?<![\w.\-/\\])" + Regex.Escape(root) + @"[/\\](?<path>[^\r\n:]*)",
            RegexOptions.CultureInvariant | (windows ? RegexOptions.IgnoreCase : RegexOptions.None));
        int count = 0;
        string text = underRoot.Replace(answer, match =>
        {
            // "Solution: C:\repo\App.sln" is itself the answer to where things are.
            int lineStart = answer.LastIndexOf('\n', match.Index) + 1;
            if (answer.AsSpan(lineStart).StartsWith("Solution:", StringComparison.Ordinal))
            {
                return match.Value;
            }

            count++;
            return match.Groups["path"].Value.Replace('\\', '/');
        });
        return (text, count);
    }

    [GeneratedRegex(@"(?<=\] )(?<symbol>(?<path>[^\r\n#]+?)(?:#[^\s]+)?) — \k<path>(?::(?<line>\d+))?(?=[ \r\n]|$)")]
    private static partial Regex RepeatedPath();

    /// <summary>A parameter list right after a name; one with nested parentheses (a tuple) is left as it is.</summary>
    [GeneratedRegex(@"(?<=[\w>])\([^()\r\n]*\)")]
    private static partial Regex ParameterList();

    [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])")]
    private static partial Regex Qualifier();
}
