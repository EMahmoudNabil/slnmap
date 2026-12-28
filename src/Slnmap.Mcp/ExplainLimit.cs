using System.Globalization;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// Shortens a long answer of <c>explain</c>. The code of the methods a handler calls gives way: the longest of
/// them are shown by what they check, as methods that are too long to show are anyway, and no more of them than it
/// takes. Then each method keeps its first checks, those that refuse before those that filter. The code that was
/// asked for stays whole, and an answer can be longer than this for it: whoever asked would open its file for the
/// rest, and pay for the same lines and one more question.
/// </summary>
/// <remarks>
/// Works on the finished answer, because its length is known only when the names and paths are shortened. An
/// answer without such code, like the checks of a whole feature, stays whole: it is read to find what is missing.
/// </remarks>
internal static partial class ExplainLimit
{
    /// <summary>15,000 characters with the notes that are added before the answer.</summary>
    private const int LengthMax = 14_500;
    private const int ChecksShown = 8;
    private const int ChecksShownAtLeast = 3;

    /// <summary>Leaving out less than this is not worth the question that may follow.</summary>
    private const int LeastSaving = 200;

    private sealed class Block(string heading)
    {
        private int _checksShown = int.MaxValue;
        private bool _folded;

        public string Heading => heading;

        public List<string> Code { get; } = [];

        /// <summary>"... goes on to line 90.": the answer had cut this one already.</summary>
        public string? GoesOn { get; set; }

        /// <summary>Under a method that is not shown: "    12 | if (x) throw ...".</summary>
        public List<string> Checks { get; } = [];

        /// <summary>The checks of a method that the answer had left out already.</summary>
        public int ChecksBefore { get; set; }

        public string? MoreChecks { get; set; }

        public int Length => LengthOf(Lines());

        public IEnumerable<string> Lines()
        {
            if (_folded)
            {
                string lines = $"{Code.Count.ToString(CultureInfo.InvariantCulture)} lines";
                yield return $"{Heading} ({lines}{(Checks.Count > 0 ? ", only its checks" : string.Empty)})";
                foreach (string row in Code.Where(static r => TextOf(r).StartsWith('[')))
                {
                    yield return row;
                }
            }
            else
            {
                yield return Heading;
                foreach (string row in GoesOn is null ? Code : [.. Code, GoesOn])
                {
                    yield return row;
                }
            }

            // Those that refuse come first, and are shown in the order they are written.
            foreach (var (row, _) in Checks.Select(static (row, i) => (Row: row, At: i))
                .OrderBy(static c => c.Row.Contains("throw ", StringComparison.Ordinal) ? 0 : 1).Take(_checksShown).OrderBy(static c => c.At))
            {
                yield return row;
            }

            if (_checksShown < Checks.Count)
            {
                yield return $"    ...and {Checks.Count - _checksShown + ChecksBefore} more checks.";
            }
            else if (MoreChecks is not null)
            {
                yield return MoreChecks;
            }
        }

        /// <summary>Shows what the method checks instead of its code. False when that is not much shorter.</summary>
        public bool Fold()
        {
            int before = Length;
            var checks = MemberChecks.Of([.. Code.Select(static row => (NumberOf(row), TextOf(row)))]);
            Checks.AddRange(checks.Take(ChecksShown).Select(static c => $"    {c.Line.ToString(CultureInfo.InvariantCulture)}{SlnmapQueries.CodeSeparator}{c.Text}"));
            ChecksBefore = Math.Max(checks.Count - ChecksShown, 0);
            MoreChecks = ChecksBefore > 0 ? $"    ...and {ChecksBefore} more checks from line {checks[ChecksShown].Line.ToString(CultureInfo.InvariantCulture)} on." : null;
            _folded = true;
            if (before - Length >= LeastSaving)
            {
                return true;
            }

            Checks.Clear();
            MoreChecks = null;
            ChecksBefore = 0;
            _folded = false;
            return false;
        }

        public void ShowFewerChecks() => _checksShown = ChecksShownAtLeast;

        private static int NumberOf(string row) => int.Parse(row[..row.IndexOf(SlnmapQueries.CodeSeparator, StringComparison.Ordinal)], CultureInfo.InvariantCulture);

        private static string TextOf(string row) => row[(row.IndexOf(SlnmapQueries.CodeSeparator, StringComparison.Ordinal) + SlnmapQueries.CodeSeparator.Length)..];
    }

    public static string Fit(string answer, int length = LengthMax)
    {
        if (answer.Length <= length)
        {
            return answer;
        }

        var blocks = BlocksOf(answer);
        if (!blocks.Any(static b => b.Code.Count > 0 && Own().IsMatch(b.Heading)))
        {
            return answer;
        }

        int Over() => blocks.Sum(static b => b.Length) + LengthOf([Note]) - length;

        bool folded = false;
        foreach (var block in blocks.Where(static b => b.Code.Count > 0 && Called().IsMatch(b.Heading)).OrderByDescending(static b => b.Length))
        {
            if (Over() <= 0)
            {
                break;
            }

            folded |= block.Fold();
        }

        bool fewer = false;
        foreach (var block in blocks.Where(static b => b.Checks.Count > ChecksShownAtLeast).OrderByDescending(static b => b.Length))
        {
            if (Over() <= 0)
            {
                break;
            }

            block.ShowFewerChecks();
            fewer = true;
        }

        return folded || fewer ? string.Join(Environment.NewLine, blocks.SelectMany(static b => b.Lines()).Append(Note)) : answer;
    }

    private const string Note =
        "This answer was too long to show whole. Where a method has a number of lines instead of its code, explain with its name shows the code.";

    private static List<Block> BlocksOf(string answer)
    {
        var blocks = new List<Block>();
        foreach (string line in answer.Split('\n').Select(static l => l.TrimEnd('\r')))
        {
            var last = blocks.Count > 0 ? blocks[^1] : null;
            if (last is null)
            {
                blocks.Add(new Block(line));
            }
            else if (SlnmapQueries.IsSourceLine(line))
            {
                last.Code.Add(line);
            }
            else if (last.Code.Count > 0 && line.StartsWith("... goes on to line ", StringComparison.Ordinal))
            {
                last.GoesOn = line;
            }
            else if (LongMethod().IsMatch(last.Heading) && Check().IsMatch(line))
            {
                last.Checks.Add(line);
            }
            else if (last.Checks.Count > 0 && MoreChecksRow().Match(line) is { Success: true } more)
            {
                last.MoreChecks = line;
                last.ChecksBefore = int.Parse(more.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                blocks.Add(new Block(line));
            }
        }

        return blocks;
    }

    private static int LengthOf(IEnumerable<string> lines) => lines.Sum(static l => l.Length + Environment.NewLine.Length);

    [GeneratedRegex(@"^(Calls|\w+ calls) ")]
    private static partial Regex Called();

    /// <summary>The code an answer is about: of the endpoint, or of the one member that was asked for.</summary>
    [GeneratedRegex(@"^(Endpoint method|Request|Validator|Handler|Implementation|Method|Frontend\w+) ")]
    private static partial Regex Own();

    /// <summary>"  Store.SaveAsync — src/Store.cs:9 (52 lines)", with what it checks in the rows below.</summary>
    [GeneratedRegex(@"^  \S.* \(\d+ lines\)$")]
    private static partial Regex LongMethod();

    [GeneratedRegex(@"^    \d+ \| ")]
    private static partial Regex Check();

    [GeneratedRegex(@"^    \.\.\.and (\d+) more checks")]
    private static partial Regex MoreChecksRow();
}
