using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// Query-time route-template normalization and matching — never node identity (endpoints store the
/// template as authored; see the endpoint-nodes design §2.2). The rules are the framework's own
/// semantics, salvaged from the old prototype's PathSkeleton golden suite: ASP.NET matches routes
/// case-insensitively, and a <c>{param}</c> or <c>{param:constraint}</c> hole binds a single
/// concrete segment — one its inline constraints accept, when the caller passes the template's
/// <see cref="RouteConstraints"/> (<c>{orderId:int}</c> never binds <c>status-options</c>).
/// </summary>
internal static partial class RouteTemplate
{
    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteParameter();

    [GeneratedRegex(@"/{2,}")]
    private static partial Regex MultipleSlashes();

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
    /// — this method's contract stays "string in, comparable skeleton string out"), then query
    /// string and hash fragment stripped, case-folded, every <c>{...}</c> hole collapsed to
    /// <c>{x}</c>, duplicate slashes collapsed, leading/trailing slashes trimmed. The root route
    /// normalizes to "". (Constraints with braces of their own, e.g. <c>{id:regex(^\d{3}$)}</c>,
    /// are not supported — no such constraint has appeared in the field; only <c>:int</c> has.)
    /// The skeleton drops every constraint; <see cref="RouteConstraints.Parse"/> reads them from
    /// the same template, aligned with this skeleton's segments (<see cref="WholeSegmentParameters"/>).
    /// </summary>
    public static string Normalize(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return string.Empty;
        }

        route = StripToPath(route).ToLowerInvariant();
        route = RouteParameter().Replace(route, "{x}");
        route = MultipleSlashes().Replace(route, "/");
        return route.Trim('/');
    }

    /// <summary>
    /// The text (case kept, braces removed) of every parameter that is a WHOLE segment of
    /// <paramref name="template"/> — <c>orderId:int</c> for <c>/api/orders/{orderId:int}</c> —
    /// keyed by that segment's index in <see cref="Normalize"/>'s skeleton. Same stripping, same
    /// parameter boundaries and same slash collapsing as Normalize, so an index here is an index
    /// there. A segment that mixes a parameter with literal text (<c>{fileId}.pdf</c>) is left
    /// out: the skeleton compares it as a literal, so no concrete value ever binds to it. Case is
    /// kept because a regex constraint's meaning depends on it (<c>\D</c> is not <c>\d</c>).
    /// </summary>
    internal static IReadOnlyDictionary<int, string> WholeSegmentParameters(string template)
    {
        var wholeSegment = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return wholeSegment;
        }

        // Each parameter becomes one sentinel character (never part of a real template), so a
        // segment that IS the sentinel is a whole-segment parameter, and counting sentinels keeps
        // the parameter list in step across mixed segments such as "{a}-{b}".
        const char Sentinel = '\u0001';
        var texts = new List<string>();
        string path = RouteParameter().Replace(StripToPath(template), match =>
        {
            texts.Add(match.Value[1..^1]);
            return Sentinel.ToString();
        });
        string[] segments = MultipleSlashes().Replace(path, "/").Trim('/').Split('/');

        int next = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 1 && segments[i][0] == Sentinel)
            {
                wholeSegment[i] = texts[next];
            }

            next += segments[i].AsSpan().Count(Sentinel);
        }

        return wholeSegment;
    }

    /// <summary>
    /// <see cref="Normalize"/>'s first steps: a cleanly separable <c>scheme://host</c> dropped,
    /// then the query string and the hash fragment.
    /// </summary>
    private static string StripToPath(string route)
    {
        if (TrySplitAbsoluteUrl(route, out _, out string pathOnly) == AbsoluteUrlSplitResult.Clean)
        {
            route = pathOnly;
        }

        int query = route.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            route = route[..query];
        }

        int hash = route.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            route = route[..hash];
        }

        return route;
    }

    /// <summary>
    /// True when the normalized skeletons describe the same route: equal segment counts, and each
    /// segment pair is equal or either side is a <c>{x}</c> hole (a hole matches a hole or a
    /// concrete segment — so a query may use a concrete value where the template has a parameter,
    /// and vice versa).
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
    /// skeleton-only answer.
    /// </summary>
    public static bool Matches(string normalizedTemplate, string normalizedQuery, RouteConstraints? constraints)
    {
        if (normalizedTemplate == normalizedQuery)
        {
            return true;
        }

        // v0.14.2: the linker compares every call site with every endpoint, and most pairs
        // differ in segment count, so reject those before allocating the split arrays.
        if (!SameSegmentCount(normalizedTemplate, normalizedQuery))
        {
            return false;
        }

        string[] templateSegments = normalizedTemplate.Split('/');
        string[] querySegments = normalizedQuery.Split('/');

        bool templateHoleAbsorbedQueryLiteral = false;
        bool queryHoleAbsorbedTemplateLiteral = false;

        for (int i = 0; i < templateSegments.Length; i++)
        {
            if (templateSegments[i] == querySegments[i])
            {
                continue;
            }

            bool templateIsHole = templateSegments[i] == "{x}";
            bool queryIsHole = querySegments[i] == "{x}";
            if (!templateIsHole && !queryIsHole)
            {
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
                queryHoleAbsorbedTemplateLiteral = true;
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
        string normalizedTemplate, string normalizedQuery, IReadOnlySet<int> tokenSegments, RouteConstraints? constraints = null)
    {
        if (tokenSegments.Count == 0)
        {
            return Matches(normalizedTemplate, normalizedQuery, constraints);
        }

        if (!SameSegmentCount(normalizedTemplate, normalizedQuery))
        {
            return false;
        }

        string[] templateSegments = normalizedTemplate.Split('/');
        string[] querySegments = normalizedQuery.Split('/');
        if (templateSegments.Length != querySegments.Length)
        {
            return false;
        }

        foreach (int i in tokenSegments)
        {
            if (i < 0 || i >= templateSegments.Length || querySegments[i] == "{x}")
            {
                continue;
            }

            templateSegments[i] = StripSeparators(templateSegments[i]);
            querySegments[i] = StripSeparators(querySegments[i]);
        }

        return Matches(string.Join('/', templateSegments), string.Join('/', querySegments), constraints);
    }

    private static bool SameSegmentCount(string a, string b) =>
        a.AsSpan().Count('/') == b.AsSpan().Count('/');

    private static string StripSeparators(string segment) =>
        segment.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
}
