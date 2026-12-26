using System.Text;

namespace Slnmap.Mcp;

/// <summary>The text without its comments, and a copy of it in which the characters of a literal are underscores.</summary>
internal sealed class CodeText
{
    private readonly string _shown;

    public CodeText(string text)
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

    /// <summary>Where the bracket at <paramref name="open"/> closes; the last character when it does not.</summary>
    public static int ClosingOf(string mask, int open)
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
