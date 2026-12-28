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

    /// <summary>What a method too long to show refuses and checks: the first of it, for each one and for all.</summary>
    private const int LongMethodChecks = 8;
    private const int LongMethodChecksTotal = 40;
    private const int FeatureEndpointCap = 60;
    private const int FeatureCheckedEndpoints = 25;
    private const int FeatureReadChecks = 6;
    private const int FeatureWriteChecks = 24;

    private const string EntityConfiguration = "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration";

    /// <summary>The step every request passes, by the libraries that have one.</summary>
    private static readonly string[] PipelineSteps = ["Mediator.IPipelineBehavior", "MediatR.IPipelineBehavior"];

    /// <summary>
    /// The methods of this solution a member calls, in the order it calls them. A short one comes with its
    /// code, of an interface member the only implementation: a guard or a loader called "EnsureStatus" says
    /// that there is a rule, not which one, and opening its file is what a reader does next. The others are
    /// named with where they are and how long, a long one with what it refuses.
    /// </summary>
    private async Task<Callees> AppendCalleesAsync(
        StringBuilder builder, SymbolNode member, LineResolver source, HashSet<string> shown, CancellationToken cancellationToken)
    {
        var callees = await CalleesInOrderAsync(member, cancellationToken).ConfigureAwait(false);
        if (callees.Count == 0)
        {
            return new Callees([], []);
        }

        // What a frontend function is for is the request it sends, so that comes first and with its endpoint.
        foreach (var call in callees.Where(static c => c.Kind == NodeKind.FrontendCallSite))
        {
            var endpoints = await TargetsOfAsync(call.Id, [RelationshipKind.CallsEndpoint, RelationshipKind.Uses], cancellationToken).ConfigureAwait(false);
            string target = endpoints.Count > 0 ? string.Join(", ", endpoints.Select(e => e.Fqn + LocationSuffix(e, source))) : "no endpoint of this solution";
            builder.AppendLine($"Sends {VerbOf(call)} {call.Name} -> {target}");
        }

        bool frontend = IsFrontendKind(member.Kind);
        return await AppendCodeOfAsync(
            builder, "Calls", frontend ? "Renders and uses" : "Also calls", [.. callees.Where(static c => c.Kind != NodeKind.FrontendCallSite)], source, shown, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="Shown">The methods whose code is in the answer.</param>
    /// <param name="Long">The methods too long for that, of which it has the checks.</param>
    private sealed record Callees(IReadOnlyList<SymbolNode> Shown, IReadOnlyList<SymbolNode> Long)
    {
        public IEnumerable<SymbolNode> All => Shown.Concat(Long);
    }

    private async Task<Callees> AppendCodeOfAsync(
        StringBuilder builder, string title, string others, IReadOnlyList<SymbolNode> callees, LineResolver source, HashSet<string> shown, CancellationToken cancellationToken)
    {
        var helpers = new List<SymbolNode>();
        var code = new StringBuilder();
        var rows = new List<string>();
        var longer = new List<SymbolNode>();
        int left = HelperLinesTotal;
        int checksLeft = LongMethodChecksTotal;

        // "SaveAsync (80 lines)" says that there is more to know and not what: the lines that decide are most of it.
        string ChecksOf(SymbolNode method, IReadOnlyList<(int Number, string Text)> body)
        {
            var checks = MemberChecks.Of(body);
            int count = Math.Min(Math.Min(checks.Count, LongMethodChecks), checksLeft);
            longer.Add(method);
            checksLeft -= count;
            string more = count > 0 && checks.Count > count ? $"{Environment.NewLine}    ...and {checks.Count - count} more checks from line {checks[count].Line.ToString(CultureInfo.InvariantCulture)} on." : string.Empty;
            return string.Concat(checks.Take(count).Select(static c => $"{Environment.NewLine}    {c.Line.ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{c.Text}")) + more;
        }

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
                AppendSource(code, runs.Kind == NodeKind.FrontendType ? "Type" : title, runs, source, HelperLinesMax);
                continue;
            }

            string length = lines > HelperLinesMax ? $" ({lines.ToString(CultureInfo.InvariantCulture)} lines)" : string.Empty;
            string checks = length.Length > 0 && callee.Kind == NodeKind.Method && rows.Count < ExplainListCap && shown.Add(runs.Id) ? ChecksOf(runs, body) : string.Empty;
            rows.Add((implementations.Count == 1
                ? $"  {ShortName(callee)}, implemented{LocationSuffix(runs, source)}{length}"
                : $"  {ShortName(callee)}{LocationSuffix(callee, source)}{length}{DeclaredAs(callee, source)}") + checks);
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

                var body = SourceLinesOf(next, source).Lines;
                int lines = body.Count;
                if (lines <= HelperLinesMax && lines <= left)
                {
                    left -= lines;
                    helpers.Add(next);
                    AppendSource(code, $"{helper.Name} calls", next, source, HelperLinesMax);
                }
                else
                {
                    string checks = lines > HelperLinesMax && rows.Count < ExplainListCap ? ChecksOf(next, body) : string.Empty;
                    rows.Add($"  {ShortName(next)}, from {helper.Name}{LocationSuffix(next, source)} ({lines.ToString(CultureInfo.InvariantCulture)} lines){checks}");
                }
            }
        }

        builder.Append(code);
        if (rows.Count > 0)
        {
            builder.AppendLine($"{(others == "Also calls" && helpers.Count == 0 ? "Calls in this solution" : others)} ({rows.Count}):");
            foreach (string row in rows.Take(ExplainListCap))
            {
                builder.AppendLine(row);
            }

            AppendMore(builder, rows.Count, ExplainListCap);
        }

        return new Callees(helpers, longer);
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
        if (node.FilePath is not { } file || node.Span is not { } span || span == LiveGraphStore.Gone || source.LinesOf(file) is not { } lines)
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

    /// <summary>
    /// What runs around every request, whichever endpoint it comes from. Empty when no such step is in this
    /// solution. Every answer has it, so it is the names alone, and the word they all end with once.
    /// </summary>
    internal static string PipelineLine(IReadOnlyList<SymbolNode> steps)
    {
        if (steps.Count == 0)
        {
            return string.Empty;
        }

        string word = steps.Count > 1 ? LastWord().Match(steps[0].Name).Value : string.Empty;
        return word.Length > 0 && steps.All(s => s.Name.Length > word.Length && s.Name.EndsWith(word, StringComparison.Ordinal))
            ? $"Around every request (each a ...{word}): {string.Join(", ", steps.Select(s => s.Name[..^word.Length]))}"
            : $"Around every request: {string.Join(", ", steps.Select(static s => s.Name))}";
    }

    [GeneratedRegex("[A-Z][a-z]+$")]
    private static partial Regex LastWord();

    private async Task<IReadOnlyList<SymbolNode>> PipelineStepsAsync(CancellationToken cancellationToken) =>
        _pipelineSteps ??= await ReadPipelineStepsAsync(cancellationToken).ConfigureAwait(false);

    private IReadOnlyList<SymbolNode>? _pipelineSteps;

    private async Task<IReadOnlyList<SymbolNode>> ReadPipelineStepsAsync(CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string step in PipelineSteps)
        {
            ids.UnionWith((await _store.FindExternalBaseUsesAsync(step, cancellationToken).ConfigureAwait(false)).Select(static u => u.TypeId));
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        return [.. (await _store.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false))
            .Where(s => !isTest(s)).OrderBy(static s => s.Fqn, StringComparer.Ordinal)];
    }

    /// <summary>What an attribute on a request means: the checks of the step around every request that reads it.</summary>
    private async Task AppendAttributeChecksAsync(
        StringBuilder builder, IReadOnlyList<SymbolNode> steps, IReadOnlyList<SymbolNode> users, LineResolver source, CancellationToken cancellationToken)
    {
        var attributes = users.SelectMany(u => AttributeName().Matches(AttributesOf(u, source)).Select(static m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            var code = SourceLinesOf(step, source).Lines;
            if (attributes.FirstOrDefault(a => code.Any(l => l.Text.Contains(a + "Attribute", StringComparison.Ordinal))) is not { } read)
            {
                continue;
            }

            foreach (var handle in (await MembersOfAsync(step.Id, cancellationToken).ConfigureAwait(false)).Where(static m => m is { Kind: NodeKind.Method, Name: "Handle" }))
            {
                builder.AppendLine($"  {step.Name} reads [{read}]:");
                AppendChecks(builder, handle, source, FeatureWriteChecks);
            }
        }
    }

    [GeneratedRegex(@"\[(?:\w+\.)*(\w+)")]
    private static partial Regex AttributeName();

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
        var writers = new List<SymbolNode>();
        var users = new List<SymbolNode>();
        var writerChecks = new StringBuilder();
        foreach (var endpoint in page)
        {
            string code = endpoint.FilePath is { } file ? source.TextOf(file, endpoint.Span?.Start ?? 0) : string.Empty;
            builder.AppendLine($"{endpoint.Fqn}{LocationSuffix(endpoint, source)}{(code.Length > 0 ? CodeSeparator + code : string.Empty)}");
            var (entries, requests) = await EntriesAndRequestsAsync(endpoint, cancellationToken).ConfigureAwait(false);
            bool writes = !endpoint.Fqn.StartsWith("GET ", StringComparison.Ordinal);
            void Checks(SymbolNode member)
            {
                string shown = AppendChecks(builder, member, source, writes ? FeatureWriteChecks : FeatureReadChecks);
                users.Add(member);
                if (writes)
                {
                    writers.Add(member);
                    writerChecks.Append(shown);
                }
            }

            users.AddRange(entries.Concat(requests));
            foreach (var entry in entries)
            {
                string attributes = AttributesOf(entry, source);
                if (attributes.Length > 0 || requests.Count == 0)
                {
                    builder.AppendLine($"  {ShortName(entry)}{LocationSuffix(entry, source)}{CodeSeparator}{(attributes.Length > 0 ? attributes : NothingIn(entry, source, "no attribute"))}");
                }

                if (requests.Count == 0 && withChecks)
                {
                    Checks(entry);
                }
            }

            foreach (var request in requests)
            {
                string attributes = AttributesOf(request, source);
                builder.AppendLine($"  {ShortName(request)}{LocationSuffix(request, source)}{CodeSeparator}{(attributes.Length > 0 ? attributes : NothingIn(request, source, "no attribute"))}");
                foreach (var handle in withChecks ? await HandleMethodsOfAsync(request, cancellationToken).ConfigureAwait(false) : [])
                {
                    int before = builder.Length;
                    if (!string.Equals(handle.FilePath, request.FilePath, StringComparison.Ordinal))
                    {
                        builder.AppendLine($"  {ShortName(handle)}{LocationSuffix(handle, source)}");
                    }

                    Checks(handle);
                    if (builder.ToString(before, builder.Length - before).Contains(CodeSeparator, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // Silence reads like "no check", and the check is often in what the handler hands the work to.
                    var next = await HandedToAsync(handle, request, cancellationToken).ConfigureAwait(false);
                    string nothing = NothingIn(handle, source, "no check found in the handler");
                    builder.AppendLine(next.Count == 0
                        ? $"    {nothing}"
                        : $"    {nothing}; it goes on to {string.Join(", ", next.Take(4).Select(n => ShortName(n) + LocationSuffix(n, source)))}");
                }
            }
        }

        if (endpoints.Count > page.Count)
        {
            builder.AppendLine($"...and {endpoints.Count - page.Count} more: ask for a longer route, like {string.Join(" or ", LongerRoutesOf(endpoints).Take(4))}.");
        }

        var shared = await AppendSharedChecksAsync(builder, writers, writerChecks.ToString(), source, cancellationToken).ConfigureAwait(false);
        await AppendRulesOfWrittenAsync(builder, [.. writers, .. shared.All], source, cancellationToken).ConfigureAwait(false);
        await AppendStatusesAsync(builder, withChecks ? [.. users, .. shared.All] : [], source, cancellationToken).ConfigureAwait(false);
        users.AddRange(shared.Shown);
        await AppendConstantsAsync(builder, users, source, cancellationToken, builder.ToString()).ConfigureAwait(false);
        var steps = await PipelineStepsAsync(cancellationToken).ConfigureAwait(false);
        if (steps.Count > 0)
        {
            builder.AppendLine(PipelineLine(steps));
            await AppendAttributeChecksAsync(builder, steps, users, source, cancellationToken).ConfigureAwait(false);
        }

        builder.AppendLine(withChecks
            ? "Under each endpoint: the attributes of its request or method, then every statement of the handler that refuses, checks or filters, with its condition; "
                + $"all of them for an endpoint that writes, the first {FeatureReadChecks} for one that reads. "
                + "They are picked by how they are written, so read one endpoint with explain before calling a check missing."
            : $"Under each endpoint: the attributes of its request or method. For the checks in the handlers ask for at most {FeatureCheckedEndpoints} endpoints at once, "
                + $"like {string.Join(" or ", LongerRoutesOf(endpoints).Take(4))}.");
        return builder.ToString().TrimEnd();
    }

    /// <summary>The other requests a handler sends or builds, and when there is none the methods of this solution it calls.</summary>
    private async Task<IReadOnlyList<SymbolNode>> HandedToAsync(SymbolNode handle, SymbolNode request, CancellationToken cancellationToken)
    {
        var requests = new List<SymbolNode>();
        foreach (var type in (await TargetsOfAsync(handle.Id, [RelationshipKind.References], cancellationToken).ConfigureAwait(false)).Where(t => IsTypeKind(t.Kind) && t.Id != request.Id))
        {
            if ((await TypesBuiltOnAsync(type, cancellationToken).ConfigureAwait(false)).Handlers.Count > 0)
            {
                requests.Add(type);
            }
        }

        return requests.Count > 0 ? requests : [.. (await CalleesInOrderAsync(handle, cancellationToken).ConfigureAwait(false)).Where(static c => c.Kind == NodeKind.Method)];
    }

    /// <summary>
    /// The code of the methods the handlers leave a check to, once for all of them: "EnsureOwnerAsync" says
    /// that there is a rule, not which one.
    /// </summary>
    private async Task<Callees> AppendSharedChecksAsync(
        StringBuilder builder, IReadOnlyList<SymbolNode> members, string checks, LineResolver source, CancellationToken cancellationToken)
    {
        var called = new List<SymbolNode>();
        foreach (var member in members)
        {
            called.AddRange((await CalleesInOrderAsync(member, cancellationToken).ConfigureAwait(false))
                .Where(c => c.Kind == NodeKind.Method && Regex.IsMatch(checks, $@"(?<!\bthrow [\w.]*)\b{Regex.Escape(c.Name)}(<[^()]*>)?\(", RegexOptions.CultureInvariant)));
        }

        var deciding = called.DistinctBy(static c => c.Id).Where(c => MemberChecks.Decides(c.Name, SourceLinesOf(c, source).Lines)).ToList();
        return await AppendCodeOfAsync(builder, "Check", "Also asked", deciding, source, new HashSet<string>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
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

    /// <summary>What to say where a declaration shows nothing: "none" only when its code was there to look at.</summary>
    private static string NothingIn(SymbolNode node, LineResolver source, string none) =>
        SourceLinesOf(node, source).Lines.Count > 0 ? none : "its code could not be read";

    private static string AppendChecks(StringBuilder builder, SymbolNode member, LineResolver source, int cap)
    {
        var checks = MemberChecks.Of(SourceLinesOf(member, source).Lines);
        var shown = new StringBuilder();
        foreach (var (line, text) in checks.Take(cap))
        {
            shown.AppendLine($"    {line.ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{text}");
        }

        if (checks.Count > cap)
        {
            shown.AppendLine($"    ...and {checks.Count - cap} more checks from line {checks[cap].Line.ToString(CultureInfo.InvariantCulture)} on.");
        }

        builder.Append(shown);
        return shown.ToString();
    }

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
        foreach (var configuration in await ConfigurationsOfAsync(entity, cancellationToken).ConfigureAwait(false))
        {
            AppendSource(builder, "Stored by", configuration, source, ExplainSourceLines);
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var typed = (await SourcesOfAsync(entity.Id, cancellationToken).ConfigureAwait(false))
            .Where(p => p.Kind == NodeKind.Property && !isTest(p) && p.FilePath is not null).ToList();
        var sets = typed.Where(p => DbSetOf(p, source) == entity.Name).OrderBy(static p => p.Fqn, StringComparer.Ordinal).ToList();
        if (await RulesLineAsync(entity, source, cancellationToken).ConfigureAwait(false) is { Length: > 0 } rules)
        {
            builder.AppendLine($"Rules of the database: {rules}");
        }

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
        var byName = typed.Concat(keys)
            .Where(p => p.Kind == NodeKind.Property && p.FilePath is not null && !sets.Contains(p) && stored.Contains(OwnerOf(p).Split('.')[^1]))
            .DistinctBy(static p => p.Id).GroupBy(OwnerOf, StringComparer.Ordinal).ToList();
        var model = await StoredModelOfAsync(entity.Fqn, cancellationToken).ConfigureAwait(false);
        var holders = await HoldersOfAsync(entity, byName, model?.Model, source, cancellationToken).ConfigureAwait(false);
        if (holders.Count == 0)
        {
            return;
        }

        builder.AppendLine($"Entities that point to it ({holders.Count}):");
        foreach (var holder in holders.Take(ExplainListCap))
        {
            builder.AppendLine($"  {ShortNameOf(holder.Fqn)}: {string.Join(", ", holder.Members)}{(holder.Place is { } place ? LocationSuffix(place, source) : string.Empty)}{holder.OnDelete}");
        }

        AppendMore(builder, holders.Count, ExplainListCap);
        if (MeaningOf([.. holders.Take(ExplainListCap).Select(static h => h.OnDelete)], model?.Type, source) is { Length: > 0 } meaning)
        {
            builder.AppendLine(meaning);
        }
    }

    private static string? DbSetOf(SymbolNode property, LineResolver source) =>
        property is { Kind: NodeKind.Property, FilePath: { } file } && DbSetType().Match(source.TextOf(file, property.Span?.Start ?? 0)) is { Success: true } match
            ? match.Groups[1].Value
            : null;

    [GeneratedRegex(@"\bDbSet<(?:[\w.]+\.)?(\w+)>")]
    private static partial Regex DbSetType();
}
