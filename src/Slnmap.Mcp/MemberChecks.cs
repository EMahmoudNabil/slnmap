using System.Text;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// The statements of a member that refuse, check or filter, each whole and on one line, with the condition
/// it stands under: "if (order.Status == Closed) throw new ConflictException(...)". A line with the "throw"
/// alone says that something is refused, not when, and the file is opened to find out.
/// </summary>
/// <remarks>
/// Reads the text and not a syntax tree: the server has no compiler, and a graph can be older than the file.
/// A statement it does not understand is left out or shown longer than needed, never changed.
/// </remarks>
internal static partial class MemberChecks
{
    private const int RowWidth = 360;
    private const int InitializerWidth = 60;

    internal readonly record struct Row(int Line, string Text);

    private sealed class Block(int start, string head, bool isCondition, Block? parent)
    {
        public int Start => start;

        public string Head => head;

        public bool IsCondition => isCondition;

        public Block? Parent => parent;

        public bool Shown { get; set; }
    }

    private readonly record struct Found(int Start, string Text, Block? Under, Block? Heads);

    public static IReadOnlyList<Row> Of(IReadOnlyList<(int Number, string Text)> lines)
    {
        var starts = new List<(int Offset, int Number)>();
        var text = new StringBuilder();
        foreach (var (number, line) in lines.SkipWhile(static l => l.Text.TrimStart().StartsWith('[')))
        {
            starts.Add((text.Length, number));
            text.Append(line).Append('\n');
        }

        var code = new Code(text.ToString());
        int LineAt(int offset) => starts.Last(s => s.Offset <= offset).Number;
        return [.. Arrange(Scan(code)).Select(r => new Row(LineAt(r.Start), Cut(r.Text)))];
    }

    /// <summary>
    /// Whether a method called in a check decides it: it is named like one, throws, or answers yes or no.
    /// A helper that only trims a name is called in checks too.
    /// </summary>
    public static bool Decides(string name, IReadOnlyList<(int Number, string Text)> lines) =>
        Asks().IsMatch(name + "(")
        || lines.Any(static l => l.Text.Contains("throw ", StringComparison.Ordinal))
        || ReturnsYesOrNo().IsMatch(string.Join(' ', lines.Take(3).Select(static l => l.Text)));

    private static string Cut(string text) => text.Length <= RowWidth ? text : text[..RowWidth] + "...";

    // ---- statements ---------------------------------------------------------------------------------

    private static List<Found> Scan(Code code)
    {
        var found = new List<Found>();
        Block? block = null;
        string lastIf = string.Empty;
        int start = 0;
        int nested = 0;
        bool signature = true;
        for (int i = 0; i < code.Length; i++)
        {
            switch (code.Mask[i])
            {
                case '(' or '[':
                    nested++;
                    break;
                case ')' or ']':
                    nested = Math.Max(0, nested - 1);
                    break;
                case '{' when nested == 0 && OpensBlock(code.Mask[start..i], signature):
                    var (head, _) = code.OneLine(start, i);
                    if (signature)
                    {
                        head = string.Empty;
                        signature = false;
                    }

                    if (head == "else" && lastIf.Length > 0)
                    {
                        head = $"{lastIf} ... else";
                    }

                    block = new Block(code.SkipSpace(start), head, ConditionHead().IsMatch(head), block);
                    start = i + 1;
                    break;
                case '{':
                    nested++;
                    break;
                case '}' when nested > 0:
                    nested--;
                    break;
                case '}':
                    if (block is { IsCondition: true, Shown: false } && Asks().IsMatch(block.Head))
                    {
                        found.Add(new Found(block.Start, string.Empty, block.Parent, block));
                        ShowHeads(block);
                    }

                    lastIf = block is not null && block.Head.StartsWith("if ", StringComparison.Ordinal) ? block.Head : lastIf;
                    block = block?.Parent;
                    start = i + 1;
                    break;
                case ';' when nested == 0:
                    start = signature ? AfterArrow(code, start, i) : start;
                    signature = false;
                    Take(start, i);
                    start = i + 1;
                    break;
            }
        }

        return found;

        void Take(int from, int to)
        {
            var (text, mask) = code.OneLine(from, to);
            if (mask.StartsWith("else ", StringComparison.Ordinal) && lastIf.Length > 0)
            {
                text = $"{lastIf} ... {text}";
            }
            else if (mask.StartsWith("if ", StringComparison.Ordinal))
            {
                lastIf = text[..(ClosingOf(mask, mask.IndexOf('(', StringComparison.Ordinal)) + 1)];
            }

            (text, mask) = WithoutNoise(text, mask);
            bool leaves = Leaves().IsMatch(mask) && block is { IsCondition: true };
            if (leaves || IfReturns().IsMatch(mask) || IsCheck().IsMatch(mask))
            {
                found.Add(new Found(code.SkipSpace(from), text, block, null));
                ShowHeads(block);
            }
        }
    }

