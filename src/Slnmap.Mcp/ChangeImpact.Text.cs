using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Slnmap.Mcp;

/// <summary>The two forms of the answer: text, cut to what a reader needs first, and everything as JSON.</summary>
public sealed partial record ChangeImpact
{
    private const int ChangedFilesShown = 30;
    private const int NamesPerRow = 8;
    private const int ReachedShown = 30;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public string Describe(string? baseRef)
    {
        int files = ComparedWith.Sum(static r => r.Files);
        string with = string.Join(", ", ComparedWith.Select(static r => $"{Path.GetFileName(r.Root)} at {r.Commit[..12]}"));
        string Short(string file)
        {
            // From the root of its repository, with the name of that in front when there are two.
            string path = file.Replace('\\', '/');
            var repository = ComparedWith.FirstOrDefault(r => path.StartsWith(r.Root.Replace('\\', '/').TrimEnd('/') + "/", OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
            return repository is null ? path : (ComparedWith.Count > 1 ? Path.GetFileName(repository.Root) + "/" : string.Empty) + path[(repository.Root.TrimEnd('/', '\\').Length + 1)..];
        }

        var builder = new StringBuilder();
        builder.AppendLine(string.IsNullOrWhiteSpace(baseRef)
            ? $"Changes since the last commit ({with}): {files} file(s), {Symbols.Count} symbol(s) of the graph."
            : $"Changes since the branch left '{baseRef}' ({with}), uncommitted ones included: {files} file(s), {Symbols.Count} symbol(s) of the graph.");
        foreach (string problem in NotCompared)
        {
            builder.AppendLine($"Not compared: {problem}");
        }

        if (files == 0)
        {
            return builder.Append(string.IsNullOrWhiteSpace(baseRef) ? "Nothing to follow. To ask about a whole branch, name what it is compared with (base)." : "Nothing to follow.").ToString();
        }

        var byFile = Symbols.GroupBy(static s => s.File, StringComparer.Ordinal).ToList();
        AppendCapped(builder, "Changed symbols", Symbols.Count, byFile, ChangedFilesShown, file =>
            $"  {Short(file.Key)}:{file.First().Line?.ToString(CultureInfo.InvariantCulture) ?? "?"} {SlnmapQueries.ShortList([.. file.Select(static s => s.Name + (s.Removed ? " (removed)" : string.Empty)).Distinct(StringComparer.Ordinal)], NamesPerRow)}");
        AppendCapped(builder, "Endpoints reached, nearest first", Endpoints.Count, Endpoints, ReachedShown, static e => $"  {e}");
        if (FrontendCalls.Count > 0)
        {
            builder.AppendLine($"Frontend calls reached: {FrontendCalls.Count}.");
        }

        AppendCapped(builder, "Route pages reached, nearest first", Pages.Count, Pages, ReachedShown, static p => $"  {p}");
        AppendCapped(builder, "Test files, nearest first", Tests.Count, Tests, ReachedShown, t =>
            $"  {Short(t.File)}{(t.Hops is { } hops ? $" ({(t.Tests.Count > 0 ? $"{t.Tests.Count.ToString(CultureInfo.InvariantCulture)} test(s), " : string.Empty)}{SlnmapQueries.HopsLabel(hops)})" : " (no way from it to the changed code)")}{(t.Changed ? " [changed]" : string.Empty)}");
        if (Tests.Count == 0)
        {
            builder.AppendLine("No test reaches the change.");
        }

        foreach (var reason in NotFollowed.GroupBy(static f => f.Reason, StringComparer.Ordinal))
        {
            builder.AppendLine($"Not followed, {reason.Key} ({reason.Count()}): {SlnmapQueries.ShortList([.. reason.Select(f => Short(f.File))], NamesPerRow)}");
        }

        if (!Complete)
        {
            builder.AppendLine("The walk stopped at its limit: there is more than this.");
        }

        builder.Append("By calls and references in the code. What reads a changed text or configuration file, or reaches the code only over HTTP or by reflection, is not here.");
        return builder.ToString();
    }

    private static void AppendCapped<T>(StringBuilder builder, string title, int count, IReadOnlyList<T> rows, int cap, Func<T, string> rowOf)
    {
        if (rows.Count == 0)
        {
            return;
        }

        builder.AppendLine($"{title} ({count}):");
        foreach (var row in rows.Take(cap))
        {
            builder.AppendLine(rowOf(row));
        }

        if (rows.Count > cap)
        {
            builder.AppendLine($"  ...and {rows.Count - cap} more ('slnmap changes --json' has them all).");
        }
    }
}
