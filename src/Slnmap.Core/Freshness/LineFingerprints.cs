namespace Slnmap.Core.Freshness;

/// <summary>
/// The length and a 32-bit hash of every line of a text: enough to find where each line went after an
/// edit (<see cref="LineMap"/>) without keeping the text itself, at about five bytes a line.
/// </summary>
public static class LineFingerprints
{
    /// <summary>One line: its start in the text, its length without the line break, and the hash of its characters.</summary>
    public readonly record struct Line(int Start, int Length, uint Hash);

    /// <summary>The fingerprints of <paramref name="text"/>, packed for storage.</summary>
    public static byte[] Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var line in Split(text))
        {
            // The break is stored with the length: a file checked out with other line endings keeps its hashes.
            int next = line.Start + line.Length;
            int lineBreak = next >= text.Length ? 0 : text[next] == '\r' ? 2 : 1;
            writer.Write7BitEncodedInt((line.Length << 2) | lineBreak);
            writer.Write(line.Hash);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Reads what <see cref="Of"/> wrote.</summary>
    public static IReadOnlyList<Line> Read(byte[] packed)
    {
        ArgumentNullException.ThrowIfNull(packed);
        using var reader = new BinaryReader(new MemoryStream(packed, writable: false));
        var lines = new List<Line>();
        int start = 0;
        while (reader.BaseStream.Position < packed.Length)
        {
            int size = reader.Read7BitEncodedInt();
            lines.Add(new Line(start, size >> 2, reader.ReadUInt32()));
            start += (size >> 2) + (size & 3);
        }

        return lines;
    }

    /// <summary>The lines of a text, with the same offsets and hashes <see cref="Read"/> gives back.</summary>
    public static IReadOnlyList<Line> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = new List<Line>();
        for (int start = 0; ;)
        {
            int end = text.IndexOf('\n', start);
            int stop = end < 0 ? text.Length : end;
            int length = stop - start;
            if (end > start && text[end - 1] == '\r')
            {
                length--;
            }

            lines.Add(new Line(start, length, HashOf(text.AsSpan(start, length))));
            if (end < 0)
            {
                return lines;
            }

            start = end + 1;
        }
    }

    // FNV-1a over UTF-16 units: stable across runs and machines, which string.GetHashCode is not.
    private static uint HashOf(ReadOnlySpan<char> line)
    {
        uint hash = 2166136261;
        foreach (char c in line)
        {
            hash = (hash ^ c) * 16777619;
        }

        return hash;
    }
}
