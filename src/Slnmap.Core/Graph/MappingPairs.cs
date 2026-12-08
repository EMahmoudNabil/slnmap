namespace Slnmap.Core.Graph;

/// <summary>
/// An object-mapper call that maps one source type onto one destination type (schema v3) — a
/// Mapster <c>TypeAdapterConfig&lt;S, D&gt;.NewConfig()</c>, <c>config.NewConfig&lt;S, D&gt;()</c>,
/// <c>s.Adapt&lt;D&gt;()</c> or <c>query.ProjectToType&lt;D&gt;()</c>, or an AutoMapper
/// <c>CreateMap&lt;S, D&gt;()</c>. Such a mapper fills the destination's members from the source's
/// members with the same name at runtime, with no code reference between the two members — so the
/// graph has no edge for it. The pair is recorded as a fact instead, read from the semantic model
/// (never from text), and impact_analysis/find_usages list the same-name destination members as
/// inferred candidates, apart from the real dependents. Owned by the file holding the call.
/// </summary>
/// <param name="SourceFqn">FQN of the source type (as a node FQN: the original definition).</param>
/// <param name="DestinationFqn">FQN of the destination type (as a node FQN: the original definition).</param>
/// <param name="Kind">How the pair was expressed — one of <see cref="MappingPairKinds"/>.</param>
/// <param name="CallerId">Node id of the member containing the call, when there is one.</param>
/// <param name="DestinationMembers">
/// The destination members a by-name mapper can fill — public instance properties that have a setter
/// (<c>set</c> or <c>init</c>, so positional record parameters count) and public writable fields,
/// inherited ones included — comma-separated, in declaration order. Read from the destination's
/// symbol at the call, because a positional record's properties have no node unless something
/// references them, and that is exactly the DTO member nothing references. See
/// <see cref="MappingDestinationMembers"/>.
/// </param>
/// <param name="ConfiguredMembers">
/// Destination members the same fluent chain configures explicitly (<c>.Map(d =&gt; d.X, ...)</c>,
/// <c>.Ignore(d =&gt; d.X)</c>, <c>.ForMember(d =&gt; d.X, o =&gt; o.Ignore())</c>, ...), so the
/// by-name convention does not fill them; null when there are none. See
/// <see cref="MappingConfiguredMembers"/> for the format.
/// </param>
public sealed record MappingPair(
    string SourceFqn,
    string DestinationFqn,
    string Kind,
    string? CallerId,
    string FilePath,
    int SpanStart,
    string DestinationMembers,
    string? ConfiguredMembers = null) : IFileOwnedFact;

/// <summary>The <see cref="MappingPair.DestinationMembers"/> format: member names joined by <c>','</c>.</summary>
public static class MappingDestinationMembers
{
    public static string Format(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return string.Join(',', names);
    }

    /// <summary>
    /// The destination member a mapper matches to a source member named <paramref name="name"/>
    /// (case-insensitively, the mappers' default), as the destination declares it; null when none.
    /// </summary>
    public static string? Find(string destinationMembers, string name)
    {
        ArgumentNullException.ThrowIfNull(destinationMembers);
        foreach (string member in destinationMembers.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(member, name, StringComparison.OrdinalIgnoreCase))
            {
                return member;
            }
        }

        return null;
    }
}

/// <summary>The recognized <see cref="MappingPair.Kind"/> values.</summary>
public static class MappingPairKinds
{
    /// <summary>Mapster <c>TypeAdapterConfig&lt;S, D&gt;.NewConfig()</c> or <c>config.NewConfig&lt;S, D&gt;()</c>.</summary>
    public const string MapsterNewConfig = "mapster-newconfig";

    /// <summary>Mapster <c>TypeAdapterConfig&lt;S, D&gt;.ForType()</c> or <c>config.ForType&lt;S, D&gt;()</c>.</summary>
    public const string MapsterForType = "mapster-fortype";

