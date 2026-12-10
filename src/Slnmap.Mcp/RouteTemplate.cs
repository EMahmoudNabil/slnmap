using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Routing;

namespace Slnmap.Mcp;

/// <summary>
/// Query-time route-template normalization and matching — never node identity (endpoints store the
/// template as authored; see the endpoint-nodes design §2.2). The rules are the framework's own
/// semantics, salvaged from the old prototype's PathSkeleton golden suite: ASP.NET matches routes
/// case-insensitively, and a <c>{param}</c> or <c>{param:constraint}</c> hole binds a single
/// concrete segment — one its inline constraints accept, when the caller passes the template's
/// <see cref="RouteConstraints"/> (<c>{orderId:int}</c> never binds <c>status-options</c>). An
/// optional segment (<c>{id?}</c>, <c>{page=1}</c>) may be absent, and a catch-all
/// (<c>{*path}</c>) binds the rest of the path — zero or more segments.
/// </summary>
internal static partial class RouteTemplate
{
    /// <summary>The skeleton token of a parameter that binds exactly one segment — and of every parameter inside a mixed segment (<c>{fileId}.pdf</c>).</summary>
    internal const string ParameterToken = "{x}";

    /// <summary>The skeleton token of a whole-segment parameter whose segment may be absent: optional (<c>{id?}</c>, <c>{id:int?}</c>) or with a default value (<c>{page=1}</c>).</summary>
    internal const string OptionalToken = "{x?}";

    /// <summary>
    /// The skeleton token of a catch-all (<c>{*path}</c>, <c>{**path}</c>) as the template's last
    /// segment: it binds the rest of the path, zero or more segments. ASP.NET refuses a catch-all
    /// anywhere else, so one elsewhere is an ordinary <see cref="ParameterToken"/>.
    /// </summary>
    internal const string CatchAllToken = "{*x}";

    /// <summary>Stands in for one route parameter while a template is split into segments; no template contains it.</summary>
    private const char ParameterSentinel = '\u0001';

    private static readonly string SentinelText = ParameterSentinel.ToString();

    /// <summary>Anchor-only check: does <c>route</c> START with a <c>scheme://</c> prefix at all?
    /// Deliberately narrower than "contains '://' anywhere" — a perfectly ordinary relative call
    /// site can carry an embedded absolute URL inside its OWN query string (e.g.
    /// <c>/redirect?to=http://evil.com</c>); that must normalize exactly as it always has, not get
    /// diverted into absolute-URL handling. Only a string that itself BEGINS with a scheme is a
    /// candidate at all.</summary>
    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*://")]
    private static partial Regex AbsoluteUrlPrefix();

    /// <summary>The full split: scheme + non-empty host (stops at the first <c>/</c>, <c>?</c>, or
    /// <c>#</c>) + everything after. A route whose host would be empty (<c>https:///foo</c>) does
    /// NOT match this — see <see cref="TrySplitAbsoluteUrl"/>.</summary>
    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*://(?<host>[^/?#]+)(?<rest>[/?#].*)?$")]
    private static partial Regex AbsoluteUrl();

    /// <summary>
    /// Outcome of <see cref="TrySplitAbsoluteUrl"/>: whether <c>route</c> is an ordinary relative
    /// path/template (the overwhelming majority — including every backend <see
    /// cref="Slnmap.Core.Graph.NodeKind.Endpoint"/> template, which is never absolute), a
    /// cleanly-split absolute URL, or one that LOOKS like an attempted absolute URL (starts with
    /// <c>scheme://</c>) but whose host could not be cleanly isolated (e.g. an empty host).
    /// </summary>
    public enum AbsoluteUrlSplitResult
    {
        NotAbsolute,
        Clean,
        Ambiguous,
    }

