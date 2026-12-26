using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>Who changes a value, apart from who only reads it.</summary>
public sealed partial class SlnmapQueries
{
    private const int WriterRowCap = 25;
    private const int WrittenNameCap = 6;

    /// <summary>The first write of each member that changes one of these properties or fields, by the id of that member.</summary>
    private async Task<IReadOnlyDictionary<string, RelationshipEdge>> WritesToAsync(IEnumerable<SymbolNode> targets, CancellationToken cancellationToken)
    {
        var writes = new Dictionary<string, RelationshipEdge>(StringComparer.Ordinal);
        foreach (var target in targets.Where(static t => t.Kind is NodeKind.Property or NodeKind.Field))
        {
            foreach (var edge in await _store.GetEdgesAsync(target.Id, EdgeDirection.Incoming, RelationshipKind.Writes, cancellationToken).ConfigureAwait(false))
            {
                writes.TryAdd(edge.SourceId, edge);
            }
        }

        return writes;
    }

    /// <summary>For a property or field: every production member that changes it, with the line.</summary>
    private async Task AppendWritersAsync(StringBuilder builder, SymbolNode symbol, LineResolver source, CancellationToken cancellationToken)
    {
        // "record Order(string Status)": the constructor sets it, and no caller writes the name.
        if (symbol.Kind == NodeKind.Property && SourceLinesOf(symbol, source).Lines is { Count: > 0 } declared
            && !declared.Any(static l => l.Text.Contains('{') || l.Text.Contains("=>", StringComparison.Ordinal)))
        {
            builder.AppendLine($"Set by every call of the constructor of {ShortNameOf(OwnerOf(symbol))}, which it is a parameter of: find_usages of that type lists them.");
        }

        var writes = await WritesToAsync([symbol], cancellationToken).ConfigureAwait(false);
        if (writes.Count == 0)
        {
            return;
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var writers = (await _store.GetNodesByIdsAsync(writes.Keys, cancellationToken).ConfigureAwait(false))
            .Where(w => !isTest(w)).OrderBy(static w => w.FilePath, StringComparer.Ordinal).ThenBy(static w => w.Fqn, StringComparer.Ordinal).ToList();
        builder.AppendLine($"Changed by ({writers.Count}), tests left out; find_usages also lists who reads it:");
        foreach (var writer in writers.Take(WriterRowCap))
        {
            builder.AppendLine(CodeRow(writer, writes[writer.Id].Location, string.Empty, source));
        }

        AppendMore(builder, writers.Count, WriterRowCap);
    }

    private static string ShortNameOf(string fqn) => fqn[(fqn.LastIndexOf('.') + 1)..];

    /// <summary>For an entity: every production member that sets one of its properties, or adds to or removes from its DbSet.</summary>
    private async Task AppendChangersAsync(
        StringBuilder builder, SymbolNode entity, IReadOnlyList<SymbolNode> sets, LineResolver source, Func<SymbolNode, bool> isTest, CancellationToken cancellationToken)
    {
        var changed = new Dictionary<string, List<(string Name, RelationshipEdge Edge)>>(StringComparer.Ordinal);
        var properties = (await MembersOfAsync(entity.Id, cancellationToken).ConfigureAwait(false)).Where(static m => m.Kind == NodeKind.Property);
        foreach (var (target, name) in properties.Select(static p => (p, p.Name)).Concat(sets.Select(static s => (s, "adds or removes rows"))))
        {
            foreach (var (writer, edge) in await WritesToAsync([target], cancellationToken).ConfigureAwait(false))
            {
                if (!changed.TryGetValue(writer, out var names))
                {
                    changed[writer] = names = [];
                }

                if (names.All(n => n.Name != name))
                {
                    names.Add((name, edge));
                }
            }
        }

        var writers = (await _store.GetNodesByIdsAsync(changed.Keys, cancellationToken).ConfigureAwait(false))
            .Where(w => !isTest(w)).OrderBy(static w => w.FilePath, StringComparer.Ordinal).ThenBy(static w => w.Fqn, StringComparer.Ordinal).ToList();
        if (writers.Count == 0)
        {
            return;
        }

        builder.AppendLine($"Changed by ({writers.Count}), tests left out:");
        foreach (var writer in writers.Take(WriterRowCap))
        {
            var names = changed[writer.Id].OrderBy(static n => n.Edge.Location?.SpanStart ?? 0).ToList();
            string place = names[0].Edge.Location is { } at ? $"{at.FilePath}:{source.LineOf(at.FilePath, at.SpanStart)}" : writer.FilePath ?? string.Empty;
            builder.AppendLine($"  {place} {ShortName(writer)}: {ShortList([.. names.Select(static n => n.Name)], WrittenNameCap)}");
        }

        AppendMore(builder, writers.Count, WriterRowCap);
    }
}
