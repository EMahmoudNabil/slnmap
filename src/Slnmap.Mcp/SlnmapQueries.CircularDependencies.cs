using System.Text;
using Slnmap.Core.Graph;

namespace Slnmap.Mcp;

/// <summary>One dependency cycle: the container path (first element repeated last), its hop count, and the crossing references along it.</summary>
public sealed record DependencyCycle(IReadOnlyList<string> Path, int Hops, int Weight);

public sealed partial class SlnmapQueries
{
    private const int CycleCap = 25;
    private const int CyclePathDisplayCap = 12;

    /// <summary>
    /// Detects dependency cycles between projects (scope=project) or namespaces (scope=namespace) over
    /// the derived container graph (cross-container References/Calls; Contains excluded). Each cycle is
    /// reported as a path chain, worst offenders (most crossing references) first, capped. An acyclic
    /// solution reports "0 cycles" — a real answer, not an empty one.
    /// </summary>
    public async Task<string> FindCircularDependenciesAsync(string scope, CancellationToken cancellationToken = default)
    {
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        string level = (scope ?? "project").Trim().ToLowerInvariant();
        if (level is not ("project" or "namespace"))
        {
            return "scope must be 'project' or 'namespace'.";
        }

        var containers = await _store.GetNodesByKindAsync(level == "project" ? NodeKind.Project : NodeKind.Namespace, cancellationToken).ConfigureAwait(false);
        int containerCount = containers.Count;
        IReadOnlyDictionary<(string From, string To), int> weights;
        int leftOut = 0;
        if (level == "project")
        {
            (weights, leftOut) = await CountProjectDependenciesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var namespaceOf = NamespaceOf(containers);
            weights = await _store.CountEdgesBetweenAsync(n => namespaceOf(n.Fqn), cancellationToken).ConfigureAwait(false);
        }

        var ranked = FindCycles(weights);
        string note = leftOut > 0 ? Environment.NewLine + LeftOutNote(leftOut) : string.Empty;

        var builder = new StringBuilder();
        if (ranked.Count == 0)
        {
            builder.AppendLine($"0 {level}-level dependency cycle(s) found ({containerCount} {level}(s), derived from cross-{level} references).");
            return builder.ToString().TrimEnd() + note;
        }

        builder.AppendLine($"{ranked.Count} {level}-level dependency cycle(s) found (scope={level}), worst first:");
        foreach (var cycle in ranked.Take(CycleCap))
        {
            builder.AppendLine($"  {FormatCyclePath(cycle.Path)} ({cycle.Hops} hops, {cycle.Weight} crossing refs)");
        }

        if (ranked.Count > CycleCap)
        {
            builder.AppendLine($"  {CycleCap}+ cycles, showing first {CycleCap}.");
        }

        return builder.ToString().TrimEnd() + note;
    }

    /// <summary>
    /// The cycles find_circular_dependencies reports, worst (most crossing references) first;
    /// <paramref name="level"/> is "project" or "namespace". Also the input of the `slnmap check`
    /// gate (v0.15.0), which is why the computation is separate from the rendering.
    /// </summary>
    public static IReadOnlyList<DependencyCycle> FindCycles(CodeGraph graph, string level)
    {
        // Both derivations reuse the file-path / fqn-prefix attribution the other tools use:
        // container edges are not stored, so this is computed, and the output says so.
        Func<SymbolNode, string?> containerOf;
        if (level == "project")
        {
            var attributor = ProjectAttributor.From(graph.Nodes.Where(n => n.Kind == NodeKind.Project));
            var shared = graph.Disclosures
                .Where(static d => d.Kind == DisclosureKinds.DeclaredInSeveralProjects)
                .Select(static d => d.Detail)
                .ToHashSet(StringComparer.Ordinal);
            containerOf = n => shared.Contains(n.Id) ? null : attributor.ProjectOf(n.FilePath);
        }
        else
        {
            var namespaceOf = NamespaceOf(graph.Nodes.Where(n => n.Kind == NodeKind.Namespace));
            containerOf = n => namespaceOf(n.Fqn);
        }

        var containers = graph.Nodes.ToDictionary(static n => n.Id, containerOf, StringComparer.Ordinal);
        var weights = new Dictionary<(string From, string To), int>();
        foreach (var edge in graph.Edges.Where(static e => e.Kind != RelationshipKind.Contains))
        {
            if (containers.GetValueOrDefault(edge.SourceId) is { } from
                && containers.GetValueOrDefault(edge.TargetId) is { } to
                && !string.Equals(from, to, StringComparison.Ordinal))
            {
                weights[(from, to)] = weights.GetValueOrDefault((from, to)) + 1;
            }
        }

        return FindCycles(weights);
    }

