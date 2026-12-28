using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

public sealed partial class SlnmapQueries
{
    private const int ExplainSourceLines = 160;
    private const int ExplainWrapperLines = 14;
    private const int ExplainListCap = 40;
    private const int ExplainCandidateCap = 12;
    private const int ExplainImplementationCap = 2;
    private const int ExplainCallersWithCode = 3;

    private const string ValidatorBase = "FluentValidation.AbstractValidator<";

    /// <summary>
    /// The same answer, and without <paramref name="code"/> its outline: which code belongs to it and where, who
    /// uses it, the rules, constants and tests. That is what finding the way takes; the code is most of the length.
    /// </summary>
    public async Task<string> ExplainAsync(string target, bool code, CancellationToken cancellationToken = default)
    {
        string answer = await ExplainAsync(target, cancellationToken).ConfigureAwait(false);
        return code ? answer : Outline(answer);
    }

    /// <summary>
    /// An answer without its lines of code; the heading above them says how many there are. Attributes stay: they
    /// hold the permission and the route. The constants go: without the code nobody asks for their values.
    /// </summary>
    internal static string Outline(string answer)
    {
        var kept = new List<string>();
        int heading = 0, left = 0, total = 0;
        bool constants = false;
        foreach (string line in answer.Split('\n').Select(static l => l.TrimEnd('\r')).Append(string.Empty))
        {
            if (kept.Count > 0 && SourceLine().Match(line) is { Success: true } code)
            {
                left++;
                if (line.AsSpan(code.Length).StartsWith("[", StringComparison.Ordinal))
                {
                    kept.Add(line);
                }

                continue;
            }

            constants = line.StartsWith(ConstantsHeading, StringComparison.Ordinal) || (constants && line.StartsWith(' '));
            if (constants && line.StartsWith(' '))
            {
                continue;
            }

            if (left > 0)
            {
                kept[heading] += $" ({left} {(left == 1 ? "line" : "lines")})";
                total += left;
                left = 0;
            }

            heading = kept.Count;
            kept.Add(line);
        }

        kept.RemoveAt(kept.Count - 1);
        if (total > 0)
        {
            kept.Add($"An outline: {total} lines of code are left out. get_symbol_source shows one of these, explain without \"code\": false all of them.");
        }

        return string.Join(Environment.NewLine, kept);
    }

    private const string ConstantsHeading = "Constants it uses (";

