using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>What <c>explain</c> adds around one member: the code of its helpers, a whole feature, the mapping of an entity.</summary>
public sealed partial class SlnmapQueries
{
    /// <summary>A helper longer than this is a subject of its own: it is named with its length, not shown.</summary>
    private const int HelperLinesMax = 30;
    private const int HelperLinesTotal = 150;
    private const int FeatureEndpointCap = 60;
    private const int FeatureCheckedEndpoints = 25;
    private const int FeatureCheckCap = 12;

    private const string EntityConfiguration = "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration";

    /// <summary>The step every request passes, by the libraries that have one.</summary>
    private static readonly string[] PipelineSteps = ["Mediator.IPipelineBehavior", "MediatR.IPipelineBehavior"];

    /// <summary>
    /// The methods of this solution a member calls, in the order it calls them. A short one comes with its
    /// code, of an interface member the only implementation: a guard or a loader called "EnsureStatus" says
    /// that there is a rule, not which one, and opening its file is what a reader does next. The others are
    /// named with where they are and how long.
    /// </summary>
    /// <returns>The helpers whose code was shown.</returns>
    private async Task<IReadOnlyList<SymbolNode>> AppendCalleesAsync(
        StringBuilder builder, SymbolNode member, LineResolver source, HashSet<string> shown, CancellationToken cancellationToken)
    {
        var callees = await CalleesInOrderAsync(member, cancellationToken).ConfigureAwait(false);
        if (callees.Count == 0)
        {
            return [];
        }

        // What a frontend function is for is the request it sends, so that comes first and with its endpoint.
        foreach (var call in callees.Where(static c => c.Kind == NodeKind.FrontendCallSite))
        {
            var endpoints = await TargetsOfAsync(call.Id, [RelationshipKind.CallsEndpoint, RelationshipKind.Uses], cancellationToken).ConfigureAwait(false);
            string target = endpoints.Count > 0 ? string.Join(", ", endpoints.Select(e => e.Fqn + LocationSuffix(e, source))) : "no endpoint of this solution";
            builder.AppendLine($"Sends {VerbOf(call)} {call.Name} -> {target}");
        }

        callees = [.. callees.Where(static c => c.Kind != NodeKind.FrontendCallSite)];
        var helpers = new List<SymbolNode>();
        var code = new StringBuilder();
        var rows = new List<string>();
        int left = HelperLinesTotal;
        foreach (var callee in callees)
        {
            var implementations = callee.Kind == NodeKind.Method ? await ProductionImplementationsOfAsync(callee, cancellationToken).ConfigureAwait(false) : [];
            var runs = implementations.Count == 1 ? implementations[0] : callee;
            var body = implementations.Count > 1 || callee.Kind is not (NodeKind.Method or NodeKind.FrontendFunction or NodeKind.FrontendType) ? [] : SourceLinesOf(runs, source).Lines;
            int lines = body.Count;

            // A declaration without a body (an interface member the framework implements) shows nothing the call does not.
            bool hasBody = body.Any(static l => l.Text.Contains('{', StringComparison.Ordinal) || l.Text.Contains("=>", StringComparison.Ordinal));
            if (hasBody && lines <= HelperLinesMax && lines <= left && shown.Add(runs.Id))
            {
                left -= lines;
                helpers.Add(runs);
                AppendSource(code, runs.Kind == NodeKind.FrontendType ? "Type" : "Calls", runs, source, HelperLinesMax);
                continue;
            }

            string length = lines > HelperLinesMax ? $" ({lines.ToString(CultureInfo.InvariantCulture)} lines)" : string.Empty;
            rows.Add(implementations.Count == 1
                ? $"  {ShortName(callee)}, implemented{LocationSuffix(runs, source)}{length}"
                : $"  {ShortName(callee)}{LocationSuffix(callee, source)}{length}{DeclaredAs(callee, source)}");
        }

        // A short helper often leaves the rule itself to its own class: "EnsureEditable" asks "LockKey".
        foreach (var helper in helpers.ToList())
        {
            foreach (var next in await CalleesInOrderAsync(helper, cancellationToken).ConfigureAwait(false))
            {
                if (next.Kind != NodeKind.Method || OwnerOf(next) != OwnerOf(helper) || !shown.Add(next.Id))
                {
                    continue;
                }

                int lines = SourceLinesOf(next, source).Lines.Count;
                if (lines <= HelperLinesMax && lines <= left)
                {
                    left -= lines;
                    helpers.Add(next);
                    AppendSource(code, $"{helper.Name} calls", next, source, HelperLinesMax);
                }
                else
                {
                    rows.Add($"  {ShortName(next)}, from {helper.Name}{LocationSuffix(next, source)} ({lines.ToString(CultureInfo.InvariantCulture)} lines)");
                }
            }
        }

        builder.Append(code);
        if (rows.Count > 0)
        {
            string title = IsFrontendKind(member.Kind) ? "Renders and uses" : helpers.Count > 0 ? "Also calls" : "Calls in this solution";
            builder.AppendLine($"{title} ({rows.Count}):");
            foreach (string row in rows.Take(ExplainListCap))
            {
                builder.AppendLine(row);
            }

            AppendMore(builder, rows.Count, ExplainListCap);
        }

        return helpers;
    }