    private static void ShowHeads(Block? block)
    {
        for (; block is not null; block = block.Parent)
        {
            block.Shown = true;
        }
    }

    /// <summary>Puts the conditions above what they decide: on the same line when that is one statement.</summary>
    private static IEnumerable<(int Start, string Text)> Arrange(List<Found> found)
    {
        var rows = new List<(int Start, int Depth, string Text, Block? Head)>();
        var written = new HashSet<Block>();
        foreach (var item in found)
        {
            var above = new Stack<Block>();
            for (var b = item.Heads ?? item.Under; b is not null; b = b.Parent)
            {
                if (b.IsCondition)
                {
                    above.Push(b);
                }
            }

            int depth = 0;
            foreach (var b in above)
            {
                if (written.Add(b))
                {
                    rows.Add((b.Start, depth, b.Head, b));
                }

                depth++;
            }

            if (item.Text.Length > 0)
            {
                rows.Add((item.Start, depth, item.Text, null));
            }
        }

        rows = [.. rows.OrderBy(static r => r.Start)];
        for (int i = 0; i < rows.Count; i++)
        {
            var (start, depth, text, head) = rows[i];
            while (head is not null && i + 1 < rows.Count && rows[i + 1].Depth == rows[i].Depth + 1
                && (i + 2 >= rows.Count || rows[i + 2].Depth <= rows[i].Depth || rows[i + 1].Head is not null && rows.Skip(i + 2).TakeWhile(r => r.Depth > rows[i].Depth).All(r => r.Depth > rows[i + 1].Depth)))
            {
                i++;
                text = $"{text} {rows[i].Text}";
                head = rows[i].Head;
            }

            yield return (start, new string(' ', depth * 2) + text);
        }
    }

    /// <summary>The first statement of a member written as "=> expression" starts after the arrow.</summary>
    private static int AfterArrow(Code code, int from, int to)
    {
        int nested = 0;
        for (int i = from; i < to - 1; i++)
        {
            nested += code.Mask[i] is '(' or '[' ? 1 : code.Mask[i] is ')' or ']' ? -1 : 0;
            if (nested == 0 && code.Mask[i] == '=' && code.Mask[i + 1] == '>')
            {
                return i + 2;
            }
        }

        return from;
    }

    private static bool OpensBlock(string before, bool signature)
    {
        string text = before.Trim();
        return text.Length == 0
            || BlockHead().IsMatch(text)
            || (signature && !text.Contains("=>", StringComparison.Ordinal))
            || (text.EndsWith(')') && !HoldsNew().IsMatch(text) && !text.Contains("=>", StringComparison.Ordinal));
    }

    /// <summary>
    /// Leaves out what a query shows and how it is sorted, and what a new object is filled with: a comparison
    /// in there decides nothing. Kept when a check hides in it.
    /// </summary>
    private static (string Text, string Mask) WithoutNoise(string text, string mask)
    {
        for (int from = 0; Noise().Match(mask, from) is { Success: true } match;)
        {
            int open = match.Index + match.Length - 1;
            int close = ClosingOf(mask, open);
            string inside = mask[(open + 1)..close];
            bool initializer = mask[open] == '{';
            if (inside.Length <= (initializer ? InitializerWidth : 1) || Asks().IsMatch(inside) || inside.Contains("throw ", StringComparison.Ordinal))
            {
                from = open + 1;
                continue;
            }

            string replaced = initializer ? " ... " : "...";
            text = text[..(open + 1)] + replaced + text[close..];
            mask = mask[..(open + 1)] + replaced + mask[close..];
            from = open + 1;
        }

        for (var match = Token().Match(mask); match.Success; match = Token().Match(mask))
        {
            text = text.Remove(match.Index, match.Length);
            mask = mask.Remove(match.Index, match.Length);
        }

        return (text, mask);
    }