    /// <summary>
    /// Splits a resolved frontend call-site template into its host (when it is a well-formed
    /// absolute URL — the real-world `API_ROOT = 'https://host/api'` shape, v0.13.0) and the
    /// path-and-rest remainder that skeleton-matching should actually operate on. Never guesses:
    /// an ordinary relative path is untouched (<see cref="AbsoluteUrlSplitResult.NotAbsolute"/>,
    /// <paramref name="pathAndRest"/> echoes <paramref name="route"/> verbatim), and a string that
    /// only LOOKS absolute (starts with <c>scheme://</c>) but has an empty or otherwise
    /// unparseable host is reported as <see cref="AbsoluteUrlSplitResult.Ambiguous"/> rather than
    /// silently guessed at either way — <paramref name="host"/> is null and <paramref
    /// name="pathAndRest"/> echoes the original string in that case too, so a caller that ignores
    /// the return value still gets the previous (pre-this-feature) behavior, not a crash or blank.
    /// </summary>
    public static AbsoluteUrlSplitResult TrySplitAbsoluteUrl(string? route, out string? host, out string pathAndRest)
    {
        host = null;
        pathAndRest = route ?? string.Empty;
        if (string.IsNullOrEmpty(route) || !AbsoluteUrlPrefix().IsMatch(route))
        {
            return AbsoluteUrlSplitResult.NotAbsolute;
        }

        var match = AbsoluteUrl().Match(route);
        if (!match.Success || match.Groups["host"].Value.Contains("://", StringComparison.Ordinal))
        {
            // Starts with a scheme-shaped prefix but the host segment is empty (`https:///foo`)
            // or itself contains another `://` (a pathologically-nested case the permissive
            // `[^/?#]+` host class would otherwise silently swallow) — a genuine "looks like a
            // URL but isn't cleanly one" case, not a guess either way.
            return AbsoluteUrlSplitResult.Ambiguous;
        }

        host = match.Groups["host"].Value;
        pathAndRest = match.Groups["rest"].Success ? match.Groups["rest"].Value : string.Empty;
        return AbsoluteUrlSplitResult.Clean;
    }

    /// <summary>
    /// Normalizes a route or template to its comparable skeleton: a leading <c>scheme://host</c>
    /// stripped first when cleanly separable (v0.13.0 — see <see cref="TrySplitAbsoluteUrl"/>;
    /// callers that need the host itself, e.g. <see cref="CrossStackLinker"/>, call that directly
    /// — this method's contract stays "string in, comparable skeleton string out"), then the query
    /// string and hash fragment stripped — a <c>?</c> or <c>#</c> outside every <c>{...}</c>
    /// parameter, so <c>{id?}</c> and <c>{code:regex(^#\d+$)}</c> stay whole — case-folded, every
    /// parameter collapsed to a token, duplicate slashes collapsed, leading/trailing slashes
    /// trimmed. The root route normalizes to "". Parameters are delimited the way ASP.NET Core's
    /// route parser delimits them: <c>{{</c>/<c>}}</c> inside one are escaped braces
    /// (<c>{code:regex(^\d{{3}}$)}</c>), and a <c>/</c> inside one never splits a segment.
    /// A whole-segment parameter becomes <see cref="ParameterToken"/>, <see cref="OptionalToken"/>
    /// (optional or defaulted — the segment may be absent) or, as the last segment,
    /// <see cref="CatchAllToken"/>; a parameter inside a mixed segment is always
    /// <see cref="ParameterToken"/>. The skeleton drops every constraint;
    /// <see cref="RouteConstraints.Parse"/> reads them from the same template, aligned with this
    /// skeleton's segments (<see cref="WholeSegmentParameters"/>).
    /// </summary>
    public static string Normalize(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return string.Empty;
        }

