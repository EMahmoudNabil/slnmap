using System.Globalization;
using System.Text;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// By-convention mapping candidates (schema v3): a Mapster or AutoMapper mapping from S to D fills
/// D's members from S's same-name members at runtime, with no code reference between the two — so
/// the walk over edges never reaches them. For a property or field of S, impact_analysis and
/// find_usages append them in a section of their own, labelled as inferred, never mixed into (or
/// counted with) the real references.
/// </summary>
public sealed partial class SlnmapQueries
{
    private const int ConventionMappingCap = 25;

    /// <summary>The schema version that added the <c>mapping_pairs</c> table.</summary>
    private const int MappingPairsSchemaVersion = 3;

    /// <summary>
    /// One destination member a mapping may fill from <paramref name="SourceMember"/> by name, with
    /// every site mapping that source type onto that destination type — registrations first.
    /// <paramref name="ConfiguredBy"/> is set when a registration of the pair configures the
    /// destination member explicitly (<paramref name="Verb"/>: map or ignore), so the convention
    /// does not fill it.
    /// </summary>
    private sealed record ConventionMapping(
        SymbolNode SourceMember,
        string DestinationMember,
        IReadOnlyList<MappingPair> Sites,
        MappingPair? ConfiguredBy,
        string? Verb);

    /// <summary>
    /// The impact_analysis section: destination members a mapper may fill from the target by name.
    /// Empty when the target is not a property or field, or nothing maps its type.
    /// </summary>
    private async Task<string> ConventionMappingSectionAsync(IReadOnlyList<SymbolNode> targets, CancellationToken cancellationToken)
    {
        if (await ConventionMappingsAsync(targets, cancellationToken).ConfigureAwait(false) is not { } outcome)
        {
            return string.Empty;
        }

        if (outcome.Note is { } note)
        {
            return note;
        }

        var listed = outcome.Mappings.Where(static m => m.ConfiguredBy is null).ToList();
        var builder = new StringBuilder();
        var resolver = new LineResolver();
        if (listed.Count > 0)
        {
            builder.AppendLine(
                $"Possible by-convention mappings ({listed.Count}) — INFERRED, not code references, not counted above: "
                + "a mapper may fill these destination members from the changed member because the names match "
                + "(case-insensitively). Verify before relying on them:");
            foreach (var mapping in listed.Take(ConventionMappingCap))
            {
                var site = mapping.Sites[0];
                string more = mapping.Sites.Count > 1 ? $"; +{mapping.Sites.Count - 1} more site(s), find_usages lists them" : string.Empty;
                builder.AppendLine(
                    $"  [inferred] {mapping.DestinationMember} — possible by-convention mapping ({DescribeSite(site)} at {SiteLocation(site, resolver)}{more})");
            }

            if (listed.Count > ConventionMappingCap)
            {
                builder.AppendLine($"  ...and {listed.Count - ConventionMappingCap} more.");
            }
        }

        AppendExplicitlyConfigured(builder, outcome.Mappings, resolver);
        return builder.ToString();
    }

    /// <summary>
    /// The find_usages section: the mapping sites that may read the target by name, each with the
    /// destination member it may fill. Empty when the target is not a property or field, or
    /// nothing maps its type.
    /// </summary>
    private async Task<string> ConventionUsageSectionAsync(IReadOnlyList<SymbolNode> targets, CancellationToken cancellationToken)
    {
        if (await ConventionMappingsAsync(targets, cancellationToken).ConfigureAwait(false) is not { } outcome)
        {
            return string.Empty;
        }

        if (outcome.Note is { } note)
        {
            return note;
        }

        var sites = outcome.Mappings
            .Where(static m => m.ConfiguredBy is null)
            .SelectMany(static m => m.Sites.Select(site => (Mapping: m, Site: site)))
            .ToList();
        var builder = new StringBuilder();
        var resolver = new LineResolver();
        if (sites.Count > 0)
        {
            var callers = (await _store.GetNodesByIdsAsync(
                    sites.Select(static s => s.Site.CallerId).OfType<string>(), cancellationToken).ConfigureAwait(false))
                .ToDictionary(static n => n.Id, StringComparer.Ordinal);
            builder.AppendLine(
                $"Possible by-convention reads ({sites.Count} site(s)) — INFERRED, not code references, not counted above: "
                + "a mapper may read this member by name to fill a same-named destination member. Verify before relying on them:");
            foreach (var (mapping, site) in sites.Take(ConventionMappingCap))
            {
                string caller = site.CallerId is { } id && callers.TryGetValue(id, out var node)
                    ? $"[{node.Kind}] {node.Fqn}"
                    : "(no enclosing member)";
                builder.AppendLine(
                    $"  [inferred] {caller} — {SiteLocation(site, resolver)} — {DescribeSite(site)} → {mapping.DestinationMember}");
            }

            if (sites.Count > ConventionMappingCap)
            {
                builder.AppendLine($"  ...and {sites.Count - ConventionMappingCap} more.");
            }
        }

        AppendExplicitlyConfigured(builder, outcome.Mappings, resolver);
        return builder.ToString();
    }

