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
        "list_endpoints", "find_endpoint",
    };

    public static string Compact(string answer, string toolName, string? solutionPath)
    {
        string text = ToolsListingSymbols.Contains(toolName) ? ShortenParameterTypes(answer) : answer;
        return solutionPath is null ? text : MakePathsRelative(text, Path.GetDirectoryName(solutionPath));
    }

    /// <summary>"Get(Ns.Order, System.Threading.CancellationToken)" → "Get(Order, CancellationToken)", on every line but the first.</summary>
    private static string ShortenParameterTypes(string answer)
    {
        int firstRow = answer.IndexOf('\n', StringComparison.Ordinal) + 1;
        return firstRow == 0
            ? answer
            : answer[..firstRow] + ParameterList().Replace(
                answer[firstRow..], static list => Qualifier().Replace(list.Value, string.Empty));
    }

    private static string MakePathsRelative(string answer, string? root)
    {
        if (string.IsNullOrEmpty(root) || root.Length <= 3)
        {
            return answer;
        }

        root = root.TrimEnd('/', '\\');
        var underRoot = new Regex(Regex.Escape(root) + @"[/\\](?<path>[^\r\n:]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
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
        return count < MinimumPaths
            ? answer
            : $"{text}{Environment.NewLine}(paths are relative to {root})";
    }

    /// <summary>A parameter list right after a name; one with nested parentheses (a tuple) is left as it is.</summary>
    [GeneratedRegex(@"(?<=[\w>])\([^()\r\n]*\)")]
    private static partial Regex ParameterList();

    [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])")]
    private static partial Regex Qualifier();
}
