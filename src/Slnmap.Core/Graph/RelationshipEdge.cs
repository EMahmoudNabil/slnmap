namespace Slnmap.Core.Graph;

/// <summary>
/// A directed edge in the code graph. Edges are value-equal: the same
/// (source, target, kind) triple is the same edge. <see cref="Location"/> and
/// <see cref="IsImplicit"/> are carried along but are not part of the identity.
/// </summary>
public sealed record RelationshipEdge(string SourceId, string TargetId, RelationshipKind Kind)
{
    /// <summary>
    /// Where the reference that produced this edge is written (schema v3): the FIRST one in the
    /// source member, by document order, when the member refers to the target several times — an
    /// explicit one (see <see cref="IsImplicit"/>) before any implicit one. For
    /// <see cref="RelationshipKind.Inherits"/> / <see cref="RelationshipKind.Implements"/>, the
    /// base-list entry. Null for <see cref="RelationshipKind.Contains"/> and
    /// <see cref="RelationshipKind.HandledBy"/>, for edges another producer synthesized (the
    /// cross-stack linker), and for graphs built before v3 — a reader then falls back to the source
    /// node's own location.
    /// </summary>
    public EdgeLocation? Location { get; init; }

    /// <summary>
    /// Schema v5: the offsets of the member's other references to the target, in the file of <see cref="Location"/>,
    /// in document order. Of the same sort as that one: while an explicit reference exists, the implicit ones are
    /// not listed. A reference in another file (a type's header in a second part of a partial type) is not kept.
    /// Empty on graphs built before v5. Like <see cref="Location"/>, not part of the identity.
    /// </summary>
    public IReadOnlyList<int> MoreSpans { get; init; } = [];

    /// <summary>Every place of <see cref="Location"/>'s file where the source refers to the target, in document order.</summary>
    public IEnumerable<EdgeLocation> Locations =>
        Location is { } first ? MoreSpans.Select(at => first with { SpanStart = at }).Prepend(first) : [];

    /// <summary>
    /// Schema v4: true when no reference behind this edge writes the target's name — the source
    /// reaches the type only through <c>var</c> or a target-typed <c>new()</c>, so the line
    /// <see cref="Location"/> points at does not show the name. False as soon as one reference does.
    /// Always false on graphs built before v4. Like <see cref="Location"/>, not part of the identity.
    /// </summary>
    public bool IsImplicit { get; init; }

    /// <summary>
    /// Merges two duplicates of the same (source, target, kind) edge: the location is the preferred
    /// reference's — a located one over an unlocated one, an explicit one over an implicit one, then
    /// the earlier one — the other references are kept behind it (<see cref="MoreSpans"/>), and the edge is
    /// implicit only when both are. Applied wherever duplicates
    /// merge, so the result does not depend on the order walks or documents arrive in; find_usages
    /// folds one user's references into its row the same way. Returns <paramref name="kept"/> itself
    /// when the merge changes nothing.
    /// </summary>
    public static RelationshipEdge Merge(RelationshipEdge kept, RelationshipEdge candidate)
    {
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(candidate);

        var preferred = IsPreferredReference(candidate, kept) ? candidate : kept;
        bool isImplicit = kept.IsImplicit && candidate.IsImplicit;
        var more = MoreSpansOf(preferred, ReferenceEquals(preferred, kept) ? candidate : kept);
        return preferred.IsImplicit == isImplicit && ReferenceEquals(more, preferred.MoreSpans)
            ? preferred
            : preferred with { IsImplicit = isImplicit, MoreSpans = more };
    }

    /// <summary>True when both edges say the same about where, and how, the source refers to the target.</summary>
    public bool HasSameReferences(RelationshipEdge other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Location == other.Location && IsImplicit == other.IsImplicit && MoreSpans.SequenceEqual(other.MoreSpans);
    }

    /// <summary>The offsets behind the preferred edge's first one, with the other edge's; the same list when that adds none.</summary>
    private static IReadOnlyList<int> MoreSpansOf(RelationshipEdge preferred, RelationshipEdge other)
    {
        if (preferred.Location is not { } first || other.Location is not { } second
            || preferred.IsImplicit != other.IsImplicit
            || !string.Equals(first.FilePath, second.FilePath, StringComparison.Ordinal))
        {
            return preferred.MoreSpans;
        }

        var all = new SortedSet<int>(preferred.MoreSpans);
        all.Add(second.SpanStart);
        all.UnionWith(other.MoreSpans);
        all.Remove(first.SpanStart);
        return all.Count == preferred.MoreSpans.Count ? preferred.MoreSpans : [.. all];
    }

    private static bool IsPreferredReference(RelationshipEdge candidate, RelationshipEdge kept)
    {
        if (candidate.Location is not { } location)
        {
            return false;
        }

        if (kept.Location is not { } keptLocation)
        {
            return true;
        }

        return candidate.IsImplicit != kept.IsImplicit
            ? !candidate.IsImplicit
            : location.CompareTo(keptLocation) < 0;
    }

    /// <summary>With the offsets themselves; the generated text would name the type of the list.</summary>
    public override string ToString() =>
        $"{Kind} {SourceId} -> {TargetId} at {Location?.FilePath}:{string.Join(',', Locations.Select(static l => l.SpanStart))}{(IsImplicit ? " (implicit)" : string.Empty)}";

    public bool Equals(RelationshipEdge? other) =>
        other is not null
        && Kind == other.Kind
        && string.Equals(SourceId, other.SourceId, StringComparison.Ordinal)
        && string.Equals(TargetId, other.TargetId, StringComparison.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(SourceId),
            StringComparer.Ordinal.GetHashCode(TargetId),
            Kind);
}

/// <summary>
/// A position in a source file: the file path and the character offset of the referencing syntax
/// (the same offsets <see cref="SourceSpan"/> uses; tools turn them into a line when they print).
/// Ordered by file (ordinal), then offset, so "the earliest" is deterministic whatever order
/// documents are merged in.
/// </summary>
public readonly record struct EdgeLocation(string FilePath, int SpanStart) : IComparable<EdgeLocation>
{
    public int CompareTo(EdgeLocation other)
    {
        int byFile = string.CompareOrdinal(FilePath, other.FilePath);
        return byFile != 0 ? byFile : SpanStart.CompareTo(other.SpanStart);
    }
}
