using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>What <c>explain</c> says about rules that stand elsewhere: the status an exception goes out with, what the database refuses.</summary>
public sealed partial class SlnmapQueries
{
    private const int WrittenEntityCap = 6;
    private const string ModelSnapshot = "Microsoft.EntityFrameworkCore.Infrastructure.ModelSnapshot";

    /// <summary>Who turns an exception into an answer, by the framework types that do.</summary>
    private static readonly string[] ExceptionHandlers =
    [
        "Microsoft.AspNetCore.Diagnostics.IExceptionHandler", "Microsoft.AspNetCore.Mvc.Filters.ExceptionFilterAttribute",
        "Microsoft.AspNetCore.Mvc.Filters.IExceptionFilter", "Microsoft.AspNetCore.Mvc.Filters.IAsyncExceptionFilter", "Microsoft.AspNetCore.Http.IMiddleware",
    ];

    // ------------------------------------------------------------------------------ exceptions and statuses

    /// <summary>
    /// One line with the HTTP status of every exception these members, and the steps around every request, throw.
    /// Nothing when no class of this solution decides it: a status is never guessed.
    /// </summary>
    private async Task AppendStatusesAsync(
        StringBuilder builder, IReadOnlyList<SymbolNode> members, LineResolver source, CancellationToken cancellationToken, bool withSteps = true)
    {
        if (members.Count == 0)
        {
            return;
        }

        var steps = withSteps ? await PipelineStepsAsync(cancellationToken).ConfigureAwait(false) : [];
        var thrown = members.Concat(steps).SelectMany(m => ExceptionStatuses.ThrownBy(SourceLinesOf(m, source).Lines).Select(t => WithoutAlias(t, m, source))).ToList();
        if (thrown.Count == 0)
        {
            return;
        }

        var handlers = await ExceptionCasesAsync(source, cancellationToken).ConfigureAwait(false);
        if (handlers.Count == 0)
        {
            return;
        }

        var known = new List<string>();
        var unknown = new List<string>();
        foreach (string type in thrown.Distinct(StringComparer.Ordinal).OrderBy(ExceptionStatuses.LastPart, StringComparer.Ordinal))
        {
            var statuses = await StatusesOfAsync(handlers, type, cancellationToken).ConfigureAwait(false);
            string name = ExceptionStatuses.LastPart(type);
            if (statuses.Count > 0)
            {
                known.Add($"{name} {string.Join(" or ", statuses)}");
            }
            else
            {
                unknown.Add(name);
            }
        }

        string missing = unknown.Count > 0 ? $"{(known.Count > 0 ? "; " : string.Empty)}no case for {string.Join(", ", unknown.Distinct(StringComparer.Ordinal))}" : string.Empty;
        builder.AppendLine($"HTTP status of what is thrown, from {string.Join(", ", handlers.Select(h => h.Type.Name + LocationSuffix(h.Type, source)))}: "
            + string.Join(", ", known.Distinct(StringComparer.Ordinal)) + missing);
    }

    /// <summary>"using AppNotFound = App.Exceptions.NotFoundException;" in the member's file: the name it stands for.</summary>
    private static string WithoutAlias(string type, SymbolNode member, LineResolver source) =>
        !type.Contains('.', StringComparison.Ordinal) && member.FilePath is { } file && source.LinesOf(file) is { } lines
            && lines.Select(l => Regex.Match(l, $@"^\s*(global\s+)?using\s+{type}\s*=\s*(global::)?([\w.]+)\s*;", RegexOptions.CultureInvariant)).FirstOrDefault(static m => m.Success) is { } alias
            ? alias.Groups[3].Value
            : type;

