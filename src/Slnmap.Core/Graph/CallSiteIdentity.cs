namespace Slnmap.Core.Graph;

/// <summary>
/// What a frontend call site's FQN says: "GET src/orders.ts:3:9", its verb and place. One call of a factory makes
/// every call of the service it returns, all at one place; those carry their URL behind the place.
/// </summary>
public static class CallSiteIdentity
{
    /// <summary>The member flag of a call that a factory makes: it is there to be sent, and nothing at its place says that a page does.</summary>
    public const string FromFactory = "from-factory";

    public static bool IsFromFactory(SymbolNode callSite)
    {
        ArgumentNullException.ThrowIfNull(callSite);
        return callSite.MemberFlags == FromFactory;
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
