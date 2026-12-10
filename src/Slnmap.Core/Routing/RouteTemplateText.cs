using System.Text;

namespace Slnmap.Core.Routing;

/// <summary>
/// The one place that reads where a route template's parameters and path segments begin and end,
/// shared by the analyzer (which records which composed segments carry a [controller]/[action]
/// token value) and the query side (which normalizes and matches templates), so both count
/// segments the same way. Parameters are delimited the way ASP.NET Core's route parser delimits
/// them: <c>{{</c>/<c>}}</c> are escaped braces, a <c>/</c> inside a parameter
/// (<c>{path:regex(^\w+/\w+$)}</c>) never splits a segment, and a <c>?</c> or <c>#</c> ends the
/// path only outside a parameter (<c>{id?}</c> stays whole).
/// </summary>
public static class RouteTemplateText
{
    /// <summary>
    /// The path of <paramref name="route"/> — everything up to a <c>?</c> or <c>#</c> outside a
    /// parameter — split into its <c>/</c>-separated segments, splitting only outside parameters,
    /// with empty segments (duplicate, leading and trailing slashes) dropped; the root route is one
    /// empty segment. Each parameter is written as <paramref name="parameter"/> returns for its text
    /// (braces removed, case kept), or kept as authored when it is null. A <c>{</c> with no closing
    /// <c>}</c> is plain text.
    /// </summary>
    public static string[] PathSegments(string route, Func<string, string>? parameter = null)
    {
        ArgumentNullException.ThrowIfNull(route);

        var segments = new List<string>();
        var current = new StringBuilder();
        int i = 0;
        while (i < route.Length)
        {
            char c = route[i];
            if (c is '?' or '#')
            {
                break;
            }

            if (c == '/')
            {
                if (current.Length > 0)
                {
                    segments.Add(current.ToString());
                    current.Clear();
                }

                i++;
                continue;
            }

            if (c == '{')
            {
                if (i + 1 < route.Length && route[i + 1] == '{')
                {
                    // An escaped literal brace — text, not the start of a parameter.
                    current.Append("{{");
                    i += 2;
                    continue;
                }

                int end = ParameterEnd(route, i);
                if (end >= 0)
                {
                    current.Append(parameter is null ? route[i..(end + 1)] : parameter(route[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
            }

            current.Append(c);
            i++;
        }

        if (current.Length > 0 || segments.Count == 0)
        {
            segments.Add(current.ToString());
        }

        return [.. segments];
    }

    /// <summary>
    /// The index of the <c>}</c> that closes the parameter opening at <paramref name="open"/>,
    /// by ASP.NET Core's RoutePatternParser rules: inside a parameter <c>{{</c> and <c>}}</c> are
    /// escaped braces, and the first single <c>}</c> closes it. Text the framework would refuse
    /// (an unescaped <c>{</c> inside, or no closing brace by those rules) keeps the simpler
    /// reading — the first <c>}</c> closes it — and a <c>{</c> with no <c>}</c> after it at all
    /// is plain text (-1).
    /// </summary>
    public static int ParameterEnd(string route, int open)
    {
        ArgumentNullException.ThrowIfNull(route);

        for (int j = open + 1; j < route.Length; j++)
        {
            if (route[j] == '{')
            {
                if (j + 1 < route.Length && route[j + 1] == '{')
                {
                    j++;
                    continue;
                }

                break;
            }

            if (route[j] == '}')
            {
                if (j + 1 < route.Length && route[j + 1] == '}')
                {
                    j++;
                    continue;
                }

                return j;
            }
        }

        return route.IndexOf('}', open + 1);
    }
}