        var parameters = new List<string>();
        string[] segments = PathSegments(route, parameters);
        var skeleton = new StringBuilder(route.Length);
        int next = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                skeleton.Append('/');
            }

            string segment = segments[i];
            if (segment is [ParameterSentinel])
            {
                skeleton.Append(TokenFor(parameters[next++], isLastSegment: i == segments.Length - 1));
                continue;
            }

            next += segment.AsSpan().Count(ParameterSentinel);
            skeleton.Append(segment.ToLowerInvariant().Replace(ParameterSentinel.ToString(), ParameterToken, StringComparison.Ordinal));
        }

        return skeleton.ToString();
    }

    private static string TokenFor(string parameter, bool isLastSegment) => RouteConstraints.KindOf(parameter) switch
    {
        RouteParameterKind.Optional => OptionalToken,
        RouteParameterKind.CatchAll when isLastSegment => CatchAllToken,
        _ => ParameterToken,
    };

    /// <summary>
    /// The text (case kept, braces removed) of every parameter that is a WHOLE segment of
    /// <paramref name="template"/> — <c>orderId:int</c> for <c>/api/orders/{orderId:int}</c> —
    /// keyed by that segment's index in <see cref="Normalize"/>'s skeleton. Same stripping, same
    /// parameter boundaries and same slash collapsing as Normalize, so an index here is an index
    /// there. A segment that mixes a parameter with literal text (<c>{fileId}.pdf</c>) is left
    /// out: <see cref="ComplexSegments"/> reads those, parameters and literals together. Case is
    /// kept because a regex constraint's meaning depends on it (<c>\D</c> is not <c>\d</c>).
    /// </summary>
    internal static IReadOnlyDictionary<int, string> WholeSegmentParameters(string template)
    {
        var wholeSegment = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return wholeSegment;
        }

        // Counting sentinels keeps the parameter list in step across mixed segments such as "{a}-{b}".
        var parameters = new List<string>();
        string[] segments = PathSegments(template, parameters);
        int next = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] is [ParameterSentinel])
            {
                wholeSegment[i] = parameters[next];
            }

            next += segments[i].AsSpan().Count(ParameterSentinel);
        }

        return wholeSegment;
    }

    /// <summary>
    /// Every complex segment of <paramref name="template"/> — one that mixes parameters with
    /// literal text (<c>{name}.{ext}</c>, <c>v{version}</c>) — keyed by its <see cref="Normalize"/>
    /// skeleton index, as its parts in order: a literal's text (escaped braces unescaped,
    /// lower-cased like the skeleton) or a parameter's text (braces removed, case kept).
    /// </summary>
    internal static IReadOnlyDictionary<int, IReadOnlyList<(string Text, bool IsParameter)>> ComplexSegments(string template)
    {
        var complex = new Dictionary<int, IReadOnlyList<(string Text, bool IsParameter)>>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return complex;
        }

        var parameters = new List<string>();
        string[] segments = PathSegments(template, parameters);
        int next = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            int count = segment.AsSpan().Count(ParameterSentinel);
            if (count > 0 && segment is not [ParameterSentinel])
            {
                var parts = new List<(string Text, bool IsParameter)>();
                int start = 0;
                int parameter = next;
                for (int c = 0; c <= segment.Length; c++)
                {
                    if (c < segment.Length && segment[c] != ParameterSentinel)
                    {
                        continue;
                    }

                    if (c > start)
                    {
                        string literal = segment[start..c]
                            .Replace("{{", "{", StringComparison.Ordinal)
                            .Replace("}}", "}", StringComparison.Ordinal)
                            .ToLowerInvariant();
                        parts.Add((literal, false));
                    }

                    if (c < segment.Length)
                    {
                        parts.Add((parameters[parameter++], true));
                    }

                    start = c + 1;
                }

                complex[i] = parts;
            }

            next += count;
        }

        return complex;
    }

    /// <summary>
    /// The path of <paramref name="route"/> — a cleanly separable <c>scheme://host</c> dropped,
    /// and everything from a query string or hash fragment on — split into segments (duplicate
    /// slashes collapsed, leading/trailing ones trimmed), each route parameter replaced by
    /// <see cref="ParameterSentinel"/> and its text (braces removed, case kept) appended to
    /// <paramref name="parameters"/> in order. Shared by <see cref="Normalize"/> and
    /// <see cref="WholeSegmentParameters"/>, so their segment indexes agree. A <c>?</c> or
    /// <c>#</c> ends the path only outside a parameter: inside one it is part of the parameter
    /// (an optional marker, a regex), while in the path itself it can only start a call site's
    /// query string or fragment — ASP.NET refuses a <c>?</c> in a template's literal text.
    /// </summary>
    private static string[] PathSegments(string route, List<string> parameters)
    {
        if (TrySplitAbsoluteUrl(route, out _, out string pathOnly) == AbsoluteUrlSplitResult.Clean)
        {
            route = pathOnly;
        }

        // The scan itself is shared with the analyzer (RouteTemplateText), so the segment indexes
        // it records for [controller]/[action] tokens are the indexes of this skeleton.
        return RouteTemplateText.PathSegments(route, parameter =>
        {
            parameters.Add(parameter);
            return SentinelText;
        });
    }

    /// <summary>
    /// True when the normalized skeletons describe the same route: the segments pair up by
    /// position, and each pair is equal or either side is a hole (a hole matches a hole or a
    /// concrete segment — so a query may use a concrete value where the template has a parameter,
    /// and vice versa). The segment counts must agree, except where the template says otherwise,
    /// as ASP.NET does: a trailing run of optional segments (<see cref="OptionalToken"/>) may be
    /// absent from the query, and a last-segment catch-all (<see cref="CatchAllToken"/>) binds
    /// every query segment from its position on — zero or more (<c>/api/files/{*path}</c>
    /// matches <c>/api/files</c>, <c>/api/files/a</c> and <c>/api/files/a/b/c</c>). A hole in the
    /// QUERY is always one segment (a call site's <c>{*}</c> is one unknown value).
    ///
    /// v0.12.1 fix (a real, field-trial-found false-ambiguity bug, cross-stack-linker-v0121-fix
    /// report): a hole absorbing the OTHER side's literal is only trustworthy when it happens in
    /// ONE direction for the whole comparison. Two segments each independently excusing a
    /// mismatch — template's hole absorbing the query's literal at one position, AND the query's
    /// hole absorbing the template's literal at a different position — means neither side's fixed
    /// segments actually line up with anything on the other side; the only "overlap" is a
    /// coincidence of two unrelated literals happening to both be strings. A frontend call site's
    /// hole matching several sibling endpoints that all share ITS OWN fixed segments (real
    /// fan-out — e.g. OrderQueue's `{*}/{*}/reminder` against three `pickups|carts|
    /// refunds/{taskId}/reminder` endpoints, where only the call site's holes ever do any
    /// absorbing) is unaffected: that is a single, consistent direction. So is the reverse — a
    /// literal call site matching several parameterized endpoint siblings (route precedence's own
    /// "row 4" shape) — the template's holes absorb the query's literals, one direction only.
    /// Criss-crossed, both-direction absorption is specifically the shape that lets two
    /// completely unrelated literal-anchored routes (e.g. `/Sellers/{*}/profile` and
    /// `/Sellers/fraud-summary/{analysisId}`) coincidentally skeleton-match — rejected here.
    /// </summary>
    public static bool Matches(string normalizedTemplate, string normalizedQuery) =>
        Matches(normalizedTemplate, normalizedQuery, constraints: null);

    /// <summary>
    /// <see cref="Matches(string, string)"/>, plus route constraints: where the template's hole
    /// absorbs one of the query's literal segments, that literal must also satisfy the inline
    /// constraints <paramref name="constraints"/> holds for that segment (the template's own
    /// <see cref="RouteConstraints.Parse"/>) — <c>{orderId:int}</c> never binds
    /// <c>status-options</c>, so ASP.NET would never route that path there. A hole in the query,
    /// an unknown or custom constraint, and a null <paramref name="constraints"/> all keep the
    /// skeleton-only answer. An optional parameter's constraints apply when its segment is
    /// present; a catch-all's are never checked (its value spans segments). A complex template
    /// segment (<c>{name}.{ext}</c>, <c>v{version}</c>) binds a concrete query segment when
    /// <see cref="RouteConstraints.ComplexSegmentAccepts"/> says ASP.NET would bind it; without
    /// <paramref name="constraints"/>, or for a shape that is not modelled, it matches only an
    /// identical segment or a hole, as before.
    /// </summary>
    public static bool Matches(string normalizedTemplate, string normalizedQuery, RouteConstraints? constraints) =>
        Matches(normalizedTemplate, normalizedQuery, constraints, queryConstraints: null);

    /// <summary>
    /// <see cref="Matches(string, string, RouteConstraints?)"/>, plus the QUERY's own constraints —
    /// find_endpoint given a template (<c>/api/assignments/{assignmentId:int}</c>): where the
    /// query's hole would bind one of the template's literal segments, that literal must satisfy
    /// the inline constraints <paramref name="queryConstraints"/> (the query's
    /// <see cref="RouteConstraints.Parse"/>) holds for that segment, so <c>{assignmentId:int}</c>
    /// never matches <c>user-options</c> but still matches <c>42</c>. The same conservative rules
    /// apply as on the template side: an unknown or custom constraint, a catch-all, and a
    /// non-literal value accept. A hole against a hole is not checked.
    /// </summary>
    public static bool Matches(string normalizedTemplate, string normalizedQuery, RouteConstraints? constraints, RouteConstraints? queryConstraints)
    {
        if (normalizedTemplate == normalizedQuery)
        {
            return true;
        }

        // v0.14.2: the linker compares every call site with every endpoint, and most pairs
        // differ in segment count, so reject those before allocating the split arrays.
        if (!SegmentCountFits(normalizedTemplate, normalizedQuery))
        {
            return false;
        }

        string[] templateSegments = normalizedTemplate.Split('/');
        string[] querySegments = normalizedQuery.Split('/');

        // Paired by position: every template segment before a catch-all; a trailing optional
        // segment the query leaves out has no pair.
        bool catchAll = EndsWithCatchAll(normalizedTemplate);
        int paired = Math.Min(querySegments.Length, catchAll ? templateSegments.Length - 1 : templateSegments.Length);

        bool templateHoleAbsorbedQueryLiteral = false;
        bool queryHoleAbsorbedTemplateLiteral = false;

        for (int i = 0; i < paired; i++)
        {
            if (templateSegments[i] == querySegments[i])
            {
                continue;
            }

            bool templateIsHole = IsHole(templateSegments[i]);
            bool queryIsHole = IsHole(querySegments[i]);
            if (templateIsHole && queryIsHole)
            {
                // {x} against {x?}: a hole matches a hole, whatever the kind.
                continue;
            }

            if (!templateIsHole && !queryIsHole)
            {
                // A complex template segment ({name}.{ext}, v{version}) binds the query's
                // concrete segment when ASP.NET's own complex-segment matching would.
                if (constraints is not null && constraints.ComplexSegmentAccepts(i, querySegments[i]))
                {
                    templateHoleAbsorbedQueryLiteral = true;
                    continue;
                }

                // Two different literal segments — never bind to each other, no matter what
                // happens elsewhere in the route.
                return false;
            }

            if (templateIsHole)
            {
                // The query's literal here is the value ASP.NET would bind to this parameter.
                if (constraints is not null && !constraints.Accepts(i, querySegments[i]))
                {
                    return false;
                }

                templateHoleAbsorbedQueryLiteral = true;
            }

            if (queryIsHole)
            {
                // The template's literal here is the value the query's parameter would bind.
                if (queryConstraints is not null && !queryConstraints.Accepts(i, templateSegments[i]))
                {
                    return false;
                }

                queryHoleAbsorbedTemplateLiteral = true;
            }
        }

        // The catch-all binds the rest of the query; a literal among it is a value it absorbed.
        for (int i = paired; catchAll && i < querySegments.Length; i++)
        {
            if (!IsHole(querySegments[i]))
            {
                templateHoleAbsorbedQueryLiteral = true;
            }
        }

        return !(templateHoleAbsorbedQueryLiteral && queryHoleAbsorbedTemplateLiteral);
    }

    /// <summary>
    /// v0.14.0 (B4): <see cref="Matches"/>, except that at each segment index in
    /// <paramref name="tokenSegments"/> — the template segments substituted from a
    /// [controller]/[action]/[area] token — both sides are compared with <c>-</c> and <c>_</c>
    /// removed. That is the shape a <c>RouteTokenTransformerConvention</c> (e.g. a kebab-case
    /// slugifier) produces from a C# identifier, which never contains either character. Literal
    /// segments are never tolerated: the transformer does not touch them, so a hyphen there is a
    /// real difference. Callers must only use this when such a convention is registered, and must
    /// mark any match made through it. <paramref name="constraints"/> applies exactly as in
    /// <see cref="Matches(string, string, RouteConstraints?)"/> (token segments are literals, never
    /// parameters, so the two never meet at one index).
    /// </summary>
    public static bool MatchesWithTokenTolerance(
        string normalizedTemplate,
        string normalizedQuery,
        IReadOnlySet<int> tokenSegments,
        RouteConstraints? constraints = null,
        RouteConstraints? queryConstraints = null)
    {
        if (tokenSegments.Count == 0)
        {
            return Matches(normalizedTemplate, normalizedQuery, constraints, queryConstraints);
        }

        if (!SegmentCountFits(normalizedTemplate, normalizedQuery))
        {
            return false;
        }

        // Token segments are literals, so they come before any optional or catch-all segment and
        // pair up by position on both sides.
        string[] templateSegments = normalizedTemplate.Split('/');
        string[] querySegments = normalizedQuery.Split('/');
        foreach (int i in tokenSegments)
        {
            if (i < 0 || i >= templateSegments.Length || i >= querySegments.Length || IsHole(querySegments[i]))
            {
                continue;
            }

            templateSegments[i] = StripSeparators(templateSegments[i]);
            querySegments[i] = StripSeparators(querySegments[i]);
        }

        return Matches(string.Join('/', templateSegments), string.Join('/', querySegments), constraints, queryConstraints);
    }

    /// <summary>
    /// For find_endpoint given a template: whether, in a pair that <see cref="Matches(string, string)"/>
    /// accepts, a hole in <paramref name="normalizedQuery"/> is paired with a LITERAL segment of
    /// <paramref name="normalizedTemplate"/> — <c>/api/assignments/user-options</c> for the query
    /// <c>/api/assignments/{id}</c>. Such a candidate is a literal sibling of the route the query
    /// names, not that route: ASP.NET's precedence sends the literal path to the literal route.
    /// A template segment holding a parameter (whole, optional, catch-all, or inside a complex
    /// segment such as <c>v{version}</c>) is not a literal; neither is a position a catch-all binds.
    /// </summary>
    internal static bool QueryHoleBindsLiteral(string normalizedTemplate, string normalizedQuery)
    {
        string[] templateSegments = normalizedTemplate.Split('/');
        string[] querySegments = normalizedQuery.Split('/');
        int paired = Math.Min(querySegments.Length, EndsWithCatchAll(normalizedTemplate) ? templateSegments.Length - 1 : templateSegments.Length);
        for (int i = 0; i < paired; i++)
        {
            if (IsHole(querySegments[i]) && !templateSegments[i].Contains(ParameterToken, StringComparison.Ordinal) && !IsHole(templateSegments[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a skeleton segment is a whole-segment parameter: <see cref="ParameterToken"/>, <see cref="OptionalToken"/> or <see cref="CatchAllToken"/>.</summary>
    internal static bool IsHole(string segment) => segment is ParameterToken or OptionalToken or CatchAllToken;

    /// <summary>Whether a normalized template's last segment is a catch-all — it binds the rest of the path.</summary>
    internal static bool EndsWithCatchAll(string normalizedTemplate) =>
        normalizedTemplate.EndsWith(CatchAllToken, StringComparison.Ordinal)
        && (normalizedTemplate.Length == CatchAllToken.Length || normalizedTemplate[^(CatchAllToken.Length + 1)] == '/');

    /// <summary>
    /// list_endpoints' prefix filter: whether <paramref name="normalizedTemplate"/> starts with
    /// <paramref name="normalizedPrefix"/> (both <see cref="Normalize"/>d). A prefix that is a
    /// plain text prefix of the template matches as it always has — the last prefix segment may be
    /// a partial word (<c>/api/ord</c> lists <c>/api/orders</c>). Beyond that, a hole in the prefix
    /// matches the template's parameter of any kind at that segment (<c>/api/files/{path}</c> lists
    /// <c>/api/files/{id?}</c> and <c>/api/files/{*path}</c>, whose skeleton tokens differ from
    /// <see cref="ParameterToken"/>), and a template's last-segment catch-all matches every prefix
    /// segment from its position on, as it would bind them (<c>/api/files/{*path}</c> is listed
    /// under <c>/api/files/reports/2026</c>). A hole in the prefix never matches a literal segment.
    /// </summary>
    internal static bool StartsWithPrefix(string normalizedTemplate, string normalizedPrefix)
    {
        if (normalizedTemplate.StartsWith(normalizedPrefix, StringComparison.Ordinal))
        {
            return true;
        }

        string[] template = normalizedTemplate.Split('/');
        string[] prefix = normalizedPrefix.Split('/');
        bool catchAll = EndsWithCatchAll(normalizedTemplate);
        for (int i = 0; i < prefix.Length; i++)
        {
            if (catchAll && i == template.Length - 1)
            {
                return true;
            }

            if (i >= template.Length)
            {
                return false;
            }

            string t = template[i];
            string p = prefix[i];
            bool samePosition = t == p
                || (IsHole(t) && IsHole(p))
                || (i == prefix.Length - 1 && !IsHole(p) && t.StartsWith(p, StringComparison.Ordinal));
            if (!samePosition)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// For route precedence: what binds each segment of a <paramref name="pathSegmentCount"/>-segment
    /// path in <paramref name="normalizedTemplate"/>, a template that matched it — the template's
    /// own segment at that position, or <see cref="CatchAllToken"/> for every segment its catch-all
    /// binds — followed by the template's own segments the path leaves out (optional ones, or a
    /// catch-all that binds nothing). Positions align with the path's segments.
    /// </summary>
    internal static string[] SegmentBindings(string normalizedTemplate, int pathSegmentCount)
    {
        string[] template = normalizedTemplate.Split('/');
        bool catchAll = EndsWithCatchAll(normalizedTemplate);
        var bindings = new string[Math.Max(template.Length, catchAll ? pathSegmentCount : 0)];
        for (int i = 0; i < bindings.Length; i++)
        {
            bindings[i] = catchAll && i >= template.Length - 1 ? CatchAllToken : template[i];
        }

        return bindings;
    }

    /// <summary>
    /// Whether a query of this many segments can match the template at all: the same count, or —
    /// only when the template says so — fewer (its trailing optional segments left out) or more
    /// (a last-segment catch-all binding them). Fixed-length templates, the common case, are
    /// answered by counting slashes alone.
    /// </summary>
    private static bool SegmentCountFits(string normalizedTemplate, string normalizedQuery)
    {
        int templateCount = normalizedTemplate.AsSpan().Count('/') + 1;
        int queryCount = normalizedQuery.AsSpan().Count('/') + 1;
        if (queryCount == templateCount)
        {
            return true;
        }

        bool catchAll = EndsWithCatchAll(normalizedTemplate);
        if (queryCount > templateCount)
        {
            return catchAll;
        }

        if (!catchAll && !normalizedTemplate.Contains(OptionalToken, StringComparison.Ordinal))
        {
            return false;
        }

        // Fewer: every template segment the query leaves out must be one that may be absent.
        string[] segments = normalizedTemplate.Split('/');
        int required = segments.Length;
        while (required > 0
            && (segments[required - 1] == OptionalToken || (required == segments.Length && catchAll)))
        {
            required--;
        }

        return queryCount >= required;
    }

    private static string StripSeparators(string segment) =>
        segment.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
}