    private async Task<IReadOnlyList<SymbolNode>> CalleesInOrderAsync(SymbolNode member, CancellationToken cancellationToken)
    {
        RelationshipKind[] kinds = IsFrontendKind(member.Kind) ? [RelationshipKind.Renders, RelationshipKind.UsesHook, RelationshipKind.Uses] : [RelationshipKind.Calls];
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            foreach (var edge in await _store.GetEdgesAsync(member.Id, EdgeDirection.Outgoing, kind, cancellationToken).ConfigureAwait(false))
            {
                int at = edge.Location?.SpanStart ?? int.MaxValue;
                order[edge.TargetId] = Math.Min(order.GetValueOrDefault(edge.TargetId, int.MaxValue), at);
            }
        }

        return [.. (await _store.GetNodesByIdsAsync(order.Keys, cancellationToken).ConfigureAwait(false))
            .Where(static c => c.Kind != NodeKind.Constructor)
            .OrderBy(c => order[c.Id]).ThenBy(static c => c.Fqn, StringComparer.Ordinal)];
    }

    /// <summary>" | export const NOTE_MIN = 10": for a value and a one-line type the declaration is the answer.</summary>
    private static string DeclaredAs(SymbolNode node, LineResolver source) =>
        node is { Kind: NodeKind.FrontendValue or NodeKind.FrontendType, FilePath: { } file, Span: { } span } && source.TextOf(file, span.Start) is { Length: > 0 } code
            ? CodeSeparator + code
            : string.Empty;

    /// <summary>The full name of the type that declares a member.</summary>
    private static string OwnerOf(SymbolNode member)
    {
        string path = member.Fqn.Split('(')[0];
        int dot = path.LastIndexOf('.');
        return dot < 0 ? string.Empty : path[..dot];
    }

    /// <summary>
    /// The lines of a declaration worth reading, with their numbers: its attributes are included,
    /// documentation comments and empty lines are not.
    /// </summary>
    private static (int First, int Last, IReadOnlyList<(int Number, string Text)> Lines) SourceLinesOf(SymbolNode node, LineResolver source)
    {
        if (node.FilePath is not { } file || node.Span is not { } span || source.LinesOf(file) is not { } lines)
        {
            return (0, 0, []);
        }

        int first = int.Parse(source.LineOf(file, Math.Min(span.Start, source.LengthOf(file))), CultureInfo.InvariantCulture);
        int last = int.Parse(source.LineOf(file, Math.Min(span.End, source.LengthOf(file))), CultureInfo.InvariantCulture);
        while (first > 1 && lines[first - 2].TrimStart().StartsWith('['))
        {
            first--;
        }

        return (first, last, [.. Enumerable.Range(first, Math.Min(last, lines.Length) - first + 1)
            .Select(n => (Number: n, Text: lines[n - 1].TrimEnd()))
            .Where(static l => l.Text.Length > 0 && !l.Text.TrimStart().StartsWith("///", StringComparison.Ordinal))]);
    }

    /// <summary>What runs around every request, whichever endpoint it comes from. Empty when no such step is in this solution.</summary>
    private async Task<string> PipelineLineAsync(LineResolver source, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string step in PipelineSteps)
        {
            ids.UnionWith((await _store.FindExternalBaseUsesAsync(step, cancellationToken).ConfigureAwait(false)).Select(static u => u.TypeId));
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var steps = (await _store.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false))
            .Where(s => !isTest(s)).OrderBy(static s => s.Fqn, StringComparer.Ordinal)
            .Select(s => $"{s.Name}{LocationSuffix(s, source)}").ToList();
        return steps.Count == 0 ? string.Empty : $"Around every request ({steps.Count}): {string.Join("; ", steps)}";
    }

    // ------------------------------------------------------------------------------------------ a feature

    /// <summary>
    /// Every endpoint of a feature in one table: the registration, the request with its attributes, and
    /// the lines of the handler that decide who gets what. "Which of these has no permission?" is a
    /// question about all of them, and answering it one endpoint at a time means opening every file.
    /// </summary>
    private async Task<string> ExplainFeatureAsync(string asked, IReadOnlyList<SymbolNode> endpoints, CancellationToken cancellationToken)
    {
        var source = new LineResolver();
        var builder = new StringBuilder();
        builder.AppendLine($"{endpoints.Count} endpoints under {asked}:");
        var page = endpoints.Take(FeatureEndpointCap).ToList();
        foreach (string file in page.Select(static e => e.FilePath).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            AppendRouteGroups(builder, file, source);
        }

        bool withChecks = endpoints.Count <= FeatureCheckedEndpoints;
        foreach (var endpoint in page)
        {
            string code = endpoint.FilePath is { } file ? source.TextOf(file, endpoint.Span?.Start ?? 0) : string.Empty;
            builder.AppendLine($"{endpoint.Fqn}{LocationSuffix(endpoint, source)}{(code.Length > 0 ? CodeSeparator + code : string.Empty)}");
            var (entries, requests) = await EntriesAndRequestsAsync(endpoint, cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                string attributes = AttributesOf(entry, source);
                if (attributes.Length > 0 || requests.Count == 0)
                {
                    builder.AppendLine($"  {ShortName(entry)}{LocationSuffix(entry, source)}{CodeSeparator}{(attributes.Length > 0 ? attributes : "no attribute")}");
                }

                if (requests.Count == 0 && withChecks)
                {
                    AppendChecks(builder, entry, source);
                }
            }

            foreach (var request in requests)
            {
                string attributes = AttributesOf(request, source);
                builder.AppendLine($"  {ShortName(request)}{LocationSuffix(request, source)}{CodeSeparator}{(attributes.Length > 0 ? attributes : "no attribute")}");
                foreach (var handle in withChecks ? await HandleMethodsOfAsync(request, cancellationToken).ConfigureAwait(false) : [])
                {
                    if (!string.Equals(handle.FilePath, request.FilePath, StringComparison.Ordinal))
                    {
                        builder.AppendLine($"  {ShortName(handle)}{LocationSuffix(handle, source)}");
                    }

                    AppendChecks(builder, handle, source);
                }
            }
        }

        if (endpoints.Count > page.Count)
        {
            builder.AppendLine($"...and {endpoints.Count - page.Count} more: ask for a longer route, like {string.Join(" or ", LongerRoutesOf(endpoints).Take(4))}.");
        }

        if (await PipelineLineAsync(source, cancellationToken).ConfigureAwait(false) is { Length: > 0 } pipeline)
        {
            builder.AppendLine(pipeline);
        }

        builder.AppendLine(withChecks
            ? "Under each endpoint: the attributes of its request or method, then the lines of the handler that refuse, check or filter. "
                + "They are picked by how they are written, so read one endpoint with explain before calling a check missing."
            : $"Under each endpoint: the attributes of its request or method. For the checks in the handlers ask for at most {FeatureCheckedEndpoints} endpoints at once, "
                + $"like {string.Join(" or ", LongerRoutesOf(endpoints).Take(4))}.");
        return builder.ToString().TrimEnd();
    }

    /// <summary>The routes one segment longer that hold the most of these endpoints.</summary>
    private static IEnumerable<string> LongerRoutesOf(IReadOnlyList<SymbolNode> endpoints)
    {
        var routes = endpoints.Select(static e => e.Name.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToList();
        int common = Enumerable.Range(0, routes.Min(static r => r.Length))
            .TakeWhile(i => routes.All(r => string.Equals(r[i], routes[0][i], StringComparison.OrdinalIgnoreCase))).Count();
        return routes.Where(r => r.Length > common + 1)
            .GroupBy(r => "/" + string.Join('/', r.Take(common + 1)), StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .OrderByDescending(static g => g.Count()).ThenBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => $"{g.Key}/*");
    }

    /// <summary>The route groups a file declares: what they require holds for every endpoint registered on them.</summary>
    private static void AppendRouteGroups(StringBuilder builder, string file, LineResolver source)
    {
        if (source.LinesOf(file) is not { } lines)
        {
            return;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("MapGroup(", StringComparison.Ordinal))
            {
                continue;
            }

            int first = i;
            var statement = new StringBuilder(LineComment().Replace(lines[i], string.Empty).Trim());
            while (!statement.ToString().EndsWith(';') && i + 1 < lines.Length && i - first < SignatureLinesMax * 2)
            {
                statement.Append(LineComment().Replace(lines[++i], string.Empty).Trim());
            }

            builder.AppendLine($"Group — {file}:{(first + 1).ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{statement}");
        }
    }

    [GeneratedRegex(@"(?<!:)//.*$")]
    private static partial Regex LineComment();

    private static string AttributesOf(SymbolNode node, LineResolver source) =>
        string.Join(' ', SourceLinesOf(node, source).Lines.Select(static l => l.Text.Trim()).TakeWhile(static t => t.StartsWith('[')));

    private static void AppendChecks(StringBuilder builder, SymbolNode member, LineResolver source)
    {
        var checks = new List<(int Number, string Text)>();
        bool goesOn = false;
        foreach (var line in SourceLinesOf(member, source).Lines)
        {
            // A condition written over several lines is one check: half of it reads like a check that is missing.
            if (goesOn || CheckLine().IsMatch(line.Text))
            {
                checks.Add(line);
                goesOn = ConditionGoesOn().IsMatch(line.Text);
            }
            else if (OpensLambda().IsMatch(line.Text))
            {
                goesOn = true;
            }
        }

        foreach (var (number, text) in checks.Take(FeatureCheckCap))
        {
            string line = text.Trim();
            builder.AppendLine($"    {number.ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{(line.Length <= CodeWidth ? line : line[..CodeWidth] + "...")}");
        }

        if (checks.Count > FeatureCheckCap)
        {
            builder.AppendLine($"    ...and {checks.Count - FeatureCheckCap} more lines like these.");
        }
    }

    /// <summary>
    /// A line that refuses, checks or filters: a throw, a guard, a permission question, a call named like a
    /// check, a comparison inside a lambda, a query's "where", or one condition of several.
    /// </summary>
    [GeneratedRegex(@"^(?!\s*//).*(\bthrow\b|\bGuard\.|HasPermission|IsInRole|Forbid|Unauthorized|\b(Ensure|Require|Validate|Verify|Check|Authorize|Can)[A-Z]\w*\(|=>[^=].*(==|!=|\.Contains\()|=>\s*!|(&&|\|\|)\s*$)|^\s*(&&|\|\||where\s(?!\w+\s*:))")]
    private static partial Regex CheckLine();

    [GeneratedRegex(@"(&&|\|\||=>|==|!=|\bthrow)\s*$")]
    private static partial Regex ConditionGoesOn();

    /// <summary>The start of a filter whose condition is on the next line.</summary>
    [GeneratedRegex(@"\b(Where|Any|All|First|Single|Last|Count)\w*\((\w+\s*=>)?\s*$")]
    private static partial Regex OpensLambda();

    /// <summary>The endpoints whose route starts with a prefix, in the order of their routes.</summary>
    private async Task<IReadOnlyList<SymbolNode>> EndpointsUnderAsync(string prefix, CancellationToken cancellationToken)
    {
        string wanted = RouteTemplate.Normalize(prefix).TrimEnd('/');
        return [.. (await _store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false))
            .Where(e => RouteTemplate.Normalize(e.Name) is { } route
                && (route.Equals(wanted, StringComparison.OrdinalIgnoreCase) || route.StartsWith(wanted + "/", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(static e => e.Fqn, StringComparer.Ordinal)];
    }

    /// <summary>The endpoints a type registers or serves: an endpoint group, a controller.</summary>
    private async Task<IReadOnlyList<SymbolNode>> EndpointsOfTypeAsync(SymbolNode type, CancellationToken cancellationToken)
    {
        var contained = await TargetsOfAsync(type.Id, [RelationshipKind.Contains], cancellationToken).ConfigureAwait(false);
        var handled = await EndpointsHandledByAsync([.. contained.Where(static m => m.Kind == NodeKind.Method)], cancellationToken).ConfigureAwait(false);
        return [.. contained.Where(static m => m.Kind == NodeKind.Endpoint).Concat(handled).DistinctBy(static e => e.Id)
            .OrderBy(static e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(static e => e.Fqn, StringComparer.Ordinal)];
    }

    // ------------------------------------------------------------------------------------------ an entity

    /// <summary>
    /// How an entity is stored: its configuration class (filter, row version, keys, delete rules), and the
    /// sets it is read and written through. The class alone shows none of that.
    /// </summary>
    private async Task AppendEntityAsync(StringBuilder builder, SymbolNode entity, LineResolver source, CancellationToken cancellationToken)
    {
        var uses = await _store.FindExternalBaseUsesAsync($"{EntityConfiguration}<{entity.Fqn}>", cancellationToken).ConfigureAwait(false);
        foreach (var configuration in await _store.GetNodesByIdsAsync(uses.Select(static u => u.TypeId).Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false))
        {
            AppendSource(builder, "Stored by", configuration, source, ExplainSourceLines);
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var typed = (await SourcesOfAsync(entity.Id, cancellationToken).ConfigureAwait(false))
            .Where(p => p.Kind == NodeKind.Property && !isTest(p) && p.FilePath is not null).ToList();
        var sets = typed.Where(p => DbSetOf(p, source) == entity.Name).OrderBy(static p => p.Fqn, StringComparer.Ordinal).ToList();
        await AppendHoldersAsync(builder, entity, typed, sets, source, cancellationToken).ConfigureAwait(false);
        foreach (var set in sets)
        {
            builder.AppendLine($"Read and written through {ShortName(set)}{LocationSuffix(set, source)}: find_usages lists every place.");
        }

        if (sets.Count > 0)
        {
            await AppendChangersAsync(builder, entity, sets, source, isTest, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The other stored types that point to an entity, by a key named after it or a property of its type:
    /// what a delete leaves behind. A type is stored when the same context has a set of it, so that the
    /// many DTOs with the same key stay out.
    /// </summary>
    private async Task AppendHoldersAsync(
        StringBuilder builder, SymbolNode entity, IReadOnlyList<SymbolNode> typed, IReadOnlyList<SymbolNode> sets, LineResolver source, CancellationToken cancellationToken)
    {
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (string context in sets.Select(OwnerOf).Distinct(StringComparer.Ordinal))
        {
            foreach (var type in await _store.GetNodesByFqnAsync(context, cancellationToken).ConfigureAwait(false))
            {
                stored.UnionWith((await MembersOfAsync(type.Id, cancellationToken).ConfigureAwait(false)).Select(m => DbSetOf(m, source)).OfType<string>());
            }
        }

        var keys = await _store.GetNodesByNameAsync(entity.Name + "Id", cancellationToken).ConfigureAwait(false);
        var holders = typed.Concat(keys)
            .Where(p => p.Kind == NodeKind.Property && p.FilePath is not null && !sets.Contains(p) && stored.Contains(OwnerOf(p).Split('.')[^1]))
            .DistinctBy(static p => p.Id)
            .GroupBy(OwnerOf, StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal).ToList();
        if (holders.Count == 0)
        {
            return;
        }

        builder.AppendLine($"Entities that point to it ({holders.Count}):");
        foreach (var holder in holders.Take(ExplainListCap))
        {
            var members = holder.OrderBy(static p => p.Span?.Start ?? 0).ToList();
            builder.AppendLine($"  {holder.Key.Split('.')[^1]}: {string.Join(", ", members.Select(static p => p.Name))}{LocationSuffix(members[0], source)}");
        }

        AppendMore(builder, holders.Count, ExplainListCap);
    }

    private static string? DbSetOf(SymbolNode property, LineResolver source) =>
        property is { Kind: NodeKind.Property, FilePath: { } file } && DbSetType().Match(source.TextOf(file, property.Span?.Start ?? 0)) is { Success: true } match
            ? match.Groups[1].Value
            : null;

    [GeneratedRegex(@"\bDbSet<(?:[\w.]+\.)?(\w+)>")]
    private static partial Regex DbSetType();
}
