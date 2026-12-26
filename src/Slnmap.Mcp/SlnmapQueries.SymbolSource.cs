using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int SourceMaxLines = 120;
    private const int SourceMaxContext = 20;

    /// <summary>
    /// Returns the real source of a symbol, read from its file: from the line its name is on to the end
    /// of its declaration (<see cref="SymbolNode.Span"/>), expanded by <paramref name="contextLines"/> on
    /// each side and capped at 120 lines. A type longer than that is outlined instead - the line each
    /// member starts on - because its first 120 lines rarely hold what was asked for.
    /// </summary>
    public async Task<string> GetSymbolSourceAsync(string fqn, int contextLines, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        var (matches, notFound) = await ResolveNameAsync(fqn, cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
        {
            return notFound;
        }

        var node = matches.FirstOrDefault(m => m.FilePath is not null && m.Span is not null) ?? matches[0];
        if (node.FilePath is not { } file || node.Span is not { } span)
        {
            return $"{node.Fqn} ({node.Kind}) has no single source location (projects, namespaces and partial types span zero or many files).";
        }

        if (!File.Exists(file))
        {
            return $"Source file not found at {file}; it may have moved or been deleted since analysis — re-run 'slnmap analyze'.";
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Could not read source file {file}: {e.Message}";
        }

        if (span == LiveGraphStore.Gone)
        {
            return $"{node.Fqn} ({node.Kind}) is no longer written in {file}: it was removed or renamed after the graph was built.";
        }

        int context = Math.Clamp(contextLines, 0, SourceMaxContext);
        var allLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int startLine = LineOfOffset(text, span.Start);
        int endLine = LineOfOffset(text, Math.Min(span.End, text.Length));

        int from = Math.Max(1, startLine - context);
        int to = Math.Min(allLines.Length, endLine + context);
        bool capped = to - from + 1 > SourceMaxLines;
        if (capped)
        {
            to = from + SourceMaxLines - 1;
        }

        if (capped && IsTypeKind(node.Kind)
            && await OutlineAsync(node, file, text, allLines, startLine, endLine, cancellationToken).ConfigureAwait(false) is { } outline)
        {
            return outline;
        }

        int width = to.ToString(CultureInfo.InvariantCulture).Length;
        var builder = new StringBuilder();
        builder.AppendLine(node.Fqn);
        builder.AppendLine($"{file}:{startLine} ({node.Kind}, +/-{context} context lines)");
        for (int i = from; i <= to; i++)
        {
            builder.AppendLine($"{i.ToString(CultureInfo.InvariantCulture).PadLeft(width)} | {allLines[i - 1]}");
        }

        if (capped)
        {
            builder.AppendLine($"... snippet capped at {SourceMaxLines} lines — the declaration goes on to line {endLine} of the file.");
        }

        return builder.ToString().TrimEnd();
    }

    private const int OutlineCap = 150;

    /// <summary>A long type as the source line each of its members starts on; null when the graph has none.</summary>
    private async Task<string?> OutlineAsync(
        SymbolNode type, string file, string text, string[] allLines, int startLine, int endLine, CancellationToken cancellationToken)
    {
        var members = (await MembersOfAsync(type.Id, cancellationToken).ConfigureAwait(false))
            .Where(m => m.Span is not null && m.Span != LiveGraphStore.Gone && string.Equals(m.FilePath, file, StringComparison.Ordinal))
            .Select(m => LineOfOffset(text, m.Span!.Value.Start))
            .Distinct()
            .Order()
            .ToList();
        if (members.Count == 0)
        {
            return null;
        }

        int width = endLine.ToString(CultureInfo.InvariantCulture).Length;
        var builder = new StringBuilder();
        builder.AppendLine(type.Fqn);
        builder.AppendLine($"{file}:{startLine} ({type.Kind}, lines {startLine}-{endLine}) - too long to print whole, so the line each member starts on; ask for one member, or read the file:");
        foreach (int line in members.Prepend(startLine).Distinct().Take(OutlineCap))
        {
            builder.AppendLine($"{line.ToString(CultureInfo.InvariantCulture).PadLeft(width)} | {allLines[line - 1].Trim()}");
        }

        if (members.Count >= OutlineCap)
        {
            builder.AppendLine($"... {members.Count + 1 - OutlineCap} more member line(s).");
        }

        return builder.ToString().TrimEnd();
    }

    private static int LineOfOffset(string text, int offset)
    {
        int clamped = Math.Clamp(offset, 0, text.Length);
        int line = 1;
        for (int i = 0; i < clamped; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }
}
