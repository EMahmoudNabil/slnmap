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
/// <item>a catch-all (<c>{*rest}</c>) or optional (<c>{id?}</c>) parameter is never checked;</item>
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

    private RouteConstraints(Dictionary<int, Func<string, bool>[]> bySegment) => _bySegment = bySegment;

    /// <summary>
    /// The checkable constraints of <paramref name="template"/> (an endpoint's route template as
    /// authored), keyed by <see cref="RouteTemplate.Normalize"/> segment index — or null when it
    /// declares none, the common case (a template without a <c>:</c> is answered without parsing).
    /// </summary>
    public static RouteConstraints? Parse(string? template)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        Dictionary<int, Func<string, bool>[]>? bySegment = null;
        foreach (var (index, parameter) in RouteTemplate.WholeSegmentParameters(template))
        {
            var checks = InlineConstraints(parameter).Select(Create).OfType<Func<string, bool>>().ToArray();
            if (checks.Length > 0)
            {
                bySegment ??= new Dictionary<int, Func<string, bool>[]>();
                bySegment[index] = checks;
            }
        }

        return bySegment is null ? null : new RouteConstraints(bySegment);
    }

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
    /// own parameter parser splits them — <c>name(:constraint)*(=default)?</c> — where a
    /// constraint's parenthesized argument ends at the <c>)</c> followed by the end, <c>:</c> or
    /// <c>=</c>, so a regex may itself contain <c>:</c> or <c>)</c>. Empty for a catch-all or an
    /// optional parameter, and for text the framework would refuse anyway (an unclosed argument).
    /// </summary>
    internal static IReadOnlyList<string> InlineConstraints(string parameter)
    {
        if (parameter.Length == 0 || parameter[0] == '*' || parameter[^1] == '?')
        {
            return [];
        }

        int i = 0;
        while (i < parameter.Length && parameter[i] is not (':' or '='))
        {
            i++;
        }

        var constraints = new List<string>();
        while (i < parameter.Length && parameter[i] == ':')
        {
            int start = ++i;
            while (i < parameter.Length && parameter[i] is not (':' or '=' or '('))
            {
                i++;
            }

            if (i < parameter.Length && parameter[i] == '(')
            {
                int close = ArgumentEnd(parameter, i);
                if (close < 0)
                {
                    return [];
                }

                i = close + 1;
            }

            constraints.Add(parameter[start..i]);
        }

        return constraints;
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
}