    /// <summary>Where the bracket at <paramref name="open"/> closes; the last character when it does not.</summary>
    private static int ClosingOf(string mask, int open)
    {
        int nested = 0;
        for (int i = Math.Max(open, 0); i < mask.Length; i++)
        {
            nested += mask[i] is '(' or '[' or '{' ? 1 : mask[i] is ')' or ']' or '}' ? -1 : 0;
            if (nested == 0)
            {
                return i;
            }
        }

        return Math.Max(mask.Length - 1, 0);
    }

    [GeneratedRegex(@"^(else\b|if\b|for\b|foreach\b|while\b|do$|switch\b|try$|catch\b|finally$|using\s*\(|lock\b|case\b|default\s*:|checked$|unchecked$|unsafe$|await\s+(using\s*\(|foreach\b))")]
    private static partial Regex BlockHead();

    [GeneratedRegex(@"\bnew\b")]
    private static partial Regex HoldsNew();

    /// <summary>What decides whether the statements below it run. A loop does not: they run for each.</summary>
    [GeneratedRegex(@"^(else\b|if\b|switch\b|case\b|default\b|catch\b|while\b)")]
    private static partial Regex ConditionHead();

    [GeneratedRegex(@"^(throw|return)\b")]
    private static partial Regex Leaves();

    [GeneratedRegex(@"^(if|else)\b.*\)\s(return|throw)\b")]
    private static partial Regex IfReturns();

    /// <summary>Asks who the user is or calls something named like a check.</summary>
    [GeneratedRegex(@"\bGuard\.|Has\w*Permission|IsInRole|Forbid|Unauthorized|\b(Ensure|Require|Validate|Verify|Check|Authorize|Can)[A-Z]\w*\(")]
    private static partial Regex Asks();

    /// <summary>
    /// A statement that throws or asks, a filter, a comparison inside a lambda that looks for something, a
    /// condition of several parts, a query's "where".
    /// </summary>
    [GeneratedRegex(@"\bthrow\b|\bGuard\.|Has\w*Permission|IsInRole|Forbid|Unauthorized|\b(Ensure|Require|Validate|Verify|Check|Authorize|Can)[A-Z]\w*\(|\.Where\w*\(|\.(Any|All|First|Single|Last|Count|Exists|Find)\w*\([^()]*=>.*(==|!=|\.Contains\(|!|\bis\b|<|>[^)])|&&|\|\||\bfrom\s.*\bwhere\s")]
    private static partial Regex IsCheck();

    [GeneratedRegex(@"\.(Select|SelectMany|Include|ThenInclude|OrderBy|OrderByDescending|ThenBy|ThenByDescending|GroupBy|ToDictionary|ToDictionaryAsync)(<[^()]*>)?\(|\bnew\b[^(){};]*(\([^(){}]*\))?\s*\{")]
    private static partial Regex Noise();