    /// <summary>One cycle per strongly connected group of containers, from the references counted between them.</summary>
    private static IReadOnlyList<DependencyCycle> FindCycles(IReadOnlyDictionary<(string From, string To), int> weights)
    {
        var adjacency = weights.Keys
            .GroupBy(static pair => pair.From, static pair => pair.To, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var cycles = new List<DependencyCycle>();
        foreach (var component in StronglyConnectedComponents(adjacency).Where(c => c.Count > 1))
        {
            var path = FindCycleWithin(component, adjacency);
            if (path.Count < 2)
            {
                continue;
            }

            int weight = 0;
            for (int i = 0; i < path.Count - 1; i++)
            {
                weight += weights.GetValueOrDefault((path[i], path[i + 1]));
            }

            cycles.Add(new DependencyCycle(path, path.Count - 1, weight));
        }

        return cycles.OrderByDescending(c => c.Weight).ThenByDescending(c => c.Hops).ToList();
    }

    /// <summary>
    /// Maps an FQN to the longest namespace that is a prefix of it on a dot boundary. Such a prefix is
    /// either the whole FQN or ends right before one of its dots, so checking those candidates
    /// longest-first against a set gives the same answer as scanning every namespace, in time
    /// proportional to the FQN, not the namespace count (v0.14.1).
    /// </summary>
    private static Func<string, string?> NamespaceOf(IEnumerable<SymbolNode> namespaceNodes)
    {
        var namespaces = namespaceNodes.Select(static n => n.Fqn).ToHashSet(StringComparer.Ordinal);
        return fqn =>
        {
            if (namespaces.Contains(fqn))
            {
                return fqn;
            }

            for (int dot = fqn.LastIndexOf('.'); dot > 0; dot = fqn.LastIndexOf('.', dot - 1))
            {
                string candidate = fqn[..dot];
                if (namespaces.Contains(candidate))
                {
                    return candidate;
                }
            }

            return null;
        };
    }

    /// <summary>Tarjan's strongly-connected-components over the small derived container graph.</summary>
    private static List<List<string>> StronglyConnectedComponents(Dictionary<string, HashSet<string>> adjacency)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var components = new List<List<string>>();
        int counter = 0;

        void StrongConnect(string v)
        {
            index[v] = counter;
            lowlink[v] = counter;
            counter++;
            stack.Push(v);
            onStack.Add(v);

            if (adjacency.TryGetValue(v, out var neighbors))
            {
                foreach (var w in neighbors)
                {
                    if (!index.ContainsKey(w))
                    {
                        StrongConnect(w);
                        lowlink[v] = Math.Min(lowlink[v], lowlink[w]);
                    }
                    else if (onStack.Contains(w))
                    {
                        lowlink[v] = Math.Min(lowlink[v], index[w]);
                    }
                }
            }

            if (lowlink[v] == index[v])
            {
                var component = new List<string>();
                string w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                }
                while (!string.Equals(w, v, StringComparison.Ordinal));
                components.Add(component);
            }
        }

        foreach (var node in adjacency.Keys)
        {
            if (!index.ContainsKey(node))
            {
                StrongConnect(node);
            }
        }

        return components;
    }

    /// <summary>Finds one concrete cycle within a strongly-connected component (guaranteed to exist).</summary>
    private static List<string> FindCycleWithin(List<string> component, Dictionary<string, HashSet<string>> adjacency)
    {
        var members = component.ToHashSet(StringComparer.Ordinal);
        string start = component.OrderBy(c => c, StringComparer.Ordinal).First();
        var result = new List<string>();

        bool Dfs(string current, List<string> path, HashSet<string> onPath)
        {
            if (!adjacency.TryGetValue(current, out var neighbors))
            {
                return false;
            }

            foreach (var next in neighbors.Where(members.Contains).OrderBy(n => n, StringComparer.Ordinal))
            {
                if (string.Equals(next, start, StringComparison.Ordinal) && path.Count >= 1)
                {
                    result.AddRange(path);
                    result.Add(start);
                    return true;
                }

                if (onPath.Add(next))
                {
                    path.Add(next);
                    if (Dfs(next, path, onPath))
                    {
                        return true;
                    }

                    path.RemoveAt(path.Count - 1);
                    onPath.Remove(next);
                }
            }

            return false;
        }

        Dfs(start, [start], new HashSet<string>(StringComparer.Ordinal) { start });
        return result;
    }

    private static string FormatCyclePath(IReadOnlyList<string> path)
    {
        if (path.Count <= CyclePathDisplayCap)
        {
            return string.Join(" -> ", path);
        }

        return string.Join(" -> ", path.Take(CyclePathDisplayCap)) + " -> ...";
    }
}
