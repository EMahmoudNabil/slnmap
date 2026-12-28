using System.Globalization;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

/// <summary>A place in a file ("src/Repo.cs:42") where a name is expected: what an error, a search or an editor gives.</summary>
public sealed partial class SlnmapQueries
{
    /// <summary>What a text that is written like a place says: the files it fits, and the line, when it has one.</summary>
    private sealed record WrittenPlace(string Path, int? Line, IReadOnlyList<string> Files);

    /// <summary>"src/Repo.cs", "Repo.cs:42", "Repo.cs:42:7", "Repo.cs#L42" and "Repo.cs(42)", which the C# compiler writes.</summary>
    [GeneratedRegex(@"^(?<path>[^:*?""<>|]*?[^\\/:*?""<>|]\.(cs|razor|cshtml|[cm]?[jt]sx?))(:(?<line>\d+)([:,-]\d+)?|#L(?<line>\d+)(-L?\d+)?|\((?<line>\d+)(,\d+)*\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceInFile();

    /// <summary>Null when the text is no place, or in no file of the graph.</summary>
    private async Task<WrittenPlace?> PlaceOfAsync(string text, CancellationToken cancellationToken)
    {
        string trimmed = text.Trim().Trim('`', '"', '\'');
        string drive = trimmed.Length > 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0]) ? trimmed[..2] : string.Empty;
        if (PlaceInFile().Match(trimmed[drive.Length..]) is not { Success: true } place)
        {
            return null;
        }

        string path = drive + place.Groups["path"].Value.Replace('\\', '/');
        path = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        var files = (await _store.GetSourceFilesAsync(cancellationToken).ConfigureAwait(false)).Select(static f => f.Path).ToList();

        // "src/Repo.cs" is the end of the file's path. The folder above the repository may stand in front ("backend/src/Repo.cs"),
        // and the one the graph was built in may have another name: then the longest end that a file has counts.
        for (string end = path; ;)
        {
            var found = files.Where(f => IsEndOf(f.Replace('\\', '/'), end)).Order(StringComparer.Ordinal).ToList();
            int slash = end.IndexOf('/', StringComparison.Ordinal);
            if (found.Count > 0 || slash < 0 || !end[(slash + 1)..].Contains('/', StringComparison.Ordinal))
            {
                int? line = int.TryParse(place.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
                return found.Count > 0 ? new WrittenPlace(path, line, found) : null;
            }

            end = end[(slash + 1)..];
        }
    }

    private static bool IsEndOf(string file, string end) =>
        file.EndsWith(end, StringComparison.OrdinalIgnoreCase) && (file.Length == end.Length || end.StartsWith('/') || file[^(end.Length + 1)] == '/');

    /// <summary>The symbol at a place, or the ones to choose from; null when the text is no place in a file of the graph.</summary>
    private async Task<ResolvedName?> AtPlaceAsync(string text, CancellationToken cancellationToken)
    {
        if (await PlaceOfAsync(text, cancellationToken).ConfigureAwait(false) is not { } place)
        {
            return null;
        }

        if (place.Files.Count > 1)
        {
            return new ResolvedName([], $"{place.Files.Count} files are named '{place.Path}' - call again with more of the path:\n"
                + string.Join('\n', place.Files.Take(AmbiguousListCap).Select(static f => $"  {f}"))
                + (place.Files.Count > AmbiguousListCap ? $"\n  ...and {place.Files.Count - AmbiguousListCap} more." : string.Empty));
        }

        string file = place.Files[0];
        var declared = await DeclaredInAsync(file, cancellationToken).ConfigureAwait(false);
        var outer = declared.Where(n => !declared.Any(o => o.Id != n.Id && Holds(o, n))).ToList();
        if (place.Line is { } line)
        {
            return AtLine(declared, file, line) is { } symbol
                ? new ResolvedName([symbol], null)
                : new ResolvedName([], Candidates($"No symbol is declared at line {line} of {file}. The file declares:", outer, "find_symbol lists them all by the path"));
        }

        // Several types in one file (a request with its handler and validator): the one the file is named after is meant.
        string name = Path.GetFileNameWithoutExtension(file);
        var named = outer.Where(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var chosen = named.Count == 1 ? named : outer;
        return chosen.Count switch
        {
            0 => new ResolvedName([], $"The graph has no symbol of {file}."),
            1 => new ResolvedName(chosen, null),
            _ => new ResolvedName([], Candidates($"{file} declares {outer.Count} symbols - call again with one of these names:", outer, "find_symbol lists them all by the path")),
        };
    }

    /// <summary>The symbols a name can mean that are declared in <paramref name="file"/>, as the file is now.</summary>
    private async Task<IReadOnlyList<SymbolNode>> DeclaredInAsync(string file, CancellationToken cancellationToken) =>
        [.. (await _store.GetNodesInFilesAsync([file], cancellationToken).ConfigureAwait(false))
            .Where(static n => n.Span is not null && n.Span != LiveGraphStore.Gone && RankOf(n.Kind) < int.MaxValue)
            .OrderBy(static n => n.Span!.Value.Start).ThenByDescending(static n => n.Span!.Value.End).ThenBy(static n => n.Fqn, StringComparer.Ordinal)];

    /// <summary>
    /// What is declared on the line, the outer one first ("record Line(int Id)" is the record); without one, the
    /// innermost symbol the line is in.
    /// </summary>
    private static SymbolNode? AtLine(IReadOnlyList<SymbolNode> declared, string file, int line)
    {
        if (new LineResolver().WholeText(file) is not { } text)
        {
            return null;
        }

        int start = 0;
        for (int i = 1; i < line; i++)
        {
            start = text.IndexOf('\n', start) + 1;
            if (start == 0)
            {
                return null; // the file is shorter
            }
        }

        int end = text.IndexOf('\n', start) is >= 0 and var newLine ? newLine : text.Length;
        return declared.FirstOrDefault(n => n.Span!.Value.Start >= start && n.Span.Value.Start <= end)
            ?? declared.Where(n => n.Span!.Value.Start < start && n.Span.Value.End > start)
                .MinBy(static n => n.Span!.Value.End - n.Span.Value.Start);
    }

    private static bool Holds(SymbolNode outer, SymbolNode inner) =>
        outer.Span!.Value.Start <= inner.Span!.Value.Start && outer.Span.Value.End >= inner.Span.Value.End
        && outer.Span.Value.End - outer.Span.Value.Start > inner.Span.Value.End - inner.Span.Value.Start;
}
