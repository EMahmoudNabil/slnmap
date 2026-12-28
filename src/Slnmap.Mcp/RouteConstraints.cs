using System.Buffers;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// The ASP.NET Core inline route constraints a template declares on its whole-segment
/// parameters (<c>{orderId:int}</c>, <c>{code:length(3)}</c>, <c>{slug:regex(^[a-z-]+$)}</c>),
/// applied by <see cref="RouteTemplate.Matches(string, string, RouteConstraints?)"/> when a
/// concrete path segment binds to such a parameter. Before this, every hole bound every literal,
/// so <c>find_endpoint /api/orders/status-options</c> also returned the
/// <c>/api/orders/{orderId:int}</c> endpoints the framework can never route that path to, and the
/// cross-stack linker could link a frontend call to them.
///
/// Conservative by construction — it only ever removes an endpoint the framework would certainly
/// not route to:
/// <list type="bullet">
/// <item>an unknown or custom constraint, or a known one whose arguments don't parse, accepts
/// every value (all of a parameter's constraints must accept, as in ASP.NET, so a known one
/// beside an unknown one still applies);</item>
/// <item>a catch-all (<c>{*rest}</c>) parameter is never checked — its value spans segments; an
/// optional one (<c>{id:int?}</c>) is checked only when its segment is present (an absent one
/// binds nothing);</item>
/// <item>a value that is not a plain literal — a placeholder (<c>{id}</c>, <c>:id</c>, an
/// unresolved <c>*</c>), a segment with a hole inside it (<c>v{x}</c>), a percent-encoded
/// value — is never checked.</item>
/// </list>
/// Values arrive normalized, i.e. lower-cased. Every check here is case-insensitive in ASP.NET
/// too (regex and alpha match ignoring case); datetime also tries the upper-cased value so an ISO
/// <c>T</c>/<c>Z</c> survives the normalization.
/// </summary>
internal sealed class RouteConstraints
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly SearchValues<char> NotALiteral = SearchValues.Create("{}*%");

    private readonly Dictionary<int, Func<string, bool>[]> _bySegment;

    /// <summary>Segments whose parameter declares constraints that are ALL known and checkable — see <see cref="IsVerifiedConstrained"/>.</summary>
    private readonly HashSet<int> _fullyChecked;

    private readonly Dictionary<int, ComplexSegment> _complex;

    private RouteConstraints(Dictionary<int, Func<string, bool>[]> bySegment, HashSet<int> fullyChecked, Dictionary<int, ComplexSegment> complex)
    {
        _bySegment = bySegment;
        _fullyChecked = fullyChecked;
        _complex = complex;
    }

    /// <summary>
    /// The checkable constraints of <paramref name="template"/> (an endpoint's route template as
    /// authored), keyed by <see cref="RouteTemplate.Normalize"/> segment index, and its complex
    /// segments (<c>{name}.{ext}</c>, <c>v{version}</c> — see <see cref="ComplexSegmentAccepts"/>)
    /// — or null when it has neither, the common case (a template without a <c>{</c> is answered
    /// without parsing).
    /// </summary>
    public static RouteConstraints? Parse(string? template)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains('{', StringComparison.Ordinal))
        {
            return null;
        }

        var bySegment = new Dictionary<int, Func<string, bool>[]>();
        var fullyChecked = new HashSet<int>();
        if (template.Contains(':', StringComparison.Ordinal))
        {
            foreach (var (index, parameter) in RouteTemplate.WholeSegmentParameters(template))
            {
                var constraints = InlineConstraints(parameter);
                var checks = constraints.Select(Create).ToArray();
                var known = checks.OfType<Func<string, bool>>().ToArray();
                if (known.Length > 0)
                {
                    bySegment[index] = known;
                    if (constraints.Select((c, i) => checks[i] is not null || IsRequired(c)).All(k => k))
                    {
                        fullyChecked.Add(index);
                    }
                }
            }
        }

        var complex = new Dictionary<int, ComplexSegment>();
        foreach (var (index, parts) in RouteTemplate.ComplexSegments(template))
        {
            complex[index] = new ComplexSegment(parts);
        }

        return bySegment.Count == 0 && complex.Count == 0 ? null : new RouteConstraints(bySegment, fullyChecked, complex);
    }

    /// <summary>
    /// Whether the concrete <paramref name="value"/> binds the complex segment (literal text mixed
    /// with parameters) at skeleton index <paramref name="segmentIndex"/> the way ASP.NET Core
    /// matches one — right to left, each literal at its last occurrence, every parameter non-empty
    /// and accepted by its known inline constraints; a last optional parameter after a <c>.</c>
    /// may be absent (<c>{name}.{ext?}</c> binds <c>readme</c> and <c>readme.pdf</c>). False when
    /// there is no complex segment there, when the value is not a plain literal (a placeholder
    /// such as <c>{x}.pdf</c>), and for a segment the framework would refuse or this does not
    /// model (two adjacent parameters, a catch-all, a default value, an optional parameter not
    /// last or not after a <c>.</c>) — those keep the skeleton-only answer: they match only an
    /// identical segment or a hole.
    /// </summary>
    public bool ComplexSegmentAccepts(int segmentIndex, string value) =>
        _complex.TryGetValue(segmentIndex, out var segment) && IsPlainLiteral(value) && segment.Accepts(value);

    /// <summary>
    /// For route precedence (ASP.NET ranks a constrained parameter above an unconstrained one):
    /// whether the parameter at <paramref name="segmentIndex"/> declares inline constraints that
    /// were all checked against <paramref name="value"/> — every one of them known (an unknown or
    /// custom one might reject the value at runtime, so it is never ranked on), and the value a
    /// plain literal.
    /// </summary>
    public bool IsVerifiedConstrained(int segmentIndex, string value) =>
        _fullyChecked.Contains(segmentIndex) && IsPlainLiteral(value) && Accepts(segmentIndex, value);

    /// <summary>The constraints of the same path without its first <paramref name="segments"/> segments.</summary>
    public RouteConstraints WithoutFirst(int segments) => new(
        _bySegment.Where(s => s.Key >= segments).ToDictionary(s => s.Key - segments, static s => s.Value),
        [.. _fullyChecked.Where(i => i >= segments).Select(i => i - segments)],
        _complex.Where(s => s.Key >= segments).ToDictionary(s => s.Key - segments, static s => s.Value));

    private static bool IsRequired(string constraint) => constraint.Equals("required", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the concrete <paramref name="value"/> can bind the parameter at skeleton segment
    /// <paramref name="segmentIndex"/>: true unless a known constraint there rejects it.
    /// </summary>
    public bool Accepts(int segmentIndex, string value)
    {
        if (!_bySegment.TryGetValue(segmentIndex, out var checks) || !IsPlainLiteral(value))
        {
            return true;
        }

        foreach (var check in checks)
        {
            if (!check(value))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The inline constraints of one parameter's text (braces removed), split the way ASP.NET's
    /// own parameter parser splits them — <c>name(:constraint)*(=default)?</c>, then an optional
    /// <c>?</c> marker — where a
    /// constraint's parenthesized argument ends at the <c>)</c> followed by the end, <c>:</c> or
    /// <c>=</c>, so a regex may itself contain <c>:</c> or <c>)</c>. An optional parameter's
    /// constraints are returned too (<c>{id:int?}</c> → <c>int</c>: they apply when its segment is
    /// present). Empty for a catch-all, and for text the framework would refuse anyway (an
    /// unclosed argument).
    /// </summary>
    internal static IReadOnlyList<string> InlineConstraints(string parameter) => ParseParameter(parameter).Constraints;

    /// <summary>
    /// How many path segments a parameter (its text, braces removed) binds, read the way ASP.NET
    /// Core's RouteParameterParser reads it: <c>*</c> or <c>**</c> before a name makes a catch-all
    /// (the rest of the path, zero or more segments); a trailing <c>?</c> (<c>{id?}</c>,
    /// <c>{id:int?}</c>) or a default value (<c>{page=1}</c>) makes it optional (its segment may
    /// be absent); anything else binds exactly one segment. A <c>*</c> with no name after it —
    /// the TS extractor's anonymous hole <c>{*}</c> — is a plain one-segment hole, never a catch-all.
    /// </summary>
    internal static RouteParameterKind KindOf(string parameter) => ParseParameter(parameter).Kind;

    private static (RouteParameterKind Kind, IReadOnlyList<string> Constraints) ParseParameter(string parameter)
    {
        if (parameter.Length == 0)
        {
            return (RouteParameterKind.Standard, []);
        }

        if (parameter[0] == '*')
        {
            int name = parameter.StartsWith("**", StringComparison.Ordinal) ? 2 : 1;
            bool named = name < parameter.Length && parameter[name] is not (':' or '=' or '?' or '*');
            return (named ? RouteParameterKind.CatchAll : RouteParameterKind.Standard, []);
        }

        bool optional = parameter[^1] == '?';
        string text = optional ? parameter[..^1] : parameter;

        int i = 0;
        while (i < text.Length && text[i] is not (':' or '='))
        {
            i++;
        }

        var constraints = new List<string>();
        while (i < text.Length && text[i] == ':')
        {
            int start = ++i;
            while (i < text.Length && text[i] is not (':' or '=' or '('))
            {
                i++;
            }

            if (i < text.Length && text[i] == '(')
            {
                int close = ArgumentEnd(text, i);
                if (close < 0)
                {
                    return (optional ? RouteParameterKind.Optional : RouteParameterKind.Standard, []);
                }

                i = close + 1;
            }

            constraints.Add(text[start..i]);
        }

        // What follows the constraints is the default value; a parameter with one may be left out.
        bool hasDefault = i < text.Length && text[i] == '=';
        return (optional || hasDefault ? RouteParameterKind.Optional : RouteParameterKind.Standard, constraints);
    }

    private static int ArgumentEnd(string parameter, int open)
    {
        for (int j = open + 1; j < parameter.Length; j++)
        {
            if (parameter[j] == ')' && (j + 1 == parameter.Length || parameter[j + 1] is ':' or '='))
            {
                return j;
            }
        }

        return -1;
    }

    /// <summary>
    /// The check for one inline constraint, with ASP.NET Core's own parsing rules
    /// (Microsoft.AspNetCore.Routing.Constraints, invariant culture) — or null when the
    /// constraint is unknown, custom, always satisfied by a non-empty segment (<c>required</c>),
    /// or its argument doesn't parse: those accept every value.
    /// </summary>
    private static Func<string, bool>? Create(string constraint)
    {
        int open = constraint.IndexOf('(', StringComparison.Ordinal);
        string name = open < 0 ? constraint : constraint[..open];
        string? argument = null;
        if (open >= 0)
        {
            if (constraint[^1] != ')')
            {
                return null;
            }

            argument = constraint[(open + 1)..^1];
        }

        return (name.ToLowerInvariant(), argument) switch
        {
            ("int", null) => static v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            ("long", null) => static v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            ("bool", null) => static v => bool.TryParse(v, out _),
            ("guid", null) => static v => Guid.TryParse(v, out _),
            ("decimal", null) => static v => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
            ("double", null) => static v => double.TryParse(v, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _),
            ("float", null) => static v => float.TryParse(v, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _),
            ("datetime", null) => static v => IsDateTime(v) || IsDateTime(v.ToUpperInvariant()),
            ("alpha", null) => static v => v.All(char.IsAsciiLetter),
            ("min", { } a) => Longs(a) is [long min] ? v => IsLong(v, out long x) && x >= min : null,
            ("max", { } a) => Longs(a) is [long max] ? v => IsLong(v, out long x) && x <= max : null,
            ("range", { } a) => Longs(a) is [long min, long max] ? v => IsLong(v, out long x) && x >= min && x <= max : null,
            ("minlength", { } a) => Longs(a) is [long min] ? v => v.Length >= min : null,
            ("maxlength", { } a) => Longs(a) is [long max] ? v => v.Length <= max : null,
            ("length", { } a) => Longs(a) switch
            {
                [long exact] => v => v.Length == exact,
                [long min, long max] => v => v.Length >= min && v.Length <= max,
                _ => null,
            },
            ("regex", { } a) => RegexCheck(a),
            _ => null,
        };
    }

    private static bool IsPlainLiteral(string value) =>
        value.Length > 0 && value[0] != ':' && !value.AsSpan().ContainsAny(NotALiteral);

    private static bool IsLong(string value, out long result) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

    private static bool IsDateTime(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>A constraint's comma-separated numeric arguments, or null when any of them doesn't parse.</summary>
    private static long[]? Longs(string argument)
    {
        string[] parts = argument.Split(',');
        var values = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
            {
                return null;
            }
        }

        return values;
    }

    /// <summary>
    /// ASP.NET's regex constraint: an unanchored, case-insensitive, culture-invariant match of
    /// the whole argument (a template escapes literal braces as <c>{{</c>/<c>}}</c>). A pattern
    /// that doesn't compile, or a match that times out, accepts.
    /// </summary>
    private static Func<string, bool>? RegexCheck(string pattern)
    {
        Regex regex;
        try
        {
            regex = new Regex(
                pattern.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal),
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
                RegexTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }

        return value =>
        {
            try
            {
                return regex.IsMatch(value) || regex.IsMatch(value.ToUpperInvariant());
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }
        };
    }

    /// <summary>
    /// One complex segment, matched as ASP.NET Core's RoutePatternMatcher matches it
    /// (MatchComplexSegment): parts are consumed right to left, each literal found at its LAST
    /// occurrence left of what is already consumed (case-insensitively), a parameter takes the
    /// non-empty text between two literals, the rightmost literal must end the value and the
    /// leftmost must start it. A last optional parameter after a <c>.</c> is tried present, then
    /// absent (when the value doesn't end with the <c>.</c>).
    /// </summary>
    private sealed class ComplexSegment
    {
        private readonly (string Text, bool IsParameter, Func<string, bool>[] Checks)[] _parts;
        private readonly bool _optionalLast;
        private readonly bool _modelled;

        public ComplexSegment(IReadOnlyList<(string Text, bool IsParameter)> parts)
        {
            _parts = parts
                .Select(p => (p.Text, p.IsParameter, p.IsParameter
                    ? InlineConstraints(p.Text).Select(Create).OfType<Func<string, bool>>().ToArray()
                    : []))
                .ToArray();
            _modelled = true;
            for (int i = 0; i < _parts.Length; i++)
            {
                if (!_parts[i].IsParameter)
                {
                    continue;
                }

                string parameter = _parts[i].Text;
                var kind = KindOf(parameter);
                bool adjacent = i > 0 && _parts[i - 1].IsParameter;
                bool optional = kind == RouteParameterKind.Optional;
                bool validOptional = optional
                    && parameter.EndsWith('?')
                    && i == _parts.Length - 1
                    && i > 0
                    && _parts[i - 1] is { IsParameter: false, Text: "." };
                if (adjacent || kind == RouteParameterKind.CatchAll || parameter.StartsWith('*') || (optional && !validOptional))
                {
                    _modelled = false;
                }

                _optionalLast |= validOptional;
            }
        }

        public bool Accepts(string value)
        {
            if (!_modelled)
            {
                return false;
            }

            int last = _parts.Length - 1;
            if (!_optionalLast)
            {
                return AcceptsFrom(value, last);
            }

            // The optional parameter present; else absent — unless the value ends with its '.'.
            return AcceptsFrom(value, last) || (!value.EndsWith('.') && AcceptsFrom(value, last - 2));
        }

        private bool AcceptsFrom(string value, int lastPart)
        {
            int end = value.Length;
            int pending = -1;
            for (int k = lastPart; k >= 0; k--)
            {
                var part = _parts[k];
                int newEnd = end;
                if (part.IsParameter)
                {
                    pending = k;
                }
                else
                {
                    // A pending parameter needs at least one character right of this literal.
                    int searchLength = pending >= 0 ? end - 1 : end;
                    if (searchLength <= 0)
                    {
                        return false;
                    }

                    int found = value.AsSpan(0, searchLength).LastIndexOf(part.Text, StringComparison.OrdinalIgnoreCase);
                    if (found < 0 || (k == _parts.Length - 1 && found + part.Text.Length != value.Length))
                    {
                        return false;
                    }

                    newEnd = found;
                }

                if (pending >= 0 && (!part.IsParameter || k == 0))
                {
                    int start = part.IsParameter ? 0 : newEnd + part.Text.Length;
                    if (end - start <= 0)
                    {
                        return false;
                    }

                    string bound = value[start..end];
                    if (_parts[pending].Checks.Any(check => !check(bound)))
                    {
                        return false;
                    }

                    pending = -1;
                }

                end = newEnd;
            }

            return end == 0 || _parts[0].IsParameter;
        }
    }
}

/// <summary>How many path segments a route parameter binds — see <see cref="RouteConstraints.KindOf"/>.</summary>
internal enum RouteParameterKind
{
    /// <summary>Exactly one segment (<c>{id}</c>, <c>{id:int}</c>).</summary>
    Standard,

    /// <summary>One segment, or none when it is left out (<c>{id?}</c>, <c>{id:int?}</c>, <c>{page=1}</c>).</summary>
    Optional,

    /// <summary>The rest of the path — zero or more segments (<c>{*path}</c>, <c>{**path}</c>).</summary>
    CatchAll,
}
