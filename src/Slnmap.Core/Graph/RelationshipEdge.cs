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
    /// Schema v4: true when no reference behind this edge writes the target's name — the source
    /// reaches the type only through <c>var</c> or a target-typed <c>new()</c>, so the line
    /// <see cref="Location"/> points at does not show the name. False as soon as one reference does.
    /// Always false on graphs built before v4. Like <see cref="Location"/>, not part of the identity.
    /// </summary>
    public bool IsImplicit { get; init; }

    /// <summary>
    /// Merges two duplicates of the same (source, target, kind) edge: the location is the preferred
    /// reference's — a located one over an unlocated one, an explicit one over an implicit one, then
    /// the earlier one — and the edge is implicit only when both are. Applied wherever duplicates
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
        return preferred.IsImplicit == isImplicit ? preferred : preferred with { IsImplicit = isImplicit };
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
