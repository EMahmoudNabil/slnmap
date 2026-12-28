using System.Text.RegularExpressions;

namespace Slnmap.Mcp;

/// <summary>A name as someone types it or copies it from the code, taken apart so it can be compared with an FQN.</summary>
internal sealed partial class WrittenName
{
    /// <summary>What stands in front of the type of a parameter and is no part of an FQN's list of types.</summary>
    private static readonly string[] ParameterModifiers = ["ref", "out", "in", "params", "this", "scoped", "readonly"];

    private readonly string _text;
    private readonly string[] _segments;
    private readonly string? _parameters;

    private WrittenName(string text, string[] segments, string? parameters)
    {
        // "src/app/(shop)/page.tsx#Page(props)": what the frontend declares has no parameters in its name, a folder may have parentheses.
        int paren = text.IndexOf('(', Math.Max(0, text.LastIndexOf('/')));
        _text = paren > 0 ? text[..paren].TrimEnd() : text;
        _segments = segments;
        _parameters = parameters;
    }

    public static WrittenName Parse(string text)
    {
        string name = text.Trim().Trim('`', '"', '\'');
        if (!name.Contains('/', StringComparison.Ordinal))
        {
            name = name.Replace("global::", string.Empty, StringComparison.Ordinal).Replace("::", ".", StringComparison.Ordinal)
                .Replace("?.", ".", StringComparison.Ordinal);
            name = WithoutWhatStandsBefore(name);
        }

        var (segments, parameters) = Split(name);
        return new WrittenName(name, segments, parameters);
    }

    /// <summary>The simple names the wanted node can have in the graph.</summary>
    public IEnumerable<string> LookupNames()
    {
        var names = new List<string> { _text };
        int hash = _text.LastIndexOf('#');
        int slash = _text.LastIndexOf('/');
        if (hash >= 0 || slash >= 0)
        {
            string last = _text[(Math.Max(hash, slash) + 1)..];
            names.Add(last);
            if (hash > slash)
            {
                names.Add(last[(last.LastIndexOf('.') + 1)..]); // "service.ts#orderService.save"
            }
        }
        else if (_segments.Length > 0)
        {
            string last = WithoutTypeArguments(_segments[^1]);
            names.Add(last);
            if (_segments.Length > 1 && string.Equals(WithoutTypeArguments(_segments[^2]), last, StringComparison.Ordinal))
            {
                names.Add(".ctor");
            }
        }

        return names.Where(static n => n.Length > 0).Distinct(StringComparer.Ordinal);
    }

