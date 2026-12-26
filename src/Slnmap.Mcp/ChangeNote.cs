using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Slnmap.Mcp;

/// <summary>
/// What an answer has to say when files changed after the graph was built: which ones, and the changed
/// lines that name the symbol asked about. Those lines are the part the graph cannot know, and with them
/// "no usages found" stops being wrong for code that was written a minute ago.
/// </summary>
internal static class ChangeNote
{
    private const int FilesShown = 5;
    private const int LinesShown = 10;
    private const int CodeWidth = 160;

    /// <summary>The arguments that hold a symbol's name, in the order they are looked at.</summary>
    private static readonly string[] NameArguments = ["fqn", "target", "query", "attribute", "type"];

    /// <summary>The note, or null when the graph describes the files as they are.</summary>
    /// <param name="changes">What changed.</param>
    /// <param name="arguments">The call's arguments, to find the symbol asked about.</param>
    /// <param name="answer">The answer the note goes with: a line it already shows is not repeated.</param>
    /// <param name="updates">What brings the graph up to date by itself, or null when somebody has to.</param>
    public static string? For(SourceChanges changes, IEnumerable<KeyValuePair<string, JsonElement>>? arguments, string answer, BackgroundUpdate? updates = null)
    {
        if (changes.Files.Count == 0)
        {
            return null;
        }

        var files = changes.Files.Values
            .OrderBy(static f => f.Kind == SourceChangeKind.Deleted ? 1 : 0)
            .ThenBy(static f => f.Path, StringComparer.Ordinal)
            .ToList();
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"Note: {files.Count} {(files.Count == 1 ? "file" : "files")} changed after the graph was built: ");
        builder.AppendJoin(", ", files.Take(FilesShown).Select(static f => f.Path + f.Kind switch
        {
            SourceChangeKind.New => " (new)",
            SourceChangeKind.Deleted => " (deleted)",
            _ => string.Empty,
        }));
        if (files.Count > FilesShown)
        {
            builder.Append(CultureInfo.InvariantCulture, $" and {files.Count - FilesShown} more");
        }

        builder.AppendLine();

        // Without the recorded lines (an older graph) an offset into an edited file cannot be corrected.
        bool placesAreCurrent = files.All(static f => f.Kind == SourceChangeKind.Deleted || f.Lines is not null);
        builder.Append(placesAreCurrent
            ? "Line numbers are those of the files now; a call or type written since is not in the graph"
            : "Line numbers in them can be off, and a call or type written since is not in the graph");
        bool backend = files.Any(static f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        bool frontend = files.Any(static f => !f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        if (backend && !frontend && updates is { Refusal: null })
        {
            builder.Append(updates.IsPostponed ? " yet: it is updated when more memory is free, or by 'slnmap update'." : " yet: it is being updated.");
        }
        else
        {
            builder.Append(CultureInfo.InvariantCulture, $" until {(backend && frontend ? "'slnmap analyze' and 'slnmap analyze-ts' run" : backend ? "'slnmap analyze' runs" : "'slnmap analyze-ts' runs")} again");
            builder.Append(backend && updates?.Refusal is { } reason ? $" ({reason})." : ".");
        }

        if (NameAskedFor(arguments) is { } name)
        {
            AppendLinesNaming(builder, name, files, answer);
        }

        return builder.ToString();
    }

    private static void AppendLinesNaming(StringBuilder builder, string name, List<ChangedSource> files, string answer)
    {
        var rows = new List<string>();
        int unread = 0;
        foreach (var file in files.Where(static f => f.Kind != SourceChangeKind.Deleted))
        {
            if (file.Lines is not { } lines)
            {
                unread++;
                continue;
            }

            foreach (var (number, text) in lines.ChangedLines())
            {
                string place = string.Create(CultureInfo.InvariantCulture, $"{file.Path}:{number}");
                if (Slnmap.Core.Freshness.LineMap.IndexOfWord(text, name, 0, text.Length) >= 0 && !Shows(answer, place))
                {
                    string code = text.Trim();
                    rows.Add($"  {place}{SlnmapQueries.CodeSeparator}{(code.Length <= CodeWidth ? code : code[..CodeWidth] + "...")}");
                }
            }
        }

        if (rows.Count > 0)
        {
            builder.AppendLine();
            builder.Append(CultureInfo.InvariantCulture, $"Changed lines that name '{name}' and are not in the answer:");
            foreach (string row in rows.Take(LinesShown))
            {
                builder.AppendLine();
                builder.Append(row);
            }

            if (rows.Count > LinesShown)
            {
                builder.AppendLine();
                builder.Append(CultureInfo.InvariantCulture, $"  ... {rows.Count - LinesShown} more");
            }
        }
        else if (unread == 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $" No other changed line names '{name}'.");
        }
    }

    /// <summary>Whether the answer has a row for exactly this place ("a.cs:12" is not in "a.cs:120").</summary>
    private static bool Shows(string answer, string place)
    {
        for (int at = answer.IndexOf(place, StringComparison.Ordinal); at >= 0; at = answer.IndexOf(place, at + 1, StringComparison.Ordinal))
        {
            int next = at + place.Length;
            if (next == answer.Length || !char.IsDigit(answer[next]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>"Ns.Orders.Get(int)", "Orders.Get", "src/a/Box.tsx#Box" → the last name in it; null for a route or a pattern.</summary>
    internal static string? NameAskedFor(IEnumerable<KeyValuePair<string, JsonElement>>? arguments)
    {
        var given = (arguments ?? []).Where(static a => a.Value.ValueKind == JsonValueKind.String).ToDictionary(static a => a.Key, static a => a.Value.GetString()!, StringComparer.Ordinal);
        string? value = NameArguments.Select(given.GetValueOrDefault).FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
        if (value is null)
        {
            return null;
        }

        // Type arguments can hold dots and names of their own: "Repository<Shop.Order>.Find" asks for Find.
        int depth = 0;
        string name = string.Concat(value.Split('(')[0].Where(c => c == '<' ? depth++ < 0 : c == '>' ? depth-- < 0 : depth == 0)).Trim();
        name = name[(name.LastIndexOfAny(['.', '#']) + 1)..];
        return name.Length > 1 && name.All(static c => char.IsLetterOrDigit(c) || c is '_' or '$') ? name : null;
    }
}
