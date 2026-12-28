using Slnmap.Core.Graph;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>The unreferenced nodes the database gives, against the rule read off the whole graph.</summary>
public sealed class UnreferencedNodesTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> NoMeta = new Dictionary<string, string>();

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-unreferenced-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp cleaner will get it eventually.
        }
    }

    /// <summary>
    /// Types in types with members, and references of which most stay inside one of them: the case that needs more
    /// than a look at two of the nodes that refer to a symbol.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task SameAsTheWholeGraph(int seed)
    {
        var random = new Random(seed);
        var nodes = new List<SymbolNode>();
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        var graph = new CodeGraph();
        for (int i = 0; i < 400; i++)
        {
            var kind = i % 4 == 0 ? NodeKind.Class : i % 4 == 1 ? NodeKind.Property : NodeKind.Method;
            var node = SymbolNode.Create(kind, $"S{i}", $"N.S{i:D3}", "a.cs", new SourceSpan(i, i + 1)) with { Accessibility = i % 7 == 0 ? "Private" : "Public" };
            graph.AddNode(node);
            var types = nodes.Where(static n => n.Kind == NodeKind.Class).TakeLast(3).ToList();
            if (types.Count > 0 && random.Next(5) > 0)
            {
                var parent = types[random.Next(types.Count)];
                parents.Add(node.Id, parent.Id);
                graph.AddEdge(new RelationshipEdge(parent.Id, node.Id, RelationshipKind.Contains));
            }

            nodes.Add(node);
        }

        for (int i = 0; i < 700; i++)
        {
            var target = nodes[random.Next(nodes.Count)];
            var near = nodes.Where(n => IsIn(n.Id, target.Id, parents) || (parents.TryGetValue(target.Id, out string? p) && IsIn(n.Id, p, parents))).ToList();
            var source = random.Next(20) > 0 ? near[random.Next(near.Count)] : nodes[random.Next(nodes.Count)];
            graph.AddEdge(new RelationshipEdge(source.Id, target.Id, random.Next(2) == 0 ? RelationshipKind.Calls : RelationshipKind.References));
        }

        await using var store = new SqliteGraphStore(Path.Combine(_directory, "graph.db"));
        await store.SaveAsync(graph, [], NoMeta);

        NodeKind[] kinds = [NodeKind.Class, NodeKind.Method];
        var references = graph.Edges.Where(static e => e.Kind != RelationshipKind.Contains).ToList();
        var expected = nodes
            .Where(n => kinds.Contains(n.Kind) && n.Accessibility == "Public")
            .Where(n => !references.Any(e => IsIn(e.TargetId, n.Id, parents) && !IsIn(e.SourceId, n.Id, parents)))
            .Select(static n => n.Fqn).Order(StringComparer.Ordinal).ToList();

        var found = await store.GetUnreferencedNodesAsync(kinds, ["Public"]);
        Assert.Equal(expected, found.Select(static n => n.Fqn));

        // The case is in the test at all: unused, although something refers to it more than twice.
        Assert.Contains(found, n => references.Count(e => IsIn(e.TargetId, n.Id, parents)) > 2);
        Assert.NotEqual(nodes.Count(n => kinds.Contains(n.Kind) && n.Accessibility == "Public"), found.Count);
    }

    private static bool IsIn(string? id, string type, Dictionary<string, string> parents)
    {
        for (; id is not null; id = parents.GetValueOrDefault(id))
        {
            if (id == type)
            {
                return true;
            }
        }

        return false;
    }
}
