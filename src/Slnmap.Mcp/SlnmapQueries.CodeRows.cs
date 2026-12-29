using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int CodeWidth = 160;
    private const int TestRowCap = 10;
    private const int LinesPerRowCap = 20;
    private const int ImpactRowCap = 60;
    private const int NamesPerFileCap = 4;
    private const int ContextRowCap = 15;
    private const int ContextLinesMax = 25;
    private const int SignatureLinesMax = 6;

    /// <summary>Between the symbol and the code of a row; <see cref="AnswerCompactor"/> leaves what follows alone.</summary>
    internal const string CodeSeparator = " | ";

    /// <summary>
    /// Where a list comes from, said in the answer itself: an agent that cannot tell runs the same search
    /// again as text. "Complete" only for C#, where the compiler binds every reference, and only when no
    /// markup was left out; a React list can miss a component that is chosen at run time.
    /// </summary>
    private async Task<string> BasisOfAsync(SymbolNode node, bool cutOff, CancellationToken cancellationToken)
    {
        if (IsFrontendKind(node.Kind))
        {
            return "Followed through imports and renders by the TypeScript compiler, not matched by name.";
        }

        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        bool markup = new[] { MetaKeys.RazorFilesDetected, MetaKeys.RazorPagesNotModeled }
            .Any(key => meta.TryGetValue(key, out string? count) && count is not ("0" or ""));
        if (_store is LiveGraphStore live && live.Changes.Files.Keys.Any(static f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            return "The compiler bound each reference, as the C# code was when the graph was built; the files changed since are not compiled.";
        }

        return markup
            ? "The compiler bound each reference in the C# code. Razor markup is not analyzed: search .razor and .cshtml files as text."
            : $"Complete for the C# code{(cutOff ? " down to that depth" : string.Empty)}: the compiler bound each reference, so a text search can only add comments and strings.";
    }

    /// <summary>One frontend call as a row: where, the code, and the line that opens the block around it (usually the function).</summary>
    private static string CallSiteRow(SymbolNode call, string? marker, LineResolver source)
    {
        marker += CallSiteIdentity.IsFromFactory(call) ? " (made by a factory)" : string.Empty;
        if (call.FilePath is not { } file || call.Span is not { } span)
        {
            return call.Fqn + marker;
        }

        string code = source.TextOf(file, span.Start);
        string around = source.EnclosingLineOf(file, span.Start);
        return $"{call.Fqn}{marker}{(code.Length > 0 ? CodeSeparator + code : string.Empty)}{(around.Length > 0 ? $"  (inside: {around})" : string.Empty)}";
    }

    /// <summary>One usage as a row: the member that has it, where it is, and what the row says about how.</summary>
    private readonly record struct UsageRow(SymbolNode User, RelationshipEdge? Reference, string Tags);

    /// <summary>
    /// ":148,183,218": the lines of the member where it uses the symbol. All of them, because whoever changes the
    /// callers from a list with the first line alone leaves the other calls behind.
    /// </summary>
    private static string LinesOf(RelationshipEdge reference, LineResolver source) => LineList(reference.Locations, source);

    private static string LineList(IEnumerable<EdgeLocation> places, LineResolver source)
    {
        var lines = places.Select(p => source.LineOf(p.FilePath, p.SpanStart)).Distinct(StringComparer.Ordinal).ToList();
        return string.Join(',', lines.Take(LinesPerRowCap)) + (lines.Count > LinesPerRowCap ? $" and {lines.Count - LinesPerRowCap} more lines" : string.Empty);
    }

    /// <summary>For a row of a member that changes the value: where it only reads it, or nothing.</summary>
    private static string ReadsNote(RelationshipEdge write, RelationshipEdge? all, LineResolver source)
    {
        var written = write.Locations.Select(p => source.LineOf(p.FilePath, p.SpanStart)).ToHashSet(StringComparer.Ordinal);
        string reads = LineList((all?.Locations ?? []).Where(p => !written.Contains(source.LineOf(p.FilePath, p.SpanStart))), source);
        return reads.Length > 0 ? $" [reads at {reads}]" : string.Empty;
    }

    /// <summary>
    /// The usage list for an agent: production code first, each row with the line of code, then the tests
    /// as one short list. Paging counts the production rows only, so a widely tested symbol does not
    /// spend its first page on tests.
    /// </summary>
    private async Task AppendUsageRowsAsync(StringBuilder builder, IReadOnlyList<UsageRow> rows, int offset, int context, CancellationToken cancellationToken)
    {
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var production = rows.Where(r => !isTest(r.User)).ToList();
        var tests = rows.Where(r => isTest(r.User)).ToList();
        var source = new LineResolver();

        int cap = context > 0 ? ContextRowCap : UsageCap;
        var page = production.Skip(offset).Take(cap).ToList();
        if (page.Count == 0 && offset > 0)
        {
            builder.AppendLine(PastTheEnd(offset, Math.Max(production.Count, 1), cap, "usage(s) outside tests"));
        }

        var shown = new StringBuilder();
        foreach (var row in page)
        {
            if (context > 0 && row.Reference is { Location: not null } reference && row.User.Span is not null)
            {
                AppendCodeAround(shown, row, reference, Math.Min(context, ContextLinesMax), source);
            }
            else
            {
                shown.AppendLine(CodeRow(row.User, row.Reference, row.Tags, source));
            }
        }

        string code = shown.ToString();
        builder.Append(code);
        if (context > 0)
        {
            await AppendConstantsAsync(builder, [.. page.Select(static r => r.User)], source, cancellationToken, code).ConfigureAwait(false);
        }

        AppendNextPage(builder, offset, page.Count, production.Count);
        if (tests.Count > 0 && offset == 0)
        {
            builder.AppendLine($"In tests ({tests.Count}): {ShortList([.. tests.Select(static t => ShortName(t.User)).Distinct(StringComparer.Ordinal)], TestRowCap)}");
        }

        if (rows.Count > 0 && offset == 0)
        {
            builder.AppendLine(await BasisOfAsync(rows[0].User, cutOff: false, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>Each usage with the lines around it, inside its member; a signature above the first window is shown too.</summary>
    private static void AppendCodeAround(StringBuilder builder, UsageRow row, RelationshipEdge reference, int context, LineResolver source)
    {
        string file = reference.Location!.Value.FilePath;
        if (source.LinesOf(file) is not { } lines || row.User.Span is not { } span)
        {
            builder.AppendLine(CodeRow(row.User, reference, row.Tags, source));
            return;
        }

        int NumberAt(int offset) => int.Parse(source.LineOf(file, Math.Min(offset, source.LengthOf(file))), CultureInfo.InvariantCulture);
        int[] places = [.. reference.Locations.Select(l => NumberAt(l.SpanStart)).Distinct().Take(LinesPerRowCap)];
        int at = places[0];
        bool inMember = span != LiveGraphStore.Gone && string.Equals(row.User.FilePath, file, StringComparison.Ordinal);
        int start = inMember ? NumberAt(span.Start) : at;
        int first = inMember ? Math.Max(start, at - context) : at - context;
        int end = inMember ? NumberAt(span.End) : lines.Length;

        builder.AppendLine($"  {file}:{LinesOf(reference, source)} {ShortName(row.User)}{row.Tags}");
        int signatureEnd = start;
        while (signatureEnd < first - 1 && signatureEnd - start < SignatureLinesMax && !lines[signatureEnd - 1].Contains(')'))
        {
            signatureEnd++;
        }

        var numbers = (first > start ? Enumerable.Range(start, signatureEnd - start + 1) : [])
            .Concat(places.SelectMany(place =>
            {
                int from = Math.Max(Math.Max(first, place - context), 1);
                return Enumerable.Range(from, Math.Max(Math.Min(end, place + context) - from + 1, 0));
            })).Distinct().Order().ToList();
        int indent = numbers.Where(n => lines[n - 1].Trim().Length > 0).Min(n => lines[n - 1].Length - lines[n - 1].TrimStart().Length);
        int previous = 0;
        foreach (int number in numbers)
        {
            if (previous > 0 && number > previous + 1)
            {
                builder.AppendLine("  ...");
            }

            previous = number;
            if (lines[number - 1].Trim().Length == 0)
            {
                continue;
            }

            builder.AppendLine($"  {number.ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{lines[number - 1].TrimEnd()[indent..]}");
        }
    }

    /// <summary>"  path:12,30 Type.Member [tags] | the code on line 12".</summary>
    private static string CodeRow(SymbolNode node, RelationshipEdge? reference, string tags, LineResolver source)
    {
        var place = reference?.Location;
        string? file = place?.FilePath ?? node.FilePath;
        if (file is null)
        {
            return $"  {ShortName(node)}{tags}";
        }

        int offset = place?.SpanStart ?? node.Span?.Start ?? 0;
        string code = source.TextOf(file, offset);
        return $"  {file}:{(place is null ? source.LineOf(file, offset) : LinesOf(reference!, source))} {ShortName(node)}{tags}{(code.Length > 0 ? CodeSeparator + code : string.Empty)}";
    }

    /// <summary>
    /// The name as a reader says it, <c>Type.Member</c>: the path in the same row has the namespace, and
    /// the tools accept it back when it is unique. A React symbol keeps the name behind its file's.
    /// </summary>
    private static string ShortName(SymbolNode node)
    {
        if (IsFrontendKind(node.Kind) || node.Kind == NodeKind.Endpoint)
        {
            int hash = node.Fqn.LastIndexOf('#');
            return hash >= 0 ? node.Fqn[(hash + 1)..] : node.Fqn;
        }

        int parts = IsTypeKind(node.Kind) || node.Kind is NodeKind.Namespace or NodeKind.Project ? 1 : 2;
        int end = node.Fqn.Length;
        int depth = 0;
        for (int i = 0; i < node.Fqn.Length; i++)
        {
            char c = node.Fqn[i];
            depth += c == '<' ? 1 : c == '>' ? -1 : 0;
            if (c == '(' && depth == 0)
            {
                end = i;
                break;
            }
        }

        // Dots inside a type argument list do not separate the parts of the name itself.
        depth = 0;
        for (int i = end - 1; i > 0; i--)
        {
            char c = node.Fqn[i];
            depth += c == '>' ? 1 : c == '<' ? -1 : 0;
            if (c == '.' && depth == 0 && --parts == 0)
            {
                return node.Fqn[(i + 1)..end];
            }
        }

        return node.Fqn[..end];
    }

    internal static string ShortList(IReadOnlyList<string> items, int cap) =>
        string.Join(", ", items.Take(cap)) + (items.Count > cap ? $", ...and {(items.Count - cap).ToString(CultureInfo.InvariantCulture)} more" : string.Empty);

    /// <summary>
    /// Whether a symbol is test code: it belongs to a project named like one, or it is a frontend file
    /// where a test runner looks (<c>__tests__</c>, <c>.test.</c>, <c>.spec.</c>).
    /// </summary>
    private async Task<Func<SymbolNode, bool>> TestCodeFilterAsync(CancellationToken cancellationToken) =>
        _isTest ??= await ReadTestCodeFilterAsync(cancellationToken).ConfigureAwait(false);

    private Func<SymbolNode, bool>? _isTest;

    private async Task<Func<SymbolNode, bool>> ReadTestCodeFilterAsync(CancellationToken cancellationToken)
    {
        var attributor = ProjectAttributor.From(await _store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false));
        return node => IsFrontendKind(node.Kind)
            ? node.Fqn.Contains("__tests__", StringComparison.Ordinal) || node.Fqn.Contains(".test.", StringComparison.Ordinal) || node.Fqn.Contains(".spec.", StringComparison.Ordinal)
            : attributor.ProjectOf(node.FilePath)?.Contains("Test", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// The blast radius for an agent: what it reaches at the far end (endpoints, frontend calls, pages),
    /// then the production code in between, nearest first, where a direct user comes with its line of code.
    /// Tests are counted, not listed.
    /// </summary>
    private async Task AppendImpactRowsAsync(
        StringBuilder builder, IReadOnlyList<ReachableNode> all, IReadOnlyCollection<string> seedIds, bool cutOff, int offset, CancellationToken cancellationToken)
    {
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var source = new LineResolver();
        var farEnds = all.Where(r => r.Node.Kind is NodeKind.Endpoint or NodeKind.FrontendCallSite || RoutePageOf(r.Node) is not null).ToList();
        var production = all.Where(r => !isTest(r.Node)).Except(farEnds).ToList();
        int tests = all.Count(r => isTest(r.Node));

        if (offset == 0)
        {
            var endpoints = farEnds.Where(static r => r.Node.Kind == NodeKind.Endpoint).ToList();
            if (endpoints.Count > 0)
            {
                builder.AppendLine($"Endpoints reached ({endpoints.Count}):");
                foreach (var endpoint in endpoints.Take(ImpactListCap))
                {
                    builder.AppendLine($"  {endpoint.Node.Fqn}{LocationSuffix(endpoint.Node, source)}");
                }

                AppendMore(builder, endpoints.Count, ImpactListCap);
            }

            var calls = farEnds.Where(r => r.Node.Kind == NodeKind.FrontendCallSite && !isTest(r.Node)).Select(static r => r.Node).ToList();
            if (calls.Count > 0)
            {
                var inferred = await InferredLinkMarkersAsync(calls, cancellationToken).ConfigureAwait(false);
                builder.AppendLine($"Frontend calls to them ({calls.Count}){await FrontendFolderAsync(cancellationToken).ConfigureAwait(false)}:");
                foreach (var call in calls.Take(ImpactListCap))
                {
                    builder.AppendLine($"  {call.Fqn}{inferred.GetValueOrDefault(call.Id) ?? string.Empty}");
                }

                AppendMore(builder, calls.Count, ImpactListCap);
            }

            var pages = farEnds.Where(static r => RoutePageOf(r.Node) is not null)
                .GroupBy(static r => RoutePageOf(r.Node)!, StringComparer.Ordinal)
                .Select(static g => (File: g.Key, Node: g.OrderBy(static r => r.Depth).ThenBy(static r => r.Node.Kind == NodeKind.FrontendComponent ? 0 : 1).First()))
                .ToList();
            if (pages.Count > 0)
            {
                builder.AppendLine($"Route pages reached ({pages.Count}), each with a shortest way down to it:");
                var reached = all.ToDictionary(static r => r.Node.Id, StringComparer.Ordinal);
                var nearer = new Dictionary<string, ReachableNode?>(StringComparer.Ordinal);
                foreach (var (file, node) in pages.Take(ImpactListCap))
                {
                    builder.AppendLine($"  {file}{await WayDownAsync(node, reached, nearer, cancellationToken).ConfigureAwait(false)}");
                }

                AppendMore(builder, pages.Count, ImpactListCap);
            }
        }

        // A direct user comes with its line. Further out, one row per file is enough to know where to look,
        // and a file that is already in the answer needs no second row.
        var direct = await DirectReferencesAsync(seedIds, production.Where(static r => r.Depth == 1).Select(static r => r.Node.Id), cancellationToken).ConfigureAwait(false);
        var near = production.Where(r => r.Depth == 1).ToList();
        var shown = near.Concat(farEnds).Select(static r => r.Node.FilePath).ToHashSet(StringComparer.Ordinal);
        var further = production.Where(r => r.Depth > 1 && !shown.Contains(r.Node.FilePath))
            .GroupBy(static r => r.Node.FilePath ?? string.Empty, StringComparer.Ordinal)
            .Select(static g => (Depth: g.Min(static r => r.Depth), File: g.Key, Names: g.OrderBy(static r => r.Depth).Select(static r => ShortName(r.Node)).Distinct(StringComparer.Ordinal).ToList()))
            .OrderBy(static g => g.Depth).ThenBy(static g => g.File, StringComparer.Ordinal).ToList();
        var rows = near.Select(r => direct.TryGetValue(r.Node.Id, out var reference)
                ? CodeRow(r.Node, reference, string.Empty, source)
                : $"  {(r.Node.FilePath is { } file ? $"{file}:{source.LineOf(file, r.Node.Span?.Start ?? 0)} " : string.Empty)}{ShortName(r.Node)}")
            .Concat(further.Select(static g => $"  {(g.File.Length > 0 ? g.File + " " : string.Empty)}{ShortList(g.Names, NamesPerFileCap)} (distance {g.Depth})"))
            .ToList();
        if (rows.Count == 0 && offset > 0)
        {
            builder.AppendLine(PastTheEnd(offset, Math.Max(rows.Count, 1), ImpactRowCap, "row(s)"));
        }
        else if (rows.Count > 0)
        {
            var page = rows.Skip(offset).Take(ImpactRowCap).ToList();
            builder.AppendLine($"Production code: {near.Count} direct dependent(s) with the line, then {further.Count} more file(s){PageNote(offset, rows.Count, ImpactRowCap)}:");
            foreach (string row in page)
            {
                builder.AppendLine(row);
            }

            AppendNextPage(builder, offset, page.Count, rows.Count);
        }

        if (tests > 0 && offset == 0)
        {
            builder.AppendLine($"Test code that depends on it: {tests} symbol(s), not listed.");
        }

        if (all.Count > 0 && offset == 0)
        {
            builder.AppendLine(await BasisOfAsync(all[0].Node, cutOff, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>" in web-app": frontend names are relative to a repository the other paths are not in.</summary>
    private async Task<string> FrontendFolderAsync(CancellationToken cancellationToken)
    {
        string? root = (await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault(MetaKeys.FrontendGitRepoRoot)?.TrimEnd('/', '\\');
        return string.IsNullOrEmpty(root) ? string.Empty : $" in {root[(root.LastIndexOfAny(['/', '\\']) + 1)..]}";
    }

    private static void AppendMore(StringBuilder builder, int total, int cap)
    {
        if (total > cap)
        {
            builder.AppendLine($"  ...and {total - cap} more.");
        }
    }

    /// <summary>
    /// " > OrdersPage > OrderTable": the components between a page and the changing symbol, one per hop.
    /// The page alone says that it is reached; an agent then searches for how.
    /// </summary>
    private async Task<string> WayDownAsync(
        ReachableNode from, IReadOnlyDictionary<string, ReachableNode> reached, Dictionary<string, ReachableNode?> nearer, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        for (var current = from; current.Depth > 1;)
        {
            if (!nearer.TryGetValue(current.Node.Id, out var next))
            {
                var edges = await _store.GetEdgesAsync(current.Node.Id, EdgeDirection.Outgoing, cancellationToken: cancellationToken).ConfigureAwait(false);
                next = edges.Where(static e => e.Kind != RelationshipKind.Contains)
                    .Select(e => reached.GetValueOrDefault(e.TargetId))
                    .Where(r => r is not null && r.Depth == current.Depth - 1)
                    .OrderBy(static r => r!.Node.Kind == NodeKind.FrontendModule ? 1 : 0).ThenBy(static r => r!.Node.Fqn, StringComparer.Ordinal)
                    .FirstOrDefault();
                nearer[current.Node.Id] = next;
            }

            if (next is null)
            {
                break;
            }

            // A file on the way (a barrel that re-exports) is not a step a reader can see on the page.
            if (next.Node.Kind != NodeKind.FrontendModule)
            {
                names.Add(ShortName(next.Node));
            }

            current = next;
        }

        return names.Count == 0 ? string.Empty : " > " + string.Join(" > ", names);
    }

    private const string EveryPageUnderIt = " (every page under it)";

    /// <summary>The page a node is in, or the layout, which is on every page of its folder.</summary>
    private static string? RoutePageOf(SymbolNode node)
    {
        if (node.Kind is not (NodeKind.FrontendComponent or NodeKind.FrontendFunction or NodeKind.FrontendModule))
        {
            return null;
        }

        string file = node.Fqn.Split('#')[0];
        return NextRoutePage().IsMatch(file) ? file : NextRouteLayout().IsMatch(file) ? file + EveryPageUnderIt : null;
    }

    /// <summary>Where each direct user refers to one of the changing symbols, by user id.</summary>
    private async Task<Dictionary<string, RelationshipEdge>> DirectReferencesAsync(
        IReadOnlyCollection<string> seedIds, IEnumerable<string> userIds, CancellationToken cancellationToken)
    {
        var users = userIds.ToHashSet(StringComparer.Ordinal);
        var first = new Dictionary<string, RelationshipEdge>(StringComparer.Ordinal);
        foreach (var kind in UsageKinds)
        {
            foreach (var edge in await _store.GetEdgesAsync(seedIds.ToList(), EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false))
            {
                if (users.Contains(edge.SourceId))
                {
                    first[edge.SourceId] = first.TryGetValue(edge.SourceId, out var kept) ? RelationshipEdge.Merge(kept, edge) : edge;
                }
            }
        }

        return first.Where(static e => e.Value.Location is not null).ToDictionary(StringComparer.Ordinal);
    }
}
