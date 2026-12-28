using System.Text.RegularExpressions;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

/// <summary>
/// What a frontend answers without the backend: the route handlers of a Next.js app (<c>app/api/session/route.ts</c>
/// with a <c>GET</c>) and the files in its <c>public</c> folder. A call of one of them has no endpoint and misses none.
/// </summary>
public sealed partial class FrontendServed
{
    /// <summary>The names under which a route file exports its handlers; <see cref="Of"/> needs the nodes with these names only.</summary>
    public static readonly IReadOnlyList<string> HandlerNames = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    public static readonly FrontendServed Nothing = new([]);

    private readonly IReadOnlyList<Handler> _handlers;

    private FrontendServed(IReadOnlyList<Handler> handlers) => _handlers = handlers;

    /// <param name="App">The folder of the app it is in, with a slash at the end, or empty: another app's handlers answer nothing here.</param>
    private sealed record Handler(string Fqn, string App, string Verb, string Route);

    public static FrontendServed Of(IEnumerable<SymbolNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var handlers = new List<Handler>();
        foreach (var node in nodes)
        {
            // A catch-all ("api/proxy/[...path]") hands on what it gets, so it says nothing about whether there is an answer.
            if (node.Kind is NodeKind.FrontendFunction or NodeKind.FrontendValue
                && HandlerNames.Contains(node.Name, StringComparer.Ordinal)
                && HandlerFile().Match(node.Fqn) is { Success: true } file
                && !file.Groups["route"].Value.Contains("[...", StringComparison.Ordinal))
            {
                handlers.Add(new Handler(node.Fqn, file.Groups["app"].Value, node.Name, RouteOf(file.Groups["route"].Value)));
            }
        }

        return new FrontendServed([.. handlers.OrderBy(static h => h.Fqn, StringComparer.Ordinal)]);
    }

    /// <summary>What answers a call: "src/app/api/session/route.ts#GET", "public/files/import.csv", or null.</summary>
    /// <param name="path">The path as the call has it, without a base address.</param>
    public string? AnswerTo(SymbolNode callSite, string verb, string path)
    {
        ArgumentNullException.ThrowIfNull(callSite);
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith('/'))
        {
            return null;
        }

        string file = FileOf(callSite);
        string asked = RouteTemplate.Normalize(path);
        return _handlers.FirstOrDefault(h => h.Verb == verb && file.StartsWith(h.App, StringComparison.Ordinal) && RouteTemplate.Matches(h.Route, asked))?.Fqn
            ?? (verb == "GET" ? PublicFile(callSite, file, path) : null);
    }

    /// <summary>The file of a <c>public</c> folder beside or above the calling code, up to the folder that was analyzed.</summary>
    private static string? PublicFile(SymbolNode callSite, string file, string path)
    {
        string wanted = path.Split('?', '#')[0];
        string stored = callSite.FilePath?.Replace('\\', '/') ?? string.Empty;
        if (!Path.HasExtension(wanted) || wanted.Contains('{', StringComparison.Ordinal) || wanted.Contains("..", StringComparison.Ordinal)
            || !stored.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string root = stored[..^file.Length];
        for (string folder = file; folder.Length > 0;)
        {
            int slash = folder.TrimEnd('/').LastIndexOf('/');
            folder = slash < 0 ? string.Empty : folder[..(slash + 1)];
            if (File.Exists(root + folder + "public" + wanted))
            {
                return "public" + wanted;
            }
        }

        return null;
    }

    /// <summary>"GET src/session.ts:3:9" → "src/session.ts".</summary>
    private static string FileOf(SymbolNode callSite)
    {
        string place = CallSiteIdentity.PlaceOf(callSite);
        place = place[(place.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        return PositionAtEnd().Replace(place, string.Empty);
    }

    /// <summary>"(shop)/api/sessions/[id]" → "/api/sessions/{id}": a group and a slot are folders only.</summary>
    private static string RouteOf(string folders) => RouteTemplate.Normalize("/" + string.Join('/', folders
        .Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Where(static f => f[0] is not ('(' or '@'))
        .Select(static f => f.StartsWith('[') && f.EndsWith(']') ? "{" + f[1..^1] + "}" : f)));

    [GeneratedRegex(@"^(?<app>(?:.+/)?)(?:src/)?app/(?<route>.*?/?)route\.[jt]sx?#")]
    private static partial Regex HandlerFile();

    [GeneratedRegex(@":\d+:\d+$")]
    private static partial Regex PositionAtEnd();
}
