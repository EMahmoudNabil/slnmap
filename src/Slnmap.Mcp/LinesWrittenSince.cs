using System.Text.RegularExpressions;
using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

/// <summary>A line that is new or changed since the graph was built, with the names in it.</summary>
/// <param name="File">Where it is.</param>
/// <param name="Number">Its line now, 1-based.</param>
/// <param name="Code">The line, trimmed.</param>
/// <param name="Names">The names written in it, but not the ones it declares.</param>
/// <param name="Inside">The member of the graph it is in; null when that member is new as well.</param>
/// <param name="NewMember">The name of the new member it is in, when it is in one.</param>
/// <param name="FileNames">Every name in the file, changed lines or not.</param>
internal sealed record WrittenLine(
    string File, int Number, string Code, IReadOnlySet<string> Names, SymbolNode? Inside, string? NewMember, IReadOnlySet<string> FileNames);

/// <summary>
/// Reads the changed lines as text: which names each one uses and which member it is in. That is no
/// compiler's answer, but enough to go on from a call that was written after the graph was built.
/// </summary>
internal static partial class LinesWrittenSince
{
    /// <summary>More than this is another version of the code, not an edit: the graph has to be built again.</summary>
    public const int Cap = 5_000;

    /// <param name="changes">The files that changed.</param>
    /// <param name="nodesByFile">The symbols of those files, at their places now.</param>
    public static IReadOnlyList<WrittenLine> Read(SourceChanges changes, ILookup<string, SymbolNode> nodesByFile)
    {
        var written = new List<WrittenLine>();
        foreach (var file in changes.Files.Values.OrderBy(static f => f.Path, StringComparer.Ordinal))
        {
            if (file.Lines is not { } map)
            {
                continue;
            }

            var members = nodesByFile[file.Path].Where(static n => n.Span is not null && n.Span != LiveGraphStore.Gone && IsMember(n.Kind)).ToList();
            var declared = nodesByFile[file.Path].Where(static n => n.Span is not null).Select(static n => n.Span!.Value.Start).ToHashSet();
            string? newMember = null;
            var fileNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (number, start, text, isChanged) in map.Lines())
            {
                if (!SaysNothing().IsMatch(text.TrimStart()))
                {
                    fileNames.UnionWith(Name().Matches(text).Select(static m => m.Value));
                }

                var inside = members
                    .Where(m => m.Span!.Value.Start <= start + text.Length && start <= m.Span.Value.End)
                    .MinBy(static m => m.Span!.Value.End - m.Span!.Value.Start);

                // A declaration the graph does not have starts a member; one it has, or a change of nothing, ends it.
                var declaration = isChanged ? Declaration().Match(text) : Match.Empty;
                newMember = inside is not null ? null : declaration.Success ? declaration.Groups["name"].Value : newMember;
                string code = text.Trim();
                if (!isChanged || code.Length == 0 || SaysNothing().IsMatch(code))
                {
                    continue;
                }

                var names = Name().Matches(text)
                    .Where(m => !declared.Contains(start + m.Index) && !(declaration.Success && m.Index == declaration.Groups["name"].Index))
                    .Select(static m => m.Value)
                    .ToHashSet(StringComparer.Ordinal);
                written.Add(new WrittenLine(file.Path, number, code, names, inside, newMember, fileNames));
                if (written.Count > Cap)
                {
                    return written;
                }
            }
        }

        return written;
    }

    private static bool IsMember(NodeKind kind) =>
        kind is NodeKind.Method or NodeKind.Constructor or NodeKind.Property or NodeKind.Field or NodeKind.Event
            or NodeKind.FrontendFunction or NodeKind.FrontendComponent or NodeKind.FrontendHook or NodeKind.FrontendValue;

    [GeneratedRegex(@"[A-Za-z_$][\w$]*")]
    private static partial Regex Name();

    /// <summary>Comments, and the lines that only make a name available.</summary>
    [GeneratedRegex(@"^(//|/\*|\*|using\s+[\w.=\s]+;|import\b|namespace\b|[{}()\[\];,]+$)")]
    private static partial Regex SaysNothing();

    /// <summary>"public async Task&lt;X&gt; Load(", "export function useX(", "const load = (": a member that starts on this line.</summary>
    [GeneratedRegex(@"^\s*(?:(?:(?:public|private|protected|internal|static|async|override|virtual|abstract|sealed|partial|new|readonly)\s+)+(?:[\w.<>\[\],?()]+\s+)+?|(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s+|(?:export\s+)?const\s+(?=\w+[^=]*=\s*(?:async\s*)?(?:\(|\w+\s*=>|useCallback|useMemo|memo|forwardRef)))(?<name>\w+)\s*(?:<[^>]*>)?\s*(?:\(|=|:)")]
    private static partial Regex Declaration();
}
