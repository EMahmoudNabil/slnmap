namespace Slnmap.Mcp;

/// <summary>
/// A route the frontend serves itself and hands on to the backend (a Next.js catch-all handler, a BFF, a dev
/// server's proxy): with <c>/bff=/api</c>, a call of <c>/bff/orders</c> is the endpoint <c>/api/orders</c>. What such
/// a handler does with the path is code that runs, so the user says it: <c>slnmap link --proxy "/bff=/api"</c>.
/// </summary>
public sealed record ProxyRoute
{
    private ProxyRoute(string from, string to)
    {
        From = from;
        To = to;
    }

    /// <summary>The start of the path the frontend calls, with a leading slash and none at the end.</summary>
    public string From { get; }

    /// <summary>What the backend gets in its place, written the same way; empty for its root.</summary>
    public string To { get; }

    /// <summary>
    /// Reads "/bff=/api"; null when the text is no pair, or its first half names no route. A ':' or '\' is in no route:
    /// that is a file path, which Git Bash on Windows makes of an argument with a leading slash.
    /// </summary>
    public static ProxyRoute? TryParse(string? text)
    {
        string[] sides = (text ?? string.Empty).Split('=');
        return sides.Length == 2 && text!.AsSpan().IndexOfAny(':', '\\') < 0 && Clean(sides[0]) is { Length: > 0 } from
            ? new ProxyRoute(from, Clean(sides[1]))
            : null;
    }

    /// <summary>The routes the last `slnmap link` was given, as <see cref="ToStored"/> wrote them.</summary>
    public static IReadOnlyList<ProxyRoute> FromStored(string? stored) =>
        [.. (stored ?? string.Empty).Split('\n').Select(TryParse).OfType<ProxyRoute>()];

    public static string ToStored(IEnumerable<ProxyRoute> routes) => string.Join('\n', routes);

    /// <summary>The path the backend gets for <paramref name="path"/>; null when this route does not serve it.</summary>
    public string? Apply(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string rooted = path.StartsWith('/') ? path : "/" + path;
        return rooted.StartsWith(From, StringComparison.OrdinalIgnoreCase) && (rooted.Length == From.Length || rooted[From.Length] is '/' or '?' or '#')
            ? To + rooted[From.Length..]
            : null;
    }

    public override string ToString() => $"{From}={To}";

    private static string Clean(string side) => side.Trim().Trim('/') is { Length: > 0 } route ? "/" + route : string.Empty;
}