    private async Task<List<(SymbolNode Type, IReadOnlyList<ExceptionStatuses.Case> Cases)>> ExceptionCasesAsync(LineResolver source, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        foreach (string handler in ExceptionHandlers)
        {
            ids.AddRange((await _store.FindExternalBaseUsesAsync(handler, cancellationToken).ConfigureAwait(false)).Select(static u => u.TypeId));
        }

        // A middleware needs no base: it has InvokeAsync(HttpContext).
        foreach (string name in new[] { "InvokeAsync", "Invoke" })
        {
            foreach (var method in (await _store.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false))
                .Where(static m => m.Kind == NodeKind.Method && m.Fqn.Contains("(Microsoft.AspNetCore.Http.HttpContext", StringComparison.Ordinal)))
            {
                ids.AddRange((await _store.GetNodesByFqnAsync(OwnerOf(method), cancellationToken).ConfigureAwait(false)).Select(static t => t.Id));
            }
        }

        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var types = (await _store.GetNodesByIdsAsync(ids.Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false)).Where(t => !isTest(t)).ToDictionary(static t => t.Id, StringComparer.Ordinal);
        return [.. ids.Distinct(StringComparer.Ordinal).Where(types.ContainsKey).Select(id => (types[id], ExceptionStatuses.Of(SourceLinesOf(types[id], source).Lines))).Where(static h => h.Item2.Count > 0)];
    }

    /// <summary>
    /// The status of an exception, or of the nearest exception it derives from that has a case. Where several classes
    /// decide it (each service of a solution has its own), the statuses of all of them: which one runs is not known here.
    /// </summary>
    private async Task<IReadOnlyList<int>> StatusesOfAsync(
        List<(SymbolNode Type, IReadOnlyList<ExceptionStatuses.Case> Cases)> handlers, string type, CancellationToken cancellationToken)
    {
        var next = new List<string> { type };
        for (int depth = 0; next.Count > 0 && depth < 8; depth++)
        {
            var statuses = handlers.SelectMany(h => next.SelectMany(n => ExceptionStatuses.StatusesOf(h.Cases, n))).Distinct().Order().ToList();
            if (statuses.Count > 0)
            {
                return statuses;
            }

            var bases = new List<string>();
            foreach (string name in next)
            {
                foreach (var node in (await _store.GetNodesByNameAsync(ExceptionStatuses.LastPart(name), cancellationToken).ConfigureAwait(false))
                    .Where(n => n.Kind == NodeKind.Class && (n.Fqn == name || n.Fqn.EndsWith("." + name, StringComparison.Ordinal))))
                {
                    bases.AddRange((await TargetsOfAsync(node.Id, [RelationshipKind.Inherits], cancellationToken).ConfigureAwait(false)).Select(static b => b.Fqn));
                    bases.AddRange((await _store.GetExternalBasesAsync(node.Id, cancellationToken).ConfigureAwait(false)).Select(static b => b.BaseFqn));
                }
            }

            next = [.. bases.Distinct(StringComparer.Ordinal)];
        }

        return [];
    }

    // ---------------------------------------------------------------------------------------- entity rules

    private Dictionary<string, List<string>>? _configurations;
    private IReadOnlyList<(SymbolNode Type, StoredModel Model)>? _models;

    /// <summary>The classes that configure an entity, "IEntityTypeConfiguration&lt;Order&gt;".</summary>
    private async Task<IReadOnlyList<SymbolNode>> ConfigurationsOfAsync(SymbolNode entity, CancellationToken cancellationToken)
    {
        // All at once: an answer asks for a dozen entities, and each lookup reads the whole list.
        _configurations ??= (await _store.FindExternalBaseUsesAsync(EntityConfiguration, cancellationToken).ConfigureAwait(false))
            .GroupBy(static u => u.ConstructedFqn is { } fqn && fqn.IndexOf('<', StringComparison.Ordinal) is var open and > 0 ? fqn[(open + 1)..^1] : string.Empty, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Select(static u => u.TypeId).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        return _configurations.TryGetValue(entity.Fqn, out var ids) ? await _store.GetNodesByIdsAsync(ids, cancellationToken).ConfigureAwait(false) : [];
    }

    /// <summary>The model of the last migration that knows an entity, with the class it stands in.</summary>
    private async Task<(SymbolNode Type, StoredModel Model)?> StoredModelOfAsync(string entity, CancellationToken cancellationToken)
    {
        if (_models is null)
        {
            var uses = await _store.FindExternalBaseUsesAsync(ModelSnapshot, cancellationToken).ConfigureAwait(false);
            _models = [.. (await _store.GetNodesByIdsAsync(uses.Select(static u => u.TypeId).Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false))
                .Where(static t => t.FilePath is not null).OrderBy(static t => t.Fqn, StringComparer.Ordinal)
                .Select(static t => (Type: t, Model: StoredModel.Read(t.FilePath!))).Where(static m => m.Model is not null).Select(static m => (m.Type, m.Model!))];
        }

        return _models.Where(m => m.Model.EntityOf(entity) is not null).Select(static m => ((SymbolNode, StoredModel)?)m).FirstOrDefault();
    }

    /// <summary>What is written about an entity in its configuration, without what the last migration adds.</summary>
    private async Task<EntityRules> WrittenRulesOfAsync(SymbolNode entity, LineResolver source, CancellationToken cancellationToken) =>
        (await ConfigurationsOfAsync(entity, cancellationToken).ConfigureAwait(false)).FirstOrDefault() is { } configuration
            ? EntityRules.Of(SourceLinesOf(configuration, source).Lines)
            : EntityRules.None;

    private async Task<string> RulesLineAsync(SymbolNode entity, LineResolver source, CancellationToken cancellationToken)
    {
        var written = await WrittenRulesOfAsync(entity, source, cancellationToken).ConfigureAwait(false);
        return ((await StoredModelOfAsync(entity.Fqn, cancellationToken).ConfigureAwait(false))?.Model.EntityOf(entity.Fqn) is { } stored ? written.With(stored) : written).OneLine();
    }

    /// <summary>
    /// The entities a member writes, with the rules of the database a write runs into: they are in another file
    /// than the handler, and a handler that breaks one compiles.
    /// </summary>
    private async Task AppendRulesOfWrittenAsync(StringBuilder builder, IReadOnlyList<SymbolNode> members, LineResolver source, CancellationToken cancellationToken)
    {
        var written = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            foreach (var target in await TargetsOfAsync(member.Id, [RelationshipKind.Writes], cancellationToken).ConfigureAwait(false))
            {
                // A property of the entity, or the set it is added to and removed from.
                string? set = DbSetOf(target, source);
                foreach (var type in set is null
                    ? await _store.GetNodesByFqnAsync(OwnerOf(target), cancellationToken).ConfigureAwait(false)
                    : (await TargetsOfAsync(target.Id, [RelationshipKind.References], cancellationToken).ConfigureAwait(false)).Where(t => t.Name == set))
                {
                    written.TryAdd(type.Id, type);
                }
            }
        }

        var rows = new List<string>();
        var without = new List<string>();
        foreach (var entity in written.Values.Where(static t => IsTypeKind(t.Kind)).OrderBy(static t => t.Name, StringComparer.Ordinal))
        {
            if (await RulesLineAsync(entity, source, cancellationToken).ConfigureAwait(false) is { Length: > 0 } rules)
            {
                var place = (await ConfigurationsOfAsync(entity, cancellationToken).ConfigureAwait(false)).FirstOrDefault() ?? entity;
                rows.Add($"  {entity.Name}{LocationSuffix(place, source)}: {rules}");
            }
            else if (await StoredModelOfAsync(entity.Fqn, cancellationToken).ConfigureAwait(false) is not null
                || (await ConfigurationsOfAsync(entity, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                without.Add(entity.Name);
            }
        }

        string none = $"no unique index, row version, check or filter found for {ShortList(without, WrittenNameCap)}";
        if (rows.Count == 0)
        {
            if (without.Count > 0)
            {
                builder.AppendLine($"Rules of the entities it writes: {none}.");
            }

            return;
        }

        builder.AppendLine($"Rules of the entities it writes ({rows.Count}); explain of an entity adds what its delete does to others:");
        foreach (string row in rows.Take(WrittenEntityCap))
        {
            builder.AppendLine(row);
        }

        AppendMore(builder, rows.Count, WrittenEntityCap);
        if (without.Count > 0)
        {
            builder.AppendLine($"  {none}");
        }
    }

    /// <summary>One entity that points to another one: the properties that do, and what a delete of the other does to it.</summary>
    private sealed record Holder(string Fqn, IReadOnlyList<string> Members, SymbolNode? Place, string OnDelete);

    /// <summary>
    /// The entities with a foreign key to <paramref name="entity"/>. With a migration in the solution these are the keys
    /// of the database; <paramref name="byName"/>, the properties that look like one, only fill in what no migration has.
    /// </summary>
    private async Task<IReadOnlyList<Holder>> HoldersOfAsync(
        SymbolNode entity, IReadOnlyList<IGrouping<string, SymbolNode>> byName, StoredModel? model, LineResolver source, CancellationToken cancellationToken)
    {
        var own = await WrittenRulesOfAsync(entity, source, cancellationToken).ConfigureAwait(false);
        var stored = (model?.PointingTo(entity.Fqn) ?? []).GroupBy(static r => r.Dependent, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);
        var named = byName.ToDictionary(static g => g.Key, static g => g.OrderBy(static p => p.Span?.Start ?? 0).ToList(), StringComparer.Ordinal);
        var holders = new List<Holder>();
        foreach (string fqn in stored.Keys.Union(named.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var type = (await _store.GetNodesByFqnAsync(fqn, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            var properties = named.GetValueOrDefault(fqn) ?? [];
            var relations = stored.GetValueOrDefault(fqn);
            var members = relations?.SelectMany(static r => r.Navigation is { } n ? r.Keys.Append(n) : r.Keys).Distinct(StringComparer.Ordinal).ToList()
                ?? [.. properties.Select(static p => p.Name)];
            var rules = await WrittenRelationsAsync(
                entity, own, fqn, type is null ? EntityRules.None : await WrittenRulesOfAsync(type, source, cancellationToken).ConfigureAwait(false),
                members, cancellationToken).ConfigureAwait(false);
            if (relations is not null)
            {
                var place = properties.FirstOrDefault(p => members.Contains(p.Name));
                for (int i = 0; place is null && i < members.Count; i++)
                {
                    place = (await _store.GetNodesByFqnAsync($"{fqn}.{members[i]}", cancellationToken).ConfigureAwait(false)).FirstOrDefault();
                }

                holders.Add(new Holder(fqn, members, place ?? type, OnDeleteText(relations.Select(r => (r.Keys, AsStored(r, rules))))));
                continue;
            }

            if (rules.Count > 0 && rules.All(static r => r.Fits == false))
            {
                continue;
            }

            string onDelete = OnDeleteText(rules.Where(static r => r.Fits == true && r.OnDelete is not null).Select(static r => (r.Keys, r.OnDelete!)));
            if (model?.EntityOf(fqn) is { } known)
            {
                // The name fits and the key goes elsewhere, or the key is on the other side of a one-to-one.
                if (known.Relations.Any(r => r.Keys.Any(members.Contains) || (r.Navigation is { } n && members.Contains(n)))
                    || !members.Contains(entity.Name + "Id"))
                {
                    continue;
                }

                onDelete = onDelete.Length > 0 ? onDelete + " (written, not in the last migration)" : " -> no foreign key";
            }

            holders.Add(new Holder(fqn, members, properties[0], onDelete));
        }

        return holders;
    }

    /// <summary>A relationship a configuration writes, from the side that has the key.</summary>
    /// <param name="Fits">Whether it is between the two entities asked about; null when the code does not show it.</param>
    private sealed record WrittenRelation(string Navigation, IReadOnlyList<string> Keys, string? OnDelete, bool? Fits);

    /// <summary>
    /// The relationships in both configurations that use one of <paramref name="members"/> of <paramref name="holder"/>: either side can
    /// write it. The names are not enough, every entity of a tenant has the same "TenantId": the type of the property counts.
    /// </summary>
    private async Task<List<WrittenRelation>> WrittenRelationsAsync(
        SymbolNode entity, EntityRules own, string holder, EntityRules holders, IReadOnlyList<string> members, CancellationToken cancellationToken)
    {
        var written = new List<WrittenRelation>();
        bool Uses(string navigation, IReadOnlyList<string> keys) => members.Contains(navigation) || keys.Any(members.Contains);
        foreach (var r in holders.Relations.Where(r => !r.IsPrincipal && (r.Holder is null || r.Holder == ShortNameOf(holder)) && Uses(r.Here, r.Keys)))
        {
            written.Add(new WrittenRelation(r.Here, r.Keys, r.OnDelete, await LeadsToAsync(holder, r, entity.Fqn, cancellationToken).ConfigureAwait(false)));
        }

        foreach (var r in own.Relations.Where(r => (r.IsPrincipal || r.Holder == ShortNameOf(holder)) && Uses(r.There, r.Keys)))
        {
            if (await LeadsToAsync(entity.Fqn, r, holder, cancellationToken).ConfigureAwait(false) == true)
            {
                written.Add(new WrittenRelation(r.There, r.Keys, r.OnDelete, true));
            }
        }

        return written;
    }

    private readonly Dictionary<string, HashSet<string>> _navigations = new(StringComparer.Ordinal);

    private async Task<bool?> LeadsToAsync(string owner, EntityRules.Relation relation, string target, CancellationToken cancellationToken)
    {
        if (relation.Other is { } other)
        {
            return ExceptionStatuses.LastPart(other) == ShortNameOf(target);
        }

        string property = $"{owner}.{relation.Here}";
        if (!_navigations.TryGetValue(property, out var types))
        {
            types = _navigations[property] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in relation.Here.Length == 0 ? [] : await _store.GetNodesByFqnAsync(property, cancellationToken).ConfigureAwait(false))
            {
                types.UnionWith((await TargetsOfAsync(node.Id, [RelationshipKind.References], cancellationToken).ConfigureAwait(false)).Select(static n => n.Fqn));
            }
        }

        return types.Count == 0 ? null : types.Contains(target);
    }

    /// <summary>What the database has; when the code meanwhile says something else, both.</summary>
    private static string AsStored(StoredModel.Relation relation, List<WrittenRelation> written)
    {
        var said = written.Where(w => w.Fits == true && (w.Keys.Count > 0 ? w.Keys.SequenceEqual(relation.Keys, StringComparer.Ordinal) : w.Navigation == relation.Navigation))
            .Select(static w => w.OnDelete).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return said.Count == 0 || said.Contains(relation.OnDelete) ? relation.OnDelete : $"{relation.OnDelete} in the last migration, {string.Join(" and ", said)} written";
    }

    private static string OnDeleteText(IEnumerable<(IReadOnlyList<string> Keys, string OnDelete)> rules)
    {
        var rows = rules.GroupBy(static r => string.Join(", ", r.Keys), static r => r.OnDelete, StringComparer.Ordinal)
            .Select(static g => (Keys: g.Key, OnDelete: string.Join(" and ", g.Distinct(StringComparer.Ordinal)))).ToList();
        return rows.Select(static r => r.OnDelete).Distinct(StringComparer.Ordinal).Count() switch
        {
            0 => string.Empty,
            1 => $" -> {rows[0].OnDelete}",
            _ => $" -> {string.Join(", ", rows.Select(static r => $"{r.OnDelete} ({r.Keys})"))}",
        };
    }

    private static readonly (string Name, string Means)[] DeleteBehaviors =
    [
        ("Cascade", "deleted with it"), ("Restrict", "its delete fails while one is there"), ("NoAction", "its delete fails while one is there"),
        ("SetNull", "the key is emptied"), ("ClientSetNull", "the key is emptied when the row is loaded, else its delete fails"), ("ClientCascade", "deleted with it when loaded, else its delete fails"),
        ("ClientNoAction", "nothing is done, the database decides"),
    ];

    /// <summary>What the behaviors named in the rows mean, once, and where they are from.</summary>
    private static string MeaningOf(IReadOnlyCollection<string> onDelete, SymbolNode? snapshot, LineResolver source)
    {
        var used = DeleteBehaviors.Where(b => onDelete.Any(r => Regex.IsMatch(r, $@"\b{b.Name}\b", RegexOptions.CultureInvariant))).ToList();
        string from = snapshot is null ? string.Empty : $", from the last migration ({snapshot.Name}{LocationSuffix(snapshot, source)})";
        string twice = onDelete.Any(static r => r.Contains(" and ", StringComparison.Ordinal)) ? " Two rules for one key: the configuration applied last holds." : string.Empty;
        string without = onDelete.Any(static r => r.Length == 0) ? " A row without one has no rule written in a configuration." : string.Empty;
        return used.Count == 0 ? string.Empty : $"On delete{from}: {string.Join("; ", used.Select(static b => $"{b.Name} = {b.Means}"))}.{twice}{without}";
    }
}