    /// <summary>
    /// One endpoint, mediator request, handler or method with the code a reader would open next: the
    /// registration, who calls it from the frontend, the request with its attributes, the validator, the
    /// handler, what the handler calls and the tests. Following that chain by hand is a search and a file
    /// read per link, and every link is already an edge of the graph.
    /// </summary>
    /// <param name="target">A route, with or without its verb, or the name of a symbol.</param>
    public async Task<string> ExplainAsync(string target, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        string asked = (target ?? string.Empty).Trim();
        string? verb = KnownVerbs.FirstOrDefault(v => asked.StartsWith(v + " ", StringComparison.OrdinalIgnoreCase));
        string route = verb is null ? asked : asked[verb.Length..].Trim();
        if (route.StartsWith('/'))
        {
            if (route.EndsWith("/*", StringComparison.Ordinal) && await EndpointsUnderAsync(route[..^2], cancellationToken).ConfigureAwait(false) is { Count: > 0 } under)
            {
                return await ExplainFeatureAsync(route, under, cancellationToken).ConfigureAwait(false);
            }

            var found = await EndpointsMatchingAsync(route, verb, cancellationToken).ConfigureAwait(false);
            if (found.Count == 0)
            {
                // No endpoint has this route, but some continue it: the start of a route means the feature.
                return verb is null && await EndpointsUnderAsync(route, cancellationToken).ConfigureAwait(false) is { Count: > 0 } below
                    ? await ExplainFeatureAsync(route.TrimEnd('/') + "/*", below, cancellationToken).ConfigureAwait(false)
                    : await FindEndpointAsync(route, verb, cancellationToken).ConfigureAwait(false);
            }

            if (found.Count > 1)
            {
                return $"{found.Count} endpoints match '{asked}' - call again with one of these:\n"
                    + string.Join("\n", found.Take(ExplainCandidateCap).Select(static e => $"  {e.Fqn}"))
                    + (found.Count > ExplainCandidateCap ? $"\n  ...and {found.Count - ExplainCandidateCap} more." : string.Empty)
                    + $"\nFor every endpoint under it in one table: {route.TrimEnd('/')}/*";
            }

            return await ExplainEndpointAsync(found[0], cancellationToken).ConfigureAwait(false);
        }

        var resolved = await ResolveNameAsync(asked, cancellationToken).ConfigureAwait(false);
        var (matches, notFound) = resolved;
        if (notFound is not null)
        {
            return await PerOverloadAsync(resolved, 0, name => ExplainAsync(name, cancellationToken)).ConfigureAwait(false) ?? notFound;
        }

        var symbol = matches.FirstOrDefault(static m => m.FilePath is not null && m.Span is not null) ?? matches[0];
        var request = await RequestOfAsync(symbol, cancellationToken).ConfigureAwait(false);
        if (request is not null)
        {
            var senders = await SourcesOfAsync(request.Id, cancellationToken).ConfigureAwait(false);
            var endpoints = await EndpointsHandledByAsync(senders, cancellationToken).ConfigureAwait(false);
            if (endpoints.Count == 1)
            {
                return await ExplainEndpointAsync(endpoints[0], cancellationToken).ConfigureAwait(false);
            }

            var several = new StringBuilder();
            var source = new LineResolver();
            foreach (var endpoint in endpoints)
            {
                await AppendRegistrationAsync(several, endpoint, source, cancellationToken).ConfigureAwait(false);
            }

            await AppendRequestAsync(several, request, source, cancellationToken).ConfigureAwait(false);
            return several.ToString().TrimEnd();
        }

        if (IsTypeKind(symbol.Kind) && await EndpointsOfTypeAsync(symbol, cancellationToken).ConfigureAwait(false) is { Count: > 1 } served)
        {
            return await ExplainFeatureAsync(ShortName(symbol), served, cancellationToken).ConfigureAwait(false);
        }

        var handled = await EndpointsHandledByAsync([symbol], cancellationToken).ConfigureAwait(false);
        return handled.Count == 1
            ? await ExplainEndpointAsync(handled[0], cancellationToken).ConfigureAwait(false)
            : await ExplainMemberAsync(symbol, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SymbolNode>> EndpointsMatchingAsync(string route, string? verb, CancellationToken cancellationToken)
    {
        string query = RouteTemplate.Normalize(route);
        var constraints = RouteConstraints.Parse(route);
        var found = (await _store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false))
            .Where(e => verb is null || VerbOf(e).Equals(verb, StringComparison.OrdinalIgnoreCase))
            .Where(e => RouteTemplate.Matches(RouteTemplate.Normalize(e.Name), query, RouteConstraints.Parse(e.Name), constraints))
            .OrderBy(static e => e.Fqn, StringComparer.Ordinal)
            .ToList();
        // "/orders/open" is the endpoint written so and not "/orders/{id}", which is how ASP.NET routes it.
        var asWritten = found.Where(e => RouteTemplate.Normalize(e.Name) == query).ToList();
        if (asWritten.Count > 0)
        {
            return asWritten;
        }

        var sameShape = found.Where(e => !RouteTemplate.QueryHoleBindsLiteral(RouteTemplate.Normalize(e.Name), query)).ToList();
        return sameShape.Count > 0 ? sameShape : found;
    }

    private async Task<string> ExplainEndpointAsync(SymbolNode endpoint, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var source = new LineResolver();
        await AppendRegistrationAsync(builder, endpoint, source, cancellationToken).ConfigureAwait(false);

        var (entries, requests) = await EntriesAndRequestsAsync(endpoint, cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            // A thin method that only sends the request says little, but what it adds is easy to miss.
            AppendSource(builder, "Endpoint method", entry, source, requests.Count > 0 ? ExplainWrapperLines : ExplainSourceLines);
            if (requests.Count == 0)
            {
                var helpers = await AppendCalleesAsync(builder, entry, source, [entry.Id], cancellationToken).ConfigureAwait(false);
                await AppendRulesOfWrittenAsync(builder, [entry, .. helpers.All], source, cancellationToken).ConfigureAwait(false);
                await AppendStatusesAsync(builder, [entry, .. helpers.All], source, cancellationToken).ConfigureAwait(false);
                await AppendConstantsAsync(builder, [entry, .. helpers.Shown], source, cancellationToken).ConfigureAwait(false);
                await AppendSimilarAsync(builder, [entry], source, cancellationToken).ConfigureAwait(false);
                await AppendTestsAsync(builder, [entry.Id], cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var request in requests)
        {
            await AppendRequestAsync(builder, request, source, cancellationToken).ConfigureAwait(false);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>The methods behind an endpoint, and the requests with a handler they send on.</summary>
    private async Task<(IReadOnlyList<SymbolNode> Entries, IReadOnlyList<SymbolNode> Requests)> EntriesAndRequestsAsync(SymbolNode endpoint, CancellationToken cancellationToken)
    {
        var entries = await TargetsOfAsync(endpoint.Id, [RelationshipKind.HandledBy], cancellationToken).ConfigureAwait(false);
        var requests = new List<SymbolNode>();
        foreach (var entry in entries)
        {
            foreach (var used in await TargetsOfAsync(entry.Id, [RelationshipKind.Calls, RelationshipKind.References], cancellationToken).ConfigureAwait(false))
            {
                if (RequestKinds.Contains(used.Kind)
                    && requests.All(r => r.Id != used.Id)
                    && (await TypesBuiltOnAsync(used, cancellationToken).ConfigureAwait(false)).Handlers.Count > 0)
                {
                    requests.Add(used);
                }
            }
        }

        return (entries, requests);
    }

    private async Task<string> ExplainMemberAsync(SymbolNode symbol, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var source = new LineResolver();
        if (symbol.FilePath is null || symbol.Span is null || IsTypeKind(symbol.Kind))
        {
            builder.AppendLine(await GetSymbolSourceAsync(symbol.Fqn, 0, cancellationToken).ConfigureAwait(false));
            await AppendEntityAsync(builder, symbol, source, cancellationToken).ConfigureAwait(false);
            return builder.ToString().TrimEnd();
        }

        AppendSource(builder, symbol.Kind.ToString(), symbol, source, ExplainSourceLines);
        var shown = new HashSet<string>(StringComparer.Ordinal) { symbol.Id };
        var called = await AppendCalleesAsync(builder, symbol, source, shown, cancellationToken).ConfigureAwait(false);
        var helpers = called.Shown.ToList();
        var read = called.All.ToList();

        // An interface or abstract member says what, not how: go on to the code that runs.
        var implementations = IsFrontendKind(symbol.Kind) ? [] : await ProductionImplementationsOfAsync(symbol, cancellationToken).ConfigureAwait(false);
        foreach (var implementation in implementations.Take(ExplainImplementationCap))
        {
            AppendSource(builder, "Implementation", implementation, source, ExplainSourceLines);
            shown.Add(implementation.Id);
            called = await AppendCalleesAsync(builder, implementation, source, shown, cancellationToken).ConfigureAwait(false);
            helpers.AddRange(called.Shown);
            read.AddRange([implementation, .. called.All]);
        }

        if (implementations.Count > ExplainImplementationCap)
        {
            builder.AppendLine($"...and {implementations.Count - ExplainImplementationCap} more implementation(s): find_implementations lists them.");
        }

        if (IsFrontendKind(symbol.Kind))
        {
            builder.AppendLine("Where it is used:");
            await AppendUsersOfAsync(builder, symbol, "  ", source, await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await AppendSimilarAsync(builder, [symbol], source, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await AppendWritersAsync(builder, symbol, source, cancellationToken).ConfigureAwait(false);
            if (symbol.Kind == NodeKind.Method)
            {
                await AppendRulesOfWrittenAsync(builder, [symbol, .. read], source, cancellationToken).ConfigureAwait(false);
                await AppendStatusesAsync(builder, [symbol, .. read], source, cancellationToken, withSteps: false).ConfigureAwait(false);
            }

            await AppendConstantsAsync(builder, [symbol, .. implementations.Take(ExplainImplementationCap), .. helpers], source, cancellationToken).ConfigureAwait(false);
            await AppendSimilarAsync(builder, [symbol, .. implementations.Take(ExplainImplementationCap)], source, cancellationToken).ConfigureAwait(false);
            await AppendTestsAsync(builder, [symbol.Id], cancellationToken).ConfigureAwait(false);
        }

        return builder.ToString().TrimEnd();
    }

    private async Task AppendRegistrationAsync(StringBuilder builder, SymbolNode endpoint, LineResolver source, CancellationToken cancellationToken)
    {
        string code = endpoint.FilePath is { } file ? source.TextOf(file, endpoint.Span?.Start ?? 0) : string.Empty;
        builder.AppendLine($"{endpoint.Fqn}{LocationSuffix(endpoint, source)}{(code.Length > 0 ? CodeSeparator + code : string.Empty)}");
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var calls = await _store.GetEdgesAsync(endpoint.Id, EdgeDirection.Incoming, RelationshipKind.CallsEndpoint, cancellationToken).ConfigureAwait(false);
        var callers = (await _store.GetNodesByIdsAsync(calls.Select(static c => c.SourceId), cancellationToken).ConfigureAwait(false))
            .Where(c => !isTest(c)).OrderBy(static c => c.Fqn, StringComparer.Ordinal).ToList();
        var inferred = await InferredLinkMarkersAsync(callers, cancellationToken).ConfigureAwait(false);
        if (callers.Count == 0)
        {
            builder.AppendLine("Frontend calls: none found (not proof that there is none: a URL built at run time is not linked).");
            return;
        }

        var frontend = (await _store.GetNodesByKindAsync(NodeKind.FrontendHook, cancellationToken).ConfigureAwait(false))
            .Concat(await _store.GetNodesByKindAsync(NodeKind.FrontendComponent, cancellationToken).ConfigureAwait(false))
            .ToLookup(static n => n.Fqn.Split('#')[0], StringComparer.Ordinal);
        builder.AppendLine($"Frontend calls ({callers.Count}){await FrontendFolderAsync(cancellationToken).ConfigureAwait(false)}:");
        foreach (var caller in callers.Take(ExplainListCap))
        {
            builder.AppendLine($"  {CallSiteRow(caller, inferred.GetValueOrDefault(caller.Id), source)}");
            await AppendWayToPagesAsync(builder, caller, frontend, source, isTest, callers.Count <= ExplainCallersWithCode, cancellationToken).ConfigureAwait(false);
        }

        AppendMore(builder, callers.Count, ExplainListCap);
    }

    private async Task AppendRequestAsync(StringBuilder builder, SymbolNode request, LineResolver source, CancellationToken cancellationToken)
    {
        AppendSource(builder, "Request", request, source, ExplainSourceLines);
        var built = await TypesBuiltOnAsync(request, cancellationToken).ConfigureAwait(false);
        foreach (var validator in built.Validators)
        {
            AppendSource(builder, "Validator", validator, source, ExplainSourceLines);
        }

        if (built.Validators.Count == 0)
        {
            builder.AppendLine($"Validator: no FluentValidation validator for {request.Name} in this solution.");
        }

        var handles = await HandleMethodsOfAsync(request, cancellationToken).ConfigureAwait(false);
        var shown = new HashSet<string>(handles.Select(static h => h.Id), StringComparer.Ordinal);
        var helpers = new List<SymbolNode>();
        var read = new List<SymbolNode>(handles);
        var work = new List<SymbolNode>(handles);
        foreach (var handle in handles)
        {
            AppendSource(builder, "Handler", handle, source, ExplainSourceLines);
            var called = await AppendCalleesAsync(builder, handle, source, shown, cancellationToken).ConfigureAwait(false);
            helpers.AddRange(called.Shown);
            read.AddRange(called.All);

            // "Handle" that only wraps the method with the work in it: that one is what others are like.
            work.AddRange(called.Long.Where(l => OwnerOf(l) == OwnerOf(handle)));
        }

        await AppendRulesOfWrittenAsync(builder, read, source, cancellationToken).ConfigureAwait(false);
        await AppendStatusesAsync(builder, read, source, cancellationToken).ConfigureAwait(false);
        await AppendConstantsAsync(builder, [request, .. built.Validators, .. handles, .. helpers], source, cancellationToken).ConfigureAwait(false);
        if (await PipelineLineAsync(source, cancellationToken).ConfigureAwait(false) is { Length: > 0 } pipeline)
        {
            builder.AppendLine(pipeline);
        }

        await AppendSimilarAsync(builder, work, source, cancellationToken).ConfigureAwait(false);
        await AppendTestsAsync(builder, [request.Id, .. handles.Select(static h => h.Id)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The method that runs for a request, of each of its handlers.</summary>
    private async Task<IReadOnlyList<SymbolNode>> HandleMethodsOfAsync(SymbolNode request, CancellationToken cancellationToken)
    {
        var handles = new List<SymbolNode>();
        foreach (var handler in (await TypesBuiltOnAsync(request, cancellationToken).ConfigureAwait(false)).Handlers)
        {
            handles.Add((await MembersOfAsync(handler.Id, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(m => m.Kind == NodeKind.Method && string.Equals(m.Name, "Handle", StringComparison.Ordinal)
                    && m.Fqn.Contains($"({request.Fqn}", StringComparison.Ordinal)) ?? handler);
        }

        return handles;
    }

    /// <summary>
    /// The declaration of each constant the code above names: a permission, a folder, a message key. The
    /// name alone does not say the value, and it is one line. <paramref name="onlyIn"/>: the code that was
    /// shown, when that is less than the whole members.
    /// </summary>
    private async Task AppendConstantsAsync(StringBuilder builder, IReadOnlyList<SymbolNode> users, LineResolver source, CancellationToken cancellationToken, string? onlyIn = null)
    {
        var fields = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (var user in users)
        {
            var members = IsTypeKind(user.Kind) ? await MembersOfAsync(user.Id, cancellationToken).ConfigureAwait(false) : [];
            foreach (string id in members.Select(static m => m.Id).Append(user.Id))
            {
                foreach (var field in (await TargetsOfAsync(id, [RelationshipKind.References], cancellationToken).ConfigureAwait(false)).Where(static n => n.Kind == NodeKind.Field && n.FilePath is not null))
                {
                    fields[field.Id] = field;
                }
            }
        }

        var rows = fields.Values
            .Where(f => onlyIn is null || onlyIn.Contains(ShortName(f), StringComparison.Ordinal)
                || Regex.IsMatch(onlyIn, $@"(?<![.\w]){Regex.Escape(f.Name)}\b", RegexOptions.CultureInvariant))
            .Select(f => (Field: f, Code: source.DeclarationOf(f.FilePath!, f.Span?.Start ?? 0)))
            .Where(static f => f.Code.Contains("const ", StringComparison.Ordinal) || f.Code.Contains("static readonly ", StringComparison.Ordinal))
            .OrderBy(static f => f.Field.Fqn, StringComparer.Ordinal).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        builder.AppendLine($"{ConstantsHeading}{rows.Count}):");
        // Keys and statuses come by the dozen from one class: its file is named once.
        foreach (var file in rows.Take(ExplainListCap).GroupBy(static r => r.Field.FilePath))
        {
            if (file.Skip(1).Any())
            {
                builder.AppendLine($"  {file.Key}:");
                foreach (var (field, code) in file)
                {
                    builder.AppendLine($"    {source.LineOf(field.FilePath!, field.Span?.Start ?? 0)} {ShortName(field)}{CodeSeparator}{ValueOf(field, code)}");
                }
            }
            else
            {
                var (field, code) = file.First();
                builder.AppendLine($"  {ShortName(field)}{LocationSuffix(field, source)}{CodeSeparator}{code}");
            }
        }

        AppendMore(builder, rows.Count, ExplainListCap);
    }

    /// <summary>`"risk.edit"` of `public const string Edit = "risk.edit";`: the row names the field already.</summary>
    private static string ValueOf(SymbolNode field, string code)
    {
        int at = code.IndexOf($" {field.Name} = ", StringComparison.Ordinal);
        return at < 0 ? code : code[(at + field.Name.Length + 4)..].TrimEnd(';');
    }

    /// <summary>One line of code in an answer: its number, at the beginning of the row.</summary>
    [GeneratedRegex(@"^\d+ \| ")]
    private static partial Regex SourceLine();

    /// <summary>The declaration with its attributes, without documentation comments and shared indentation.</summary>
    private static void AppendSource(StringBuilder builder, string title, SymbolNode node, LineResolver source, int maxLines)
    {
        var (first, last, kept) = SourceLinesOf(node, source);
        if (kept.Count == 0)
        {
            builder.AppendLine($"{title} {ShortName(node)}{LocationSuffix(node, source)}");
            return;
        }

        builder.AppendLine($"{title} {ShortName(node)} — {node.FilePath}:{first}");
        int indent = kept.Min(static l => l.Text.Length - l.Text.TrimStart().Length);
        foreach (var (number, text) in kept.Take(maxLines))
        {
            builder.AppendLine($"{number.ToString(CultureInfo.InvariantCulture)}{CodeSeparator}{text[indent..]}");
        }

        if (kept.Count > maxLines)
        {
            builder.AppendLine($"... goes on to line {last}.");
        }
    }

    /// <summary>What implements a member when the application runs; the fakes of the tests do not say how it works.</summary>
    private async Task<IReadOnlyList<SymbolNode>> ProductionImplementationsOfAsync(SymbolNode member, CancellationToken cancellationToken)
    {
        var all = await ImplementationsOfAsync(member, cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
        {
            return all;
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(i => !isTest(i)).OrderBy(static i => i.Fqn, StringComparer.Ordinal)];
    }

    private async Task AppendTestsAsync(StringBuilder builder, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var tests = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            foreach (var user in (await SourcesOfAsync(id, cancellationToken).ConfigureAwait(false)).Where(isTest))
            {
                tests.Add(ShortName(user));
            }
        }

        builder.AppendLine(tests.Count == 0
            ? "Tests that use it directly: none."
            : $"Tests that use it directly ({tests.Count}): {ShortList([.. tests], TestRowCap)}");
    }

    /// <summary>The request a symbol stands for: itself when something handles it, or what the handler it names handles.</summary>
    private async Task<SymbolNode?> RequestOfAsync(SymbolNode symbol, CancellationToken cancellationToken)
    {
        string? typeId = symbol.Kind == NodeKind.Method && string.Equals(symbol.Name, "Handle", StringComparison.Ordinal)
            ? (await ContainersOfAsync([symbol.Id], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(symbol.Id)
            : RequestKinds.Contains(symbol.Kind) ? symbol.Id : null;
        if (typeId is null)
        {
            return null;
        }

        foreach (var externalBase in await _store.GetExternalBasesAsync(typeId, cancellationToken).ConfigureAwait(false))
        {
            string written = externalBase.ConstructedFqn ?? externalBase.BaseFqn;
            string? requestFqn = FirstTypeArgumentOfHandler(written)
                ?? (written.StartsWith(ValidatorBase, StringComparison.Ordinal) ? written[ValidatorBase.Length..^1] : null);
            if (requestFqn is not null)
            {
                return (await _store.GetNodesByIdsAsync(RequestKinds.Select(kind => SymbolNode.CreateId(kind, requestFqn)), cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            }
        }

        return symbol.Kind != NodeKind.Method && (await TypesBuiltOnAsync(symbol, cancellationToken).ConfigureAwait(false)).Handlers.Count > 0 ? symbol : null;
    }

    /// <summary>The handlers and validators whose base names the request type: <c>IRequestHandler&lt;TRequest, …&gt;</c>, <c>AbstractValidator&lt;TRequest&gt;</c>.</summary>
    private async Task<(IReadOnlyList<SymbolNode> Handlers, IReadOnlyList<SymbolNode> Validators)> TypesBuiltOnAsync(SymbolNode request, CancellationToken cancellationToken)
    {
        if (_builtOn.TryGetValue(request.Id, out var known))
        {
            return known;
        }

        // Whoever handles or validates a request refers to it, in the base list or in a member.
        var users = await SourcesOfAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var containers = await ContainersOfAsync(users.Where(static u => !IsTypeKind(u.Kind)).Select(static u => u.Id), cancellationToken).ConfigureAwait(false);
        var typeIds = users.Where(static u => IsTypeKind(u.Kind)).Select(static u => u.Id).Concat(containers.Values).Distinct(StringComparer.Ordinal).ToList();
        var handlers = new HashSet<string>(StringComparer.Ordinal);
        var validators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var externalBase in await _store.GetExternalBasesAsync(typeIds, cancellationToken).ConfigureAwait(false))
        {
            string written = externalBase.ConstructedFqn ?? externalBase.BaseFqn;
            if (string.Equals(FirstTypeArgumentOfHandler(written), request.Fqn, StringComparison.Ordinal))
            {
                handlers.Add(externalBase.TypeId);
            }
            else if (string.Equals(written, $"{ValidatorBase}{request.Fqn}>", StringComparison.Ordinal))
            {
                validators.Add(externalBase.TypeId);
            }
        }

        return _builtOn[request.Id] = (await _store.GetNodesByIdsAsync(handlers, cancellationToken).ConfigureAwait(false),
            await _store.GetNodesByIdsAsync(validators, cancellationToken).ConfigureAwait(false));
    }

    // One object answers one call, and the parts of an answer ask for the same neighbours again and again.
    private readonly Dictionary<string, (IReadOnlyList<SymbolNode> Handlers, IReadOnlyList<SymbolNode> Validators)> _builtOn = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Id, string Kinds), IReadOnlyList<SymbolNode>> _targets = [];

    private async Task<IReadOnlyList<SymbolNode>> EndpointsHandledByAsync(IReadOnlyCollection<SymbolNode> members, CancellationToken cancellationToken)
    {
        var edges = await _store.GetEdgesAsync(members.Select(static m => m.Id).ToList(), EdgeDirection.Incoming, RelationshipKind.HandledBy, cancellationToken).ConfigureAwait(false);
        return [.. (await _store.GetNodesByIdsAsync(edges.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false)).OrderBy(static e => e.Fqn, StringComparer.Ordinal)];
    }

    /// <summary>What calls or refers to a symbol.</summary>
    private async Task<IReadOnlyList<SymbolNode>> SourcesOfAsync(string id, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in new[] { RelationshipKind.Calls, RelationshipKind.References })
        {
            ids.UnionWith((await _store.GetEdgesAsync(id, EdgeDirection.Incoming, kind, cancellationToken).ConfigureAwait(false)).Select(static e => e.SourceId));
        }

        return await _store.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SymbolNode>> TargetsOfAsync(string id, RelationshipKind[] kinds, CancellationToken cancellationToken)
    {
        var asked = (id, string.Join(',', kinds));
        if (_targets.TryGetValue(asked, out var known))
        {
            return known;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            ids.UnionWith((await _store.GetEdgesAsync(id, EdgeDirection.Outgoing, kind, cancellationToken).ConfigureAwait(false)).Select(static e => e.TargetId));
        }

        return _targets[asked] = await _store.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false);
    }
}