    /// <summary>Mapster <c>s.Adapt&lt;D&gt;()</c> / <c>s.Adapt&lt;S, D&gt;()</c> / <c>s.Adapt(d)</c> (collections map element-wise).</summary>
    public const string MapsterAdapt = "mapster-adapt";

    /// <summary>Mapster <c>query.ProjectToType&lt;D&gt;()</c> on an <c>IQueryable&lt;S&gt;</c>.</summary>
    public const string MapsterProjectToType = "mapster-projecttotype";

    /// <summary>AutoMapper <c>CreateMap&lt;S, D&gt;()</c>.</summary>
    public const string AutoMapperCreateMap = "automapper-createmap";

    /// <summary>AutoMapper <c>CreateMap&lt;D, S&gt;().ReverseMap()</c> — recorded as the reverse pair (S → D).</summary>
    public const string AutoMapperReverseMap = "automapper-reversemap";

    /// <summary>How a kind reads in tool output, e.g. <c>"Mapster NewConfig&lt;Order, OrderDto&gt;"</c>.</summary>
    public static string Describe(string kind, string sourceName, string destinationName) => kind switch
    {
        MapsterNewConfig => $"Mapster NewConfig<{sourceName}, {destinationName}>",
        MapsterForType => $"Mapster ForType<{sourceName}, {destinationName}>",
        MapsterAdapt => $"Mapster {sourceName}.Adapt<{destinationName}>",
        MapsterProjectToType => $"Mapster IQueryable<{sourceName}>.ProjectToType<{destinationName}>",
        AutoMapperCreateMap => $"AutoMapper CreateMap<{sourceName}, {destinationName}>",
        AutoMapperReverseMap => $"AutoMapper CreateMap<{destinationName}, {sourceName}>.ReverseMap",
        _ => $"{kind} {sourceName} -> {destinationName}",
    };
}

/// <summary>
/// The <see cref="MappingPair.ConfiguredMembers"/> format: <c>"Name:verb"</c> entries joined by
/// <c>';'</c>, in source order — <c>verb</c> is <see cref="Map"/> or <see cref="Ignore"/>. The name
/// <see cref="AllMembers"/> means every member not configured explicitly (Mapster
/// <c>IgnoreNonMapped(true)</c>). Member names are C# identifiers, so neither separator can occur in one.
/// </summary>
public static class MappingConfiguredMembers
{
    /// <summary>The member is mapped explicitly from something the chain names.</summary>
    public const string Map = "map";

    /// <summary>The member is explicitly left unmapped.</summary>
    public const string Ignore = "ignore";

    /// <summary>Stands for "every member the chain does not name".</summary>
    public const string AllMembers = "*";

    /// <summary>Formats entries; null when there are none.</summary>
    public static string? Format(IEnumerable<(string Member, string Verb)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        string joined = string.Join(';', entries.Select(static e => $"{e.Member}:{e.Verb}"));
        return joined.Length == 0 ? null : joined;
    }

    /// <summary>Parses <paramref name="configured"/>; malformed entries are skipped.</summary>
    public static IReadOnlyList<(string Member, string Verb)> Parse(string? configured)
    {
        var entries = new List<(string, string)>();
        if (string.IsNullOrEmpty(configured))
        {
            return entries;
        }

        foreach (string entry in configured.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && colon < entry.Length - 1)
            {
                entries.Add((entry[..colon], entry[(colon + 1)..]));
            }
        }

        return entries;
    }

    /// <summary>
    /// How <paramref name="configured"/> configures destination member <paramref name="member"/>
    /// (matched case-insensitively, as the mappers match names): its verb, the
    /// <see cref="AllMembers"/> verb when only that applies, or null when the convention still fills it.
    /// </summary>
    public static string? VerbFor(string? configured, string member)
    {
        string? all = null;
        foreach (var (name, verb) in Parse(configured))
        {
            if (string.Equals(name, member, StringComparison.OrdinalIgnoreCase))
            {
                return verb;
            }

            if (name == AllMembers)
            {
                all = verb;
            }
        }

        return all;
    }
}
