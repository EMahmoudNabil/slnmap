using System.Globalization;

namespace Slnmap.Core.Graph;

/// <summary>
/// What a frontend call site's FQN says: "GET src/orders.ts:3:9", its verb and place. One call of a factory makes
/// every call of the service it returns, all at one place; those carry their URL behind the place. What else is known
/// about the call is in its member flags, separated by commas.
/// </summary>
public static class CallSiteIdentity
{
    /// <summary>The member flag of a call that a factory makes: it is there to be sent, and nothing at its place says that a page does.</summary>
    public const string FromFactory = "from-factory";

    /// <summary>The member flag that names the holes with a number in them: "number-holes:0.2", counted from 0.</summary>
    private const string NumberHoles = "number-holes:";

    private const string Hole = "{*}";

    public static bool IsFromFactory(SymbolNode callSite) => FlagsOf(callSite).Contains(FromFactory, StringComparer.Ordinal);

    public static string? MemberFlagsOf(bool fromFactory, IReadOnlyCollection<int>? numberHoles)
    {
        var flags = new List<string>();
        if (fromFactory)
        {
            flags.Add(FromFactory);
        }

        if (numberHoles is { Count: > 0 })
        {
            flags.Add(NumberHoles + string.Join('.', numberHoles));
        }

        return flags.Count > 0 ? string.Join(',', flags) : null;
    }

    /// <summary>
    /// The path to look up: the call's own, with <c>{number:double}</c> for each <c>{*}</c> that holds a number, so that a
    /// literal segment of an endpoint is not taken for its value (<c>/orders/{*}</c> is not <c>/orders/summary</c> then).
    /// </summary>
    public static string PathOf(SymbolNode callSite)
    {
        string? flag = FlagsOf(callSite).FirstOrDefault(static f => f.StartsWith(NumberHoles, StringComparison.Ordinal));
        if (flag is null)
        {
            return callSite.Name;
        }

        string[] numbers = flag[NumberHoles.Length..].Split('.');
        string[] around = callSite.Name.Split(Hole);
        return string.Concat(around.Select((text, i) =>
            i == 0 ? text : (numbers.Contains((i - 1).ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal) ? "{number:double}" : Hole) + text));
    }

    private static string[] FlagsOf(SymbolNode callSite)
    {
        ArgumentNullException.ThrowIfNull(callSite);
        return callSite.MemberFlags?.Split(',') ?? [];
    }

    public static string Of(string? verb, string place, string? url, bool sharesItsPlace) =>
        sharesItsPlace ? $"{verb} {place} {url}" : $"{verb} {place}";

    /// <summary>The verb and the place, without the URL, for a text that gives the URL itself.</summary>
    public static string PlaceOf(SymbolNode callSite)
    {
        ArgumentNullException.ThrowIfNull(callSite);
        string url = " " + callSite.Name;
        return callSite.Fqn.EndsWith(url, StringComparison.Ordinal) ? callSite.Fqn[..^url.Length] : callSite.Fqn;
    }
}
