using Slnmap.Core.Graph;

namespace Slnmap.Core.Freshness;

/// <summary>
/// Where the lines of a file went between the text the graph was built from (known by its
/// <see cref="LineFingerprints"/>) and the text on disk now. Lines that are the same in both keep their
/// order; an offset on such a line is exact, whatever was added or removed around it.
/// </summary>
public sealed class LineMap
{
    /// <summary>Beyond this many cells a changed stretch without a single common unique line is left unmatched.</summary>
    private const int MaxTableCells = 4_000_000;

    /// <summary>A line shorter than this is mostly indentation and punctuation.</summary>
    private const int TellingLength = 16;

    private readonly string _text;
    private readonly IReadOnlyList<LineFingerprints.Line> _old;
    private readonly IReadOnlyList<LineFingerprints.Line> _now;
    private readonly int[] _newOfOld;
    private readonly bool[] _kept;

    private LineMap(string text, IReadOnlyList<LineFingerprints.Line> old)
    {
        _text = text;
        _old = old;
        _now = LineFingerprints.Split(text);
        _newOfOld = new int[_old.Count];
        Array.Fill(_newOfOld, -1);
        _kept = new bool[_now.Count];
        Match(0, _old.Count, 0, _now.Count);
    }

    /// <summary>Compares the fingerprints recorded with the graph to the text on disk now.</summary>
    public static LineMap Create(byte[] recorded, string text)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(text);
        return new LineMap(text, LineFingerprints.Read(recorded));
    }

    /// <summary>The 1-based numbers of the lines that are new or changed, with their text.</summary>
    public IEnumerable<(int Number, string Text)> ChangedLines()
    {
        for (int i = 0; i < _now.Count; i++)
        {
            if (!_kept[i])
            {
                yield return (i + 1, _text.Substring(_now[i].Start, _now[i].Length));
            }
        }
    }

    /// <summary>Every line of the text now: its 1-based number, where it starts, its text, and whether it is new or changed.</summary>
    public IEnumerable<(int Number, int Start, string Text, bool IsChanged)> Lines()
    {
        for (int i = 0; i < _now.Count; i++)
        {
            yield return (i + 1, _now[i].Start, _text.Substring(_now[i].Start, _now[i].Length), !_kept[i]);
        }
    }

    /// <summary>How many lines the recorded text had.</summary>
    public int RecordedLines => _old.Count;

    /// <summary>The lines that are the same in both texts, in order: the recorded index and where the line is now.</summary>
    public IEnumerable<(int Recorded, int Start, int End)> KeptLines()
    {
        for (int i = 0; i < _old.Count; i++)
        {
            if (_newOfOld[i] is >= 0 and var now)
            {
                yield return (i, _now[now].Start, EndOf(now));
            }
        }
    }

    /// <summary>The offset now of a recorded offset, or null when the line it was on has been changed or removed.</summary>
    public int? Offset(int recorded)
    {
        int line = LineAt(_old, recorded);
        return _newOfOld[line] is >= 0 and var now ? At(now, recorded - _old[line].Start) : null;
    }

    /// <summary>
    /// The offset now of a recorded offset, or the start of what replaced its line when that was edited;
    /// null when the line was removed and nothing is in its place.
    /// </summary>
    public int? Nearest(int recorded)
    {
        if (Offset(recorded) is { } exact)
        {
            return exact;
        }

        int line = LineAt(_old, recorded);
        var (first, last) = ReplacementOf(line);
        if (last < first)
        {
            return null;
        }

        int start = _now[Math.Min(first + (line - FirstOfGap(line)), last)].Start;
        while (start < _text.Length && _text[start] is ' ' or '\t')
        {
            start++;
        }

        return start;
    }

    /// <summary>
    /// The span now of a declaration that starts at its name. When the line of the name was itself
    /// edited, the name is looked for in what replaced it; null when it is not there: the declaration was
    /// removed or renamed.
    /// </summary>
    public SourceSpan? Declaration(SourceSpan recorded, string name)
    {
        int? start = Offset(recorded.Start);
        if (start is null)
        {
            var (first, last) = ReplacementOf(LineAt(_old, recorded.Start));
            int wanted = first + (LineAt(_old, recorded.Start) - FirstOfGap(LineAt(_old, recorded.Start)));
            foreach (int line in Enumerable.Range(first, Math.Max(0, last - first + 1)).OrderBy(i => Math.Abs(i - wanted)))
            {
                if (IndexOfWord(_text, name, _now[line].Start, _now[line].Start + _now[line].Length) is >= 0 and var at)
                {
                    start = at;
                    break;
                }
            }
        }

        if (start is not { } from)
        {
            return null;
        }

        // The end of a declaration whose last line was edited is the end of what replaced that line.
        int end = Offset(recorded.End) ?? EndOf(ReplacementOf(LineAt(_old, recorded.End)).Last);
        return new SourceSpan(from, Math.Max(from, end));
    }

    /// <summary>Where <paramref name="name"/> is written in the lines that replaced the line of a recorded offset, or -1.</summary>
    public int IndexInReplacement(string name, int recorded)
    {
        var (first, last) = ReplacementOf(LineAt(_old, recorded));
        return last < first ? -1 : IndexOfWord(_text, name, _now[first].Start, EndOf(last));
    }

    /// <summary>
    /// Where <paramref name="name"/> is written as a whole word inside a declaration, or -1. The span of a
    /// declaration starts at its own name, so its return type and attributes are looked at from the line
    /// its header starts on; the declared name itself is not a reference.
    /// </summary>
    public int IndexOfReference(string name, SourceSpan declaration)
    {
        int to = Math.Min(declaration.End, _text.Length);
        int at = HeaderOf(Math.Min(declaration.Start, _text.Length));
        do
        {
            at = IndexOfWord(_text, name, at, to);
        }
        while (at == declaration.Start && (at += name.Length) <= to);

        return at;
    }

    /// <summary>The start of the first line of a declaration: the lines above its name that end nothing else.</summary>
    private int HeaderOf(int start)
    {
        int line = LineAt(_now, start);
        while (line > 0)
        {
            var above = _text.AsSpan(_now[line - 1].Start, _now[line - 1].Length).Trim();
            if (above.IsEmpty || above[^1] is ';' or '{' or '}')
            {
                break;
            }

            line--;
        }

        return _now[line].Start;
    }

    /// <summary>The first whole-word occurrence of <paramref name="name"/> in <paramref name="text"/> between two offsets, or -1.</summary>
    public static int IndexOfWord(string text, string name, int from, int to)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(name);
        for (int at = from; at + name.Length <= to; at++)
        {
            at = text.IndexOf(name, at, to - at, StringComparison.Ordinal);
            if (at < 0)
            {
                return -1;
            }

            if ((at == 0 || !IsWordCharacter(text[at - 1]))
                && (at + name.Length == text.Length || !IsWordCharacter(text[at + name.Length])))
            {
                return at;
            }
        }

        return -1;
    }

    private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    private int At(int line, int column) => _now[line].Start + Math.Min(column, _now[line].Length);

    private int EndOf(int line) => line < 0 ? 0 : _now[line].Start + _now[line].Length;

    private int FirstOfGap(int oldLine)
    {
        while (oldLine > 0 && _newOfOld[oldLine - 1] < 0)
        {
            oldLine--;
        }

        return oldLine;
    }

    /// <summary>The lines now between the nearest kept lines around an old one; Last is before First when nothing replaced it.</summary>
    private (int First, int Last) ReplacementOf(int oldLine)
    {
        if (_newOfOld[oldLine] is >= 0 and var kept)
        {
            return (kept, kept);
        }

        int before = oldLine;
        while (before >= 0 && _newOfOld[before] < 0)
        {
            before--;
        }

        int after = oldLine;
        while (after < _old.Count && _newOfOld[after] < 0)
        {
            after++;
        }

        return (before < 0 ? 0 : _newOfOld[before] + 1, (after == _old.Count ? _now.Count : _newOfOld[after]) - 1);
    }

    private static int LineAt(IReadOnlyList<LineFingerprints.Line> lines, int offset)
    {
        int low = 0, high = lines.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (lines[middle].Start <= offset)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    private bool Same(int old, int now) => _old[old].Hash == _now[now].Hash && _old[old].Length == _now[now].Length;

    private void Keep(int old, int now)
    {
        _newOfOld[old] = now;
        _kept[now] = true;
    }

    /// <summary>
    /// Pairs the equal lines of two stretches: the common start and end first, then the lines that occur
    /// once on each side, which is what a reader anchors on, and what is left by the longest common sequence.
    /// </summary>
    private void Match(int oldFrom, int oldTo, int nowFrom, int nowTo)
    {
        while (oldFrom < oldTo && nowFrom < nowTo && Same(oldFrom, nowFrom))
        {
            Keep(oldFrom++, nowFrom++);
        }

        while (oldFrom < oldTo && nowFrom < nowTo && Same(oldTo - 1, nowTo - 1))
        {
            Keep(--oldTo, --nowTo);
        }

        if (oldFrom == oldTo || nowFrom == nowTo)
        {
            return;
        }

        // A blank line or a brace that happens to be alone on both sides says little about what moved where.
        var anchors = AnchorsOf(oldFrom, oldTo, nowFrom, nowTo, TellingLength);
        if (anchors.Count == 0)
        {
            anchors = AnchorsOf(oldFrom, oldTo, nowFrom, nowTo, 0);
        }

        if (anchors.Count == 0)
        {
            MatchByTable(oldFrom, oldTo, nowFrom, nowTo);
            return;
        }

        foreach (var (old, now) in anchors)
        {
            Keep(old, now);
            Match(oldFrom, old, nowFrom, now);
            (oldFrom, nowFrom) = (old + 1, now + 1);
        }

        Match(oldFrom, oldTo, nowFrom, nowTo);
    }

    /// <summary>The longest run, in order on both sides, of lines that occur exactly once on each side.</summary>
    private List<(int Old, int Now)> AnchorsOf(int oldFrom, int oldTo, int nowFrom, int nowTo, int minimumLength)
    {
        var once = new Dictionary<(int Length, uint Hash), (int Old, int Now, int OldCount, int NowCount)>();
        for (int i = oldFrom; i < oldTo; i++)
        {
            if (_old[i].Length < minimumLength)
            {
                continue;
            }

            var key = (_old[i].Length, _old[i].Hash);
            var seen = once.GetValueOrDefault(key);
            once[key] = (i, seen.Now, seen.OldCount + 1, seen.NowCount);
        }

        for (int i = nowFrom; i < nowTo; i++)
        {
            var key = (_now[i].Length, _now[i].Hash);
            if (once.TryGetValue(key, out var seen))
            {
                once[key] = (seen.Old, i, seen.OldCount, seen.NowCount + 1);
            }
        }

        var pairs = once.Values
            .Where(static p => p is { OldCount: 1, NowCount: 1 })
            .Select(static p => (p.Old, p.Now))
            .OrderBy(static p => p.Old)
            .ToList();

        // Longest increasing run of the new positions (patience sorting).
        var tops = new List<int>();
        var previous = new int[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            int low = 0, high = tops.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (pairs[tops[middle]].Now < pairs[i].Now)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            previous[i] = low > 0 ? tops[low - 1] : -1;
            if (low == tops.Count)
            {
                tops.Add(i);
            }
            else
            {
                tops[low] = i;
            }
        }

        var run = new List<(int Old, int Now)>();
        for (int i = tops.Count > 0 ? tops[^1] : -1; i >= 0; i = previous[i])
        {
            run.Add(pairs[i]);
        }

        run.Reverse();
        return run;
    }

    private void MatchByTable(int oldFrom, int oldTo, int nowFrom, int nowTo)
    {
        int olds = oldTo - oldFrom, nows = nowTo - nowFrom;
        if ((long)(olds + 1) * (nows + 1) > MaxTableCells)
        {
            return;
        }

        var length = new int[olds + 1, nows + 1];
        for (int i = olds - 1; i >= 0; i--)
        {
            for (int j = nows - 1; j >= 0; j--)
            {
                length[i, j] = Same(oldFrom + i, nowFrom + j)
                    ? length[i + 1, j + 1] + 1
                    : Math.Max(length[i + 1, j], length[i, j + 1]);
            }
        }

        for (int i = 0, j = 0; i < olds && j < nows;)
        {
            if (Same(oldFrom + i, nowFrom + j))
            {
                Keep(oldFrom + i++, nowFrom + j++);
            }
            else if (length[i + 1, j] >= length[i, j + 1])
            {
                i++;
            }
            else
            {
                j++;
            }
        }
    }
}
