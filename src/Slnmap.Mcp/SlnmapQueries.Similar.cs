using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The methods, or the components, hooks and functions of the frontend, that do much the same as one: they use the same
/// methods, types and properties. No call leads from one
/// to the other, so neither an impact analysis nor a search for the name finds the second place a fix is due.
/// </summary>
public sealed partial class SlnmapQueries
{
    private const int SimilarRows = 3;

    /// <summary>With fewer uses than this in common, two methods look alike by chance.</summary>
    private const int SimilarUsesMin = 8;
    private const int SimilarCandidates = 25;

    /// <summary>1 is "uses exactly the same". Below this the pairs of a large solution stop being about the same thing.</summary>
    private const double SimilarScoreMin = 0.45;

    /// <summary>What more methods than this use ("SaveChangesAsync") says nothing about any of them.</summary>
    private const int CommonUse = 1500;

    private static RelationshipKind[] UseKindsOf(SymbolNode member) => IsFrontendKind(member.Kind)
        ? [RelationshipKind.Renders, RelationshipKind.UsesHook, RelationshipKind.Uses]
        : [RelationshipKind.Calls, RelationshipKind.References, RelationshipKind.Writes];

    private static bool CanBeSimilar(SymbolNode node) =>
        node.Kind is NodeKind.Method or NodeKind.FrontendComponent or NodeKind.FrontendHook or NodeKind.FrontendFunction;

    private async Task AppendSimilarAsync(StringBuilder builder, IReadOnlyList<SymbolNode> members, LineResolver source, CancellationToken cancellationToken)
    {
        foreach (var member in members.Where(CanBeSimilar))
        {
            var rows = new List<string>();
            foreach (var (method, shared, all) in await SimilarToAsync(member, cancellationToken).ConfigureAwait(false))
            {
                rows.Add($"{ShortName(method)}{LocationSuffix(method, source)} (shares {shared.ToString(CultureInfo.InvariantCulture)} of the {all.ToString(CultureInfo.InvariantCulture)} things it uses)");
            }

            if (rows.Count > 0)
            {
                builder.AppendLine($"Does much the same as {ShortName(member)}, so a fix or a new rule may be due there too: {string.Join("; ", rows)}");
            }
        }
    }

    private async Task<IReadOnlyList<(SymbolNode Method, int Shared, int All)>> SimilarToAsync(SymbolNode member, CancellationToken cancellationToken)
    {
        var kinds = UseKindsOf(member);
        var uses = await UsedByAsync([member.Id], kinds, cancellationToken).ConfigureAwait(false);
        if (!uses.TryGetValue(member.Id, out var mine) || mine.Count < SimilarUsesMin)
        {
            return [];
        }

        var users = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (user, use) in await _store.GetEdgeEndsAsync(mine, EdgeDirection.Incoming, kinds, cancellationToken).ConfigureAwait(false))
        {
            if (!users.TryGetValue(use, out var sources))
            {
                users[use] = sources = new HashSet<string>(StringComparer.Ordinal);
            }

            sources.Add(user);
        }

        // What few others use counts most.
        double total = 0;
        var found = new Dictionary<string, (double Weight, int Shared)>(StringComparer.Ordinal);
        foreach (var sources in users.Values)
        {
            double weight = 1 / (1 + Math.Log(sources.Count));
            total += weight;
            foreach (string id in sources.Count > CommonUse ? [] : sources)
            {
                var (sum, shared) = found.GetValueOrDefault(id);
                found[id] = (sum + weight, shared + 1);
            }
        }

        found.Remove(member.Id);
        var best = found.Where(static f => f.Value.Shared >= SimilarUsesMin)
            .OrderByDescending(static f => f.Value.Weight).ThenBy(static f => f.Key, StringComparer.Ordinal).Take(SimilarCandidates).Select(static f => f.Key).ToList();
        if (best.Count == 0)
        {
            return [];
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var theirs = await UsedByAsync(best, kinds, cancellationToken).ConfigureAwait(false);
        var alike = (await _store.GetNodesByIdsAsync(best, cancellationToken).ConfigureAwait(false))

            // One that calls the other is a part of it, and named above.
            .Where(m => CanBeSimilar(m) && m.FilePath is not null && !isTest(m) && !mine.Contains(m.Id) && !theirs[m.Id].Contains(member.Id))
            .Select(m => (Method: m, found[m.Id].Shared, All: theirs[m.Id].Count, Score: Math.Sqrt(found[m.Id].Weight / total * found[m.Id].Shared / theirs[m.Id].Count)))
            .Where(static m => m.Score >= SimilarScoreMin)
            .OrderByDescending(static m => m.Score).ThenBy(static m => m.Method.Fqn, StringComparer.Ordinal);

        // Who sends a request fills in what its handler reads: two ends of one thing.
        string? handled = (await RequestOfAsync(member, cancellationToken).ConfigureAwait(false))?.Id;
        var rows = new List<(SymbolNode Method, int Shared, int All)>();
        foreach (var other in alike)
        {
            if (rows.Count == SimilarRows)
            {
                break;
            }

            bool sendsToThis = handled is not null && theirs[other.Method.Id].Contains(handled);
            if (!sendsToThis && !(await RequestOfAsync(other.Method, cancellationToken).ConfigureAwait(false) is { } request && mine.Contains(request.Id)))
            {
                rows.Add((other.Method, other.Shared, other.All));
            }
        }

        return rows;
    }

    private async Task<Dictionary<string, HashSet<string>>> UsedByAsync(IReadOnlyCollection<string> ids, RelationshipKind[] kinds, CancellationToken cancellationToken)
    {
        var used = ids.ToDictionary(static id => id, static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (user, use) in await _store.GetEdgeEndsAsync(ids, EdgeDirection.Outgoing, kinds, cancellationToken).ConfigureAwait(false))
        {
            used[user].Add(use);
        }

        return used;
    }
}
