using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>
/// The HTTP status each exception goes out with, read from the class that turns exceptions into answers: an
/// IExceptionHandler, an exception filter, a middleware with a catch. "throw new ConflictException" alone does
/// not say what the caller gets, and that class is opened to find out.
/// </summary>
/// <remarks>Reads the text, like <see cref="MemberChecks"/>. A case it does not understand has no status and is left out.</remarks>
internal static partial class ExceptionStatuses
{
    private const int CallsFollowed = 3;

    internal sealed record Case(string Type, IReadOnlyList<int> Statuses);

    /// <summary>The exceptions a class has a case for, in the order it asks for them.</summary>
    public static IReadOnlyList<Case> Of(IReadOnlyList<(int Number, string Text)> lines)
    {
        string code = new CodeText(string.Join('\n', lines.Select(static l => l.Text))).Mask;
        var methods = MethodsIn(code);
        var tests = Test().Matches(code).ToList();
        var cases = new List<Case>();
        for (int i = tests.Count - 1; i >= 0; i--)
        {
            int from = tests[i].Index + tests[i].Length;
            string region = code[from..RegionEnd(code, tests[i], i + 1 < tests.Count ? tests[i + 1].Index : code.Length)];
            var statuses = StatusesIn(region, methods, CallsFollowed);

            // "case A: case B: ...": the first says nothing itself.
            if (statuses.Count == 0 && region.Trim(':', ' ', '\n').Length == 0 && cases.Count > 0)
            {
                statuses = [.. cases[0].Statuses];
            }

            if (statuses.Count > 0)
            {
                cases.InsertRange(0, tests[i].Groups["type"].Captures.Select(c => new Case(c.Value, statuses)));
            }
        }

        return cases;
    }

    /// <summary>The exceptions a member throws by name, as written; Guard.Against.NotFound throws one of its library's.</summary>
    public static IReadOnlyList<string> ThrownBy(IReadOnlyList<(int Number, string Text)> lines)
    {
        string code = new CodeText(string.Join('\n', lines.Select(static l => l.Text))).Mask;
        return [.. Throw().Matches(code).Select(static m => m.Groups[1].Value)
            .Concat(code.Contains("Guard.Against.NotFound", StringComparison.Ordinal) ? ["NotFoundException"] : [])
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The case for an exception written as <paramref name="type"/>: one with the same qualifier before one with the same name.</summary>
    public static IReadOnlyList<int> StatusesOf(IReadOnlyList<Case> cases, string type)
    {
        var sameName = cases.Where(c => LastPart(c.Type) == LastPart(type)).ToList();
        var same = sameName.Where(c => c.Type == type || c.Type.EndsWith("." + type, StringComparison.Ordinal) || type.EndsWith("." + c.Type, StringComparison.Ordinal)).ToList();
        return [.. (type.Contains('.', StringComparison.Ordinal) && same.Count > 0 ? same : sameName).SelectMany(static c => c.Statuses).Distinct().Order()];
    }

    public static string LastPart(string type) => type[(type.LastIndexOf('.') + 1)..];

    /// <summary>Where the code of a case ends: at the next one, at the default, or where its block closes.</summary>
    private static int RegionEnd(string code, Match test, int next)
    {
        // A catch and an "if (e is X)" decide over one statement or block; a case and an entry of a list go on until the next.
        bool one = test.Value.StartsWith("catch", StringComparison.Ordinal) || test.Value.StartsWith("is", StringComparison.Ordinal);
        int depth = 0;
        for (int i = test.Index + test.Length; i < next; i++)
        {
            switch (code[i])
            {
                case '{':
                    depth++;
                    break;
                case '}' when --depth < 0 || (one && depth == 0):
                    return i;
                case ';' when one && depth == 0:
                    return i;
                case 'd' or '_' when depth == 0 && Default().IsMatch(code, i) && Default().Match(code, i).Index == i:
                    return i;
            }
        }

        return next;
    }

    /// <summary>The statuses written in some code, or else in the methods of the class it calls.</summary>
    private static List<int> StatusesIn(string code, Dictionary<string, string> methods, int calls)
    {
        var statuses = StatusesIn(code);
        return statuses.Count > 0 || calls == 0
            ? statuses
            : [.. Name().Matches(code).Select(static m => m.Value).Distinct(StringComparer.Ordinal)
                .Where(methods.ContainsKey).SelectMany(m => StatusesIn(methods[m], methods, calls - 1)).Distinct()];
    }

    private static List<int> StatusesIn(string code)
    {
        var statuses = new List<int>();
        foreach (Match match in Status().Matches(code))
        {
            if (match.Groups["number"] is { Success: true } number)
            {
                statuses.Add(int.Parse(number.Value, CultureInfo.InvariantCulture));
            }
            else if (Enum.TryParse<HttpStatusCode>(match.Groups["name"].Value, out var named))
            {
                statuses.Add((int)named);
            }
        }

        return [.. statuses.Where(static s => s >= 400).Distinct()];
    }

    /// <summary>The body of each method the class declares, by name; overloads together.</summary>
    private static Dictionary<string, string> MethodsIn(string code)
    {
        var methods = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Method().Matches(code))
        {
            int open = code.IndexOf('(', match.Index);
            int close = CodeText.ClosingOf(code, open);
            int body = close + 1;
            while (body < code.Length && char.IsWhiteSpace(code[body]))
            {
                body++;
            }

            if (body >= code.Length || code[body] is not ('{' or '='))
            {
                continue;
            }

            int end = code[body] == '{' ? CodeText.ClosingOf(code, body) : code.IndexOf(';', body);
            string name = match.Groups["name"].Value;
            methods[name] = methods.GetValueOrDefault(name, string.Empty) + code[body..(end < 0 ? code.Length : end)];
        }

        return methods;
    }

    /// <summary>"case X", "catch (X", "is X", "typeof(X)," in a list of handlers, and "X =>" in a switch expression.</summary>
    [GeneratedRegex(@"\b(case|catch\s*\(|is)\s*(?<=\W|\s)(?<type>[\w.]+Exception)\b(\s+or\s+(?<type>[\w.]+Exception)\b)*|\btypeof\(\s*(?<type>[\w.]+)\s*\)(?=\s*(,|\]\s*=))|(?<=[{,]\s*)(?<type>[\w.]+Exception)\b(\s+or\s+(?<type>[\w.]+Exception)\b)*(?=(\s+\w+)?(\s*\{[^{}]*\})?(\s+when\b[^;{}]*?)?\s*=>)")]
    private static partial Regex Test();

    [GeneratedRegex(@"\G(?<!\w)(default\s*:|_\s*=>)")]
    private static partial Regex Default();

    [GeneratedRegex(@"StatusCodes\.Status(?<number>\d{3})|HttpStatusCode\.(?<name>\w+)|\bstatus(Code)?\s*[:=]\s*(?<number>\d{3})\b|=>\s*\(?\s*(?<number>[45]\d\d)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Status();

    [GeneratedRegex(@"\bthrow\s+new\s+([\w.]+)")]
    private static partial Regex Throw();

    [GeneratedRegex(@"\b(private|public|protected|internal|static|async)\s[^;{}=()]*?\b(?<name>\w+)\s*(<[^<>()]*>)?\s*\(")]
    private static partial Regex Method();

    [GeneratedRegex(@"\b\w+\b")]
    private static partial Regex Name();
}