    /// <summary>Whether <paramref name="fqn"/> ends with this name; the parameters are compared apart.</summary>
    public bool Matches(string fqn, StringComparison comparison)
    {
        if (IsOfFrontend(fqn))
        {
            // A frontend symbol: "src/path/File.tsx#Name", or the path of a module.
            // A method of a class or an object also answers to its own name: "#orderService.save".
            return fqn.EndsWith("/" + _text, comparison) || fqn.EndsWith("#" + _text, comparison)
                || (fqn.LastIndexOf('#') is > 0 and var hash && fqn.AsSpan(hash).EndsWith("." + _text, comparison));
        }

        var segments = Split(fqn).Segments;
        if (_segments.Length == 0 || _segments.Length > segments.Length)
        {
            return false;
        }

        for (int i = 1; i <= _segments.Length; i++)
        {
            string own = _segments[^i];
            string other = segments[^i];
            if (!string.Equals(own, other, comparison) && !string.Equals(own, WithoutTypeArguments(other), comparison))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the parameters are the ones of <paramref name="fqn"/>, or not written at all.</summary>
    public bool HasParametersOf(string fqn, StringComparison comparison, Leniency leniency)
    {
        if (_parameters is null || IsOfFrontend(fqn))
        {
            return true;
        }

        string own = Split(fqn).Parameters ?? string.Empty;
        return leniency switch
        {
            Leniency.AsWritten => string.Equals(Simplify(_parameters), Simplify(own), comparison),
            Leniency.Types => string.Equals(TypesOf(_parameters), TypesOf(own), comparison),
            _ => _parameters is "" or "..." or "…"
                || string.Equals(WithoutNullable(TypesOf(_parameters)), WithoutNullable(TypesOf(own)), comparison),
        };
    }

    /// <summary>How closely the parameters of a name have to follow the FQN: the first that an overload fits counts.</summary>
    public enum Leniency
    {
        /// <summary>"int, string", as tool output has it.</summary>
        AsWritten,

        /// <summary>"int id, string name = null", as the code has it: only the types count.</summary>
        Types,

        /// <summary>
        /// The same without <c>?</c>, which an FQN has for a value type and not for a reference; and an empty list, or
        /// dots in it, only says that a method is meant.
        /// </summary>
        TypesWithoutNullable,
    }

    private static bool IsOfFrontend(string fqn) =>
        fqn.Contains('/', StringComparison.Ordinal) || fqn.Contains('#', StringComparison.Ordinal);

    private static string WithoutNullable(string types) => types.Replace("?", string.Empty, StringComparison.Ordinal);

    /// <summary>Whether nothing is missing in front of the name (its parameter list may be).</summary>
    public bool IsWholeName(string fqn) => _segments.Length > 1 && Split(fqn).Segments.Length == _segments.Length;

    /// <summary>"public async Task&lt;int&gt; Repo.Get(int id)" and "class Repo" → "Repo.Get(int id)" and "Repo".</summary>
    private static string WithoutWhatStandsBefore(string name)
    {
        int paren = name.IndexOf('(', StringComparison.Ordinal);
        string head = (paren > 0 ? name[..paren] : name).TrimEnd();
        int start = 0;
        foreach (int space in OutsideBrackets(head, char.IsWhiteSpace))
        {
            start = space + 1;
        }

        // Words without a parameter list are only a name when what precedes the last one belongs to a declaration.
        bool declared = start > 0 && !head[..start].TrimEnd().EndsWith("operator", StringComparison.Ordinal)
            && (paren > 0 || Declaration().IsMatch(head[..start]));
        return declared ? name[start..] : name;
    }

    [GeneratedRegex(@"^\s*((public|internal|protected|private|static|sealed|abstract|partial|readonly|async|export|default|class|interface|record|struct|enum|function|const|type)\s+)+$")]
    private static partial Regex Declaration();

    /// <summary>"Ns.Repo&lt;T&gt;.Get(Ns.Order, int)" → [Ns, Repo&lt;T&gt;, Get] and "Ns.Order, int".</summary>
    private static (string[] Segments, string? Parameters) Split(string text)
    {
        string head = text;
        string? parameters = null;
        int paren = text.IndexOf('(', StringComparison.Ordinal);
        if (paren > 0)
        {
            head = text[..paren];
            string rest = text[(paren + 1)..].TrimEnd();
            parameters = (rest.EndsWith(')') ? rest[..^1] : rest).Trim();
        }

        var segments = new List<string>();
        int start = 0;
        foreach (int dot in OutsideBrackets(head, static c => c == '.'))
        {
            segments.Add(Simplify(head[start..dot]));
            start = dot + 1;
        }

        segments.Add(Simplify(head[start..]));
        return ([.. segments.Where(static s => s.Length > 0)], parameters);
    }

    private static string TypesOf(string parameters)
    {
        var types = new List<string>();
        int start = 0;
        foreach (int comma in OutsideBrackets(parameters, static c => c == ',').Append(parameters.Length))
        {
            types.Add(TypeOf(parameters[start..comma]));
            start = comma + 1;
        }

        return string.Join(',', types);
    }

    /// <summary>"[FromBody] in Ns.Order? order = null" → "Order".</summary>
    private static string TypeOf(string parameter)
    {
        string text = parameter;
        int equals = OutsideBrackets(text, static c => c == '=').FirstOrDefault(-1);
        text = (equals >= 0 ? text[..equals] : text).Trim();
        while (text.StartsWith('[') && text.IndexOf(']', StringComparison.Ordinal) is > 0 and var end)
        {
            text = text[(end + 1)..].TrimStart();
        }

        var words = new List<string>();
        int start = 0;
        foreach (int space in OutsideBrackets(text, char.IsWhiteSpace).Append(text.Length))
        {
            words.Add(text[start..space]);
            start = space + 1;
        }

        words.RemoveAll(static w => w.Length == 0 || ParameterModifiers.Contains(w, StringComparer.Ordinal));
        return words.Count == 0 ? string.Empty : Simplify(words[0]);
    }

    /// <summary>Where <paramref name="wanted"/> stands outside of every pair of brackets.</summary>
    private static IEnumerable<int> OutsideBrackets(string text, Func<char, bool> wanted)
    {
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is '<' or '(' or '[')
            {
                depth++;
            }
            else if (text[i] is '>' or ')' or ']')
            {
                depth--;
            }
            else if (depth == 0 && wanted(text[i]))
            {
                yield return i;
            }
        }
    }

    private static string Simplify(string text) =>
        Qualifier().Replace(text, string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);

    private static string WithoutTypeArguments(string segment)
    {
        int open = segment.IndexOf('<', StringComparison.Ordinal);
        return open > 0 ? segment[..open] : segment;
    }

    /// <summary>The namespaces (and outer types) in front of a type name.</summary>
    [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])")]
    private static partial Regex Qualifier();
}