    /// <summary>
    /// The destination members configured explicitly in the mapping (so not filled by name), named
    /// rather than silently dropped.
    /// </summary>
    private static void AppendExplicitlyConfigured(StringBuilder builder, IReadOnlyList<ConventionMapping> mappings, LineResolver resolver)
    {
        var configured = mappings.Where(static m => m.ConfiguredBy is not null).ToList();
        if (configured.Count == 0)
        {
            return;
        }

        builder.AppendLine("Not listed as by-convention — the mapping configures these destination members explicitly:");
        foreach (var mapping in configured.Take(ConventionMappingCap))
        {
            var site = mapping.ConfiguredBy!;
            string how = mapping.Verb == MappingConfiguredMembers.Ignore ? "explicitly ignored" : "explicitly mapped";
            builder.AppendLine($"  {mapping.DestinationMember} — {how} in {DescribeSite(site)} at {SiteLocation(site, resolver)}");
        }

        if (configured.Count > ConventionMappingCap)
        {
            builder.AppendLine($"  ...and {configured.Count - ConventionMappingCap} more.");
        }
    }

    /// <summary>
    /// The by-convention mapping candidates for the property/field targets: null when no target is
    /// a property or field (no section at all); a note instead of mappings when the graph predates
    /// the mapping table.
    /// </summary>
    private async Task<(IReadOnlyList<ConventionMapping> Mappings, string? Note)?> ConventionMappingsAsync(
        IReadOnlyList<SymbolNode> targets,
        CancellationToken cancellationToken)
    {
        var members = targets.Where(static t => t.Kind is NodeKind.Property or NodeKind.Field).ToList();
        if (members.Count == 0)
        {
            return null;
        }

        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (!meta.TryGetValue(MetaKeys.SchemaVersion, out var schema)
            || !int.TryParse(schema, NumberStyles.Integer, CultureInfo.InvariantCulture, out int schemaVersion)
            || schemaVersion < MappingPairsSchemaVersion)
        {
            return ([], $"note: this graph predates by-convention mapping detection (schema {schema ?? "unknown"}) — re-run "
                + "'slnmap analyze' with this slnmap version to also list the DTO members a mapper (Mapster, AutoMapper) "
                + "may fill from this member by name.\n");
        }

        var mappings = new List<ConventionMapping>();
        foreach (var member in members)
        {
            var containerEdges = await _store.GetEdgesAsync(member.Id, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
            var containers = await _store.GetNodesByIdsAsync(containerEdges.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false);
            if (containers.FirstOrDefault(static c => c.Kind is NodeKind.Class or NodeKind.Record or NodeKind.Struct) is not { } owner)
            {
                continue;
            }

            var pairs = await _store.GetMappingPairsFromTypeAsync(owner.Id, cancellationToken).ConfigureAwait(false);
            foreach (var group in pairs.GroupBy(static p => (p.SourceFqn, p.DestinationFqn)))
            {
                // Every site of one pair sees the same destination type; the first that has the name decides its spelling.
                string? destinationMember = group
                    .Select(p => MappingDestinationMembers.Find(p.DestinationMembers, member.Name))
                    .FirstOrDefault(static m => m is not null);
                if (destinationMember is null)
                {
                    continue;
                }

                // A registration that configures the member explicitly applies to every site of the
                // pair: Adapt/ProjectToType use the registered configuration.
                MappingPair? configuredBy = null;
                string? verb = null;
                foreach (var pair in group)
                {
                    if (MappingConfiguredMembers.VerbFor(pair.ConfiguredMembers, destinationMember) is { } found)
                    {
                        (configuredBy, verb) = (pair, found);
                        break;
                    }
                }

                var sites = group
                    .OrderBy(static p => IsRegistration(p.Kind) ? 0 : 1)
                    .ThenBy(static p => p.FilePath, StringComparer.Ordinal)
                    .ThenBy(static p => p.SpanStart)
                    .ToList();
                mappings.Add(new ConventionMapping(member, $"{group.Key.DestinationFqn}.{destinationMember}", sites, configuredBy, verb));
            }
        }

        return (mappings
            .OrderBy(static m => m.DestinationMember, StringComparer.Ordinal)
            .ThenBy(static m => m.Sites[0].SourceFqn, StringComparer.Ordinal)
            .ToList(), null);
    }

    private static bool IsRegistration(string kind) => kind is MappingPairKinds.MapsterNewConfig or MappingPairKinds.MapsterForType
        or MappingPairKinds.AutoMapperCreateMap or MappingPairKinds.AutoMapperReverseMap;

    private static string DescribeSite(MappingPair site) =>
        MappingPairKinds.Describe(site.Kind, ShortTypeName(site.SourceFqn), ShortTypeName(site.DestinationFqn));

    private static string SiteLocation(MappingPair site, LineResolver resolver) =>
        $"{site.FilePath}:{resolver.LineOf(site.FilePath, site.SpanStart)}";

    /// <summary>A type FQN without its namespace or containing types: <c>Demo.Orders.OrderDto</c> → <c>OrderDto</c>.</summary>
    private static string ShortTypeName(string fqn)
    {
        int depth = 0;
        for (int i = fqn.Length - 1; i >= 0; i--)
        {
            switch (fqn[i])
            {
                case '>':
                    depth++;
                    break;
                case '<':
                    depth--;
                    break;
                case '.' when depth == 0:
                    return fqn[(i + 1)..];
            }
        }

        return fqn;
    }
}