    [GeneratedRegex(@"(,\s*|(?<=\())(cancellationToken:\s*)?(cancellationToken|ct)(?=\))")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[^(=]*\b(bool|Task<bool>|ValueTask<bool>)\s+\w+\s*(<[^()]*>)?\(")]
    private static partial Regex ReturnsYesOrNo();

    // ---- text ---------------------------------------------------------------------------------------

    /// <summary>The text without its comments, and a copy of it in which the characters of a literal are underscores.</summary>
    private sealed class Code
    {
        private readonly string _shown;

        public Code(string text)
        {
            var shown = text.ToCharArray();
            var mask = text.ToCharArray();
            for (int i = 0; i < text.Length;)
            {
                int end = i + 1;
                if (At("//"))
                {
                    end = IndexOrEnd(text.IndexOf('\n', i));
                    Fill(shown, i, end, ' ');
                    Fill(mask, i, end, ' ');
                }
                else if (At("/*"))
                {
                    end = IndexOrEnd(text.IndexOf("*/", i + 2, StringComparison.Ordinal) is var close and >= 0 ? close + 2 : -1);
                    Fill(shown, i, end, ' ');
                    Fill(mask, i, end, ' ');
                }
                else if (text[i] is '"' or '\'')
                {
                    end = EndOfLiteral(text, i);
                    Fill(mask, i, end, '_');
                }

                i = end;

                bool At(string mark) => string.CompareOrdinal(text, i, mark, 0, mark.Length) == 0;
            }

            _shown = new string(shown);
            Mask = new string(mask);

            int IndexOrEnd(int index) => index < 0 ? text.Length : index;
        }

        public string Mask { get; }

        public int Length => Mask.Length;

        public int SkipSpace(int offset)
        {
            while (offset < Mask.Length - 1 && char.IsWhiteSpace(Mask[offset]))
            {
                offset++;
            }

            return offset;
        }

        /// <summary>A part on one line: "a\n    .Where(" becomes "a.Where(". Literals stay as they are.</summary>
        public (string Text, string Mask) OneLine(int from, int to)
        {
            var text = new StringBuilder();
            var mask = new StringBuilder();
            bool space = false;
            for (int i = from; i < to; i++)
            {
                if (char.IsWhiteSpace(Mask[i]))
                {
                    space = true;
                    continue;
                }

                if (space && mask.Length > 0 && mask[^1] is not ('(' or '[') && Mask[i] is not (')' or ']' or '.' or ',' or ';'))
                {
                    text.Append(' ');
                    mask.Append(' ');
                }

                space = false;
                text.Append(_shown[i]);
                mask.Append(Mask[i]);
            }

            return (text.ToString(), mask.ToString());
        }

        private static void Fill(char[] text, int from, int to, char with)
        {
            for (int i = from; i < to; i++)
            {
                text[i] = text[i] == '\n' && with == ' ' ? '\n' : with;
            }
        }

        /// <summary>The end of the string or character that starts at <paramref name="start"/>, of every kind C# has.</summary>
        private static int EndOfLiteral(string text, int start)
        {
            bool interpolated = false;
            bool verbatim = false;
            for (int p = start - 1; text[start] == '"' && p >= 0 && text[p] is '$' or '@'; p--)
            {
                interpolated |= text[p] == '$';
                verbatim |= text[p] == '@';
            }

            int quotes = 1;
            while (text[start] == '"' && start + quotes < text.Length && text[start + quotes] == '"')
            {
                quotes++;
            }

            if (quotes >= 3 && !verbatim)
            {
                int close = text.IndexOf(new string('"', quotes), start + quotes, StringComparison.Ordinal);
                return close < 0 ? text.Length : close + quotes;
            }

            for (int i = start + 1; i < text.Length; i++)
            {
                if (text[i] == text[start])
                {
                    if (verbatim && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i++;
                        continue;
                    }

                    return i + 1;
                }

                if (text[i] == '\\' && !verbatim)
                {
                    i++;
                }
                else if (interpolated && text[i] == '{')
                {
                    if (i + 1 < text.Length && text[i + 1] == '{')
                    {
                        i++;
                        continue;
                    }

                    i = EndOfHole(text, i);
                }
                else if (text[i] == '\n' && !verbatim)
                {
                    // Not closed on its line: broken code, or a quote that is none. The next line starts clean.
                    return i;
                }
            }

            return text.Length;
        }

        /// <summary>The brace that closes "{value}" in an interpolated string; the value can hold strings itself.</summary>
        private static int EndOfHole(string text, int open)
        {
            int nested = 0;
            for (int i = open; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case '{':
                        nested++;
                        break;
                    case '}' when --nested == 0:
                        return i;
                    case '"' or '\'':
                        i = EndOfLiteral(text, i) - 1;
                        break;
                }
            }

            return text.Length - 1;
        }
    }
}
