using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>From an HTTP call in the frontend to the pages that show it.</summary>
public sealed partial class SlnmapQueries
{
    private const int CallerRowCap = 6;
    private const int UserNameCap = 4;
    private const int PageNameCap = 3;
    private const int BarrelDepth = 3;
    private const int PageDepth = 30;

    /// <summary>
    /// Who calls the function an HTTP call sits in, and which hooks, components and route pages that
    /// reaches. <paramref name="withCode"/>: show that function, which says what the call sends.
    /// </summary>
    private async Task AppendWayToPagesAsync(
        StringBuilder builder, SymbolNode call, ILookup<string, SymbolNode> frontend, LineResolver source, Func<SymbolNode, bool> isTest, bool withCode, CancellationToken cancellationToken)
    {
        var held = await _store.GetEdgesAsync(call.Id, EdgeDirection.Incoming, RelationshipKind.Uses, cancellationToken).ConfigureAwait(false);
        if (held.Count == 0)
        {
            await AppendWayByTextAsync(builder, call, frontend, source, isTest, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var holder in await _store.GetNodesByIdsAsync(held.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false))
        {
            if (holder.Kind is NodeKind.FrontendComponent or NodeKind.FrontendHook)
            {
                builder.AppendLine($"    in {holder.Name}{await UsersAndPagesAsync(holder, isTest, cancellationToken).ConfigureAwait(false)}");
            }
            else if (holder.Kind != NodeKind.FrontendModule)
            {
                if (withCode && SourceLinesOf(holder, source).Lines.Count <= HelperLinesMax)
                {
                    AppendSource(builder, "Function", holder, source, HelperLinesMax);
                }

                await AppendUsersOfAsync(builder, holder, "    ", source, isTest, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>One row per place that uses a frontend declaration: the line, what it is in, and the pages that shows it on.</summary>
    private async Task AppendUsersOfAsync(
        StringBuilder builder, SymbolNode used, string indent, LineResolver source, Func<SymbolNode, bool> isTest, CancellationToken cancellationToken)
    {
        var edges = (await _store.GetEdgesAsync(used.Id, EdgeDirection.Incoming, null, cancellationToken).ConfigureAwait(false))
            .Where(static e => e.Kind is RelationshipKind.Uses or RelationshipKind.UsesMember or RelationshipKind.Renders or RelationshipKind.UsesHook)
            .DistinctBy(static e => e.SourceId).ToList();
        var users = (await _store.GetNodesByIdsAsync(edges.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false)).ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var rows = new List<string>();
        int tests = 0;
        foreach (var edge in edges.OrderBy(e => users[e.SourceId].Fqn, StringComparer.Ordinal))
        {
            var user = users[edge.SourceId];
            if (isTest(user))
            {
                tests++;
                continue;
            }

            // "export const orderApi = { save }" hands the function on; who uses it from there has an edge of its own.
            string code = edge.Location is { } at ? source.TextOf(at.FilePath, at.SpanStart) : string.Empty;
            if (user.Kind == NodeKind.FrontendValue && NotACall().IsMatch(code))
            {
                continue;
            }

            string place = edge.Location is { } location ? $"{FileOfFrontend(user)}:{source.LineOf(location.FilePath, location.SpanStart)}" : user.Fqn;
            string inside = user.Kind == NodeKind.FrontendModule
                ? string.Empty
                : $"  (in {ShortName(user)}{(rows.Count < CallerRowCap ? await UsersAndPagesAsync(user, isTest, cancellationToken).ConfigureAwait(false) : string.Empty)})";
            rows.Add($"{indent}used by {place}{CodeSeparator}{code}{inside}");
        }

        string inTests = tests > 0 ? $" ({tests} in tests)" : string.Empty;
        if (rows.Count == 0)
        {
            builder.AppendLine($"{indent}nothing in the frontend code uses {ShortName(used)}{inTests}.");
        }

        foreach (string row in rows.Take(CallerRowCap))
        {
            builder.AppendLine(row);
        }

        if (rows.Count > CallerRowCap)
        {
            builder.AppendLine($"{indent}...and {rows.Count - CallerRowCap} more places{inTests}: find_usages {ShortName(used)}.");
        }
    }

    /// <summary>"src/a.ts" of "src/a.ts#name", of "src/a.ts" and of the call "GET src/a.ts:3:9".</summary>
    private static string FileOfFrontend(SymbolNode node) =>
        node.Kind == NodeKind.FrontendCallSite ? node.Fqn[(node.Fqn.IndexOf(' ') + 1)..].Split(':')[0] : node.Fqn.Split('#')[0];

    /// <summary>
    /// The same from a graph without the functions of the frontend (slnmap-ts up to 0.5.0): what it has is
    /// who imports the file of a service function, and in those files the function is called by name.
    /// </summary>
    private async Task AppendWayByTextAsync(
        StringBuilder builder, SymbolNode call, ILookup<string, SymbolNode> frontend, LineResolver source, Func<SymbolNode, bool> isTest, CancellationToken cancellationToken)
    {
        if (call.FilePath is not { } file || call.Span is not { } span || CallPlace().Match(call.Fqn) is not { Success: true } place)
        {
            return;
        }

        string module = place.Groups["file"].Value;
        if (HolderOf(frontend[module], span.Start) is { } holder)
        {
            builder.AppendLine($"    in {holder.Name}{await UsersAndPagesAsync(holder, isTest, cancellationToken).ConfigureAwait(false)}");
            return;
        }

        // "getAll: () => http.get(…)" is on the line of the call, a longer function opens on a line above it.
        string line = source.TextOf(file, span.Start);
        string opening = ArrowFunction().IsMatch(line) ? line : source.EnclosingLineOf(file, span.Start);
        if (FunctionName().Match(opening) is not { Success: true } function || source.WholeText(file) is not { } own)
        {
            return;
        }

        // "save" of an object or a class is called on it, "orderService.save(": the name alone is anybody's.
        string name = function.Groups["name"].Value;
        bool ofObject = source.LinesOf(file)!.Any(l => l.Length > 0 && char.IsWhiteSpace(l[0]) && string.Equals(l.Trim(), opening, StringComparison.Ordinal));
        var calls = new Regex($@"(?<![\w$.])(?:(?<owner>[\w$]+)\s*\??\.\s*)?(?<name>{Regex.Escape(name)})(?![\w$])", RegexOptions.CultureInvariant);
        var rows = new List<string>();
        var described = new HashSet<string>(StringComparer.Ordinal);
        foreach (var importer in await ImportersOfAsync(module, cancellationToken).ConfigureAwait(false))
        {
            if (isTest(importer) || importer.FilePath is not { } path || source.WholeText(path) is not { } text)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in calls.Matches(text))
            {
                // The file that has the function must also export what it is called on.
                string owner = match.Groups["owner"].Value;
                int at = match.Groups["name"].Index;
                string code = source.TextOf(path, at);
                if (NotACall().IsMatch(code) || (ofObject && owner.Length == 0)
                    || (owner.Length > 0 && !Regex.IsMatch(own, $@"\bexport\s+(default\s+)?((abstract\s+)?class|const|let|var|function)?\s*{Regex.Escape(owner)}\b|\bexport\s*\{{[^}}]*\b{Regex.Escape(owner)}\b")
                        && !Regex.IsMatch(text, $@"\bimport\s*\*\s*as\s+{Regex.Escape(owner)}\b")))
                {
                    continue;
                }

                string number = source.LineOf(path, at);
                if (seen.Add(number))
                {
                    string user = HolderOf(frontend[importer.Fqn], at) is { } inside
                        ? $"  (in {inside.Name}{(described.Add(inside.Id) ? await UsersAndPagesAsync(inside, isTest, cancellationToken).ConfigureAwait(false) : string.Empty)})"
                        : string.Empty;
                    rows.Add($"    called by {importer.Fqn}:{number}{CodeSeparator}{code}{user}");
                }
            }
        }

        // Its own file calls it plainly or through "this"; the line that opens it is not a call.
        var ownLines = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in calls.Matches(own))
        {
            int at = match.Groups["name"].Index;
            string code = source.TextOf(file, at);
            if (match.Groups["owner"].Value is "" or "this" && !NotACall().IsMatch(code) && FunctionName().Match(code).Groups["name"].Value != name
                && own.AsSpan(at + name.Length).TrimStart().StartsWith("(") && ownLines.Add(source.LineOf(file, at)))
            {
                rows.Add($"    called by {module}:{source.LineOf(file, at)}{CodeSeparator}{code}  (inside: {source.EnclosingLineOf(file, at)})");
            }
        }

        if (rows.Count == 0)
        {
            builder.AppendLine($"    no call of {name} found in the files that import this one.");
        }

        foreach (string row in rows.Take(CallerRowCap))
        {
            builder.AppendLine(row);
        }

        if (rows.Count > CallerRowCap)
        {
            builder.AppendLine($"    ...and {rows.Count - CallerRowCap} more places that call {name}.");
        }
    }

    /// <summary>The innermost hook or component of a file around an offset.</summary>
    private static SymbolNode? HolderOf(IEnumerable<SymbolNode> nodes, int offset) =>
        nodes.Where(n => n.Span is { } s && s.Start <= offset && offset <= s.End).MinBy(static n => n.Span!.Value.End - n.Span!.Value.Start);

    /// <summary>"; used by A, B; pages: src/app/…/page.tsx".</summary>
    private async Task<string> UsersAndPagesAsync(SymbolNode holder, Func<SymbolNode, bool> isTest, CancellationToken cancellationToken)
    {
        // Only what uses the name itself: that a file imports a barrel says nothing about one name in it.
        var visited = new HashSet<string>(StringComparer.Ordinal) { holder.Id };
        var users = new List<string>();
        var pages = new SortedSet<string>(StringComparer.Ordinal);
        List<SymbolNode> level = [holder];
        for (int depth = 0; depth < PageDepth && level.Count > 0; depth++)
        {
            pages.UnionWith(level.Select(RoutePageOf).OfType<string>());
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kind in new[] { RelationshipKind.UsesHook, RelationshipKind.Renders, RelationshipKind.Uses })
            {
                ids.UnionWith((await _store.GetEdgesAsync(level.Select(static n => n.Id).ToList(), EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false)).Select(static e => e.SourceId));
            }

            level = [.. (await _store.GetNodesByIdsAsync(ids.Where(visited.Add), cancellationToken).ConfigureAwait(false)).Where(n => !isTest(n))];
            if (depth == 0)
            {
                users = [.. level.Select(static n => n.Fqn).Order(StringComparer.Ordinal)];
            }
        }

        return (users.Count > 0 ? $"; used by {ShortList(users, UserNameCap)}" : string.Empty)
            + (pages.Count > 0 ? $"; pages: {ShortList(WithoutThoseUnderALayout(pages), PageNameCap)}" : string.Empty);
    }

    /// <summary>A layout says "every page under it", so those pages, and the layouts among them, need no name of their own.</summary>
    private static List<string> WithoutThoseUnderALayout(IReadOnlyCollection<string> pages)
    {
        var folders = pages.Where(static p => p.EndsWith(EveryPageUnderIt, StringComparison.Ordinal))
            .Select(static p => p[..(p.LastIndexOf('/') + 1)]).ToList();
        return [.. pages.Where(p => !folders.Any(f => p.StartsWith(f, StringComparison.Ordinal) && !(p.EndsWith(EveryPageUnderIt, StringComparison.Ordinal) && p.LastIndexOf('/') + 1 == f.Length)))];
    }

    /// <summary>The files that import a module, also through a barrel that re-exports it.</summary>
    private async Task<IReadOnlyList<SymbolNode>> ImportersOfAsync(string module, CancellationToken cancellationToken)
    {
        var importers = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var level = (await _store.GetNodesByFqnAsync(module, cancellationToken).ConfigureAwait(false)).Where(static n => n.Kind == NodeKind.FrontendModule).ToList();
        for (int depth = 0; depth <= BarrelDepth && level.Count > 0; depth++)
        {
            var barrels = new List<SymbolNode>();
            foreach (var node in level.Where(n => visited.Add(n.Id)))
            {
                foreach (var importer in await ModulesPointingAtAsync(node, RelationshipKind.Imports, cancellationToken).ConfigureAwait(false))
                {
                    importers[importer.Id] = importer;
                }

                barrels.AddRange(await ModulesPointingAtAsync(node, RelationshipKind.ReExports, cancellationToken).ConfigureAwait(false));
            }

            level = barrels;
        }

        return [.. importers.Values.OrderBy(static n => n.Fqn, StringComparer.Ordinal)];
    }

    private async Task<IReadOnlyList<SymbolNode>> ModulesPointingAtAsync(SymbolNode node, RelationshipKind kind, CancellationToken cancellationToken)
    {
        var edges = await _store.GetEdgesAsync(node.Id, EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false);
        return [.. (await _store.GetNodesByIdsAsync(edges.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false)).Where(static n => n.Kind == NodeKind.FrontendModule)];
    }

    /// <summary>"POST src/orders/service.ts:12:5".</summary>
    [GeneratedRegex(@"^\w+ (?<file>.+?):\d+:\d+(?: .+)?$")]
    private static partial Regex CallPlace();

    /// <summary>The name a line gives to the function it opens: "async save(", "save: async (", "export const save = guarded(", "function save(".</summary>
    [GeneratedRegex(@"^(?:(?:export|default|async|const|let|function\*?|public|private|protected|static|readonly)\s+)*(?<name>[A-Za-z_$][\w$]*)\s*(?:<[^(]*>)?\s*[(:=]")]
    private static partial Regex FunctionName();

    [GeneratedRegex(@"^(?:(?:export|const|let|async)\s+)*[A-Za-z_$][\w$]*\s*[:=]\s*(?:async\s*)?(?:\([^)]*\)[^=]*|[\w$]+\s*)=>")]
    private static partial Regex ArrowFunction();

    /// <summary>An import, a re-export or a comment names a function without calling it.</summary>
    [GeneratedRegex(@"^(import\b|export\s*[{*]|//|/?\*|[\w$]+,?$|\}\s*from\b)")]
    private static partial Regex NotACall();
}
