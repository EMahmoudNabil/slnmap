namespace Slnmap.Core.Graph;

/// <summary>
/// A directed edge in the code graph. Edges are value-equal: the same
/// (source, target, kind) triple is the same edge. <see cref="Location"/> is carried along but is
/// not part of the identity.
/// </summary>
public sealed record RelationshipEdge(string SourceId, string TargetId, RelationshipKind Kind)
{
    /// <summary>
    /// Where the reference that produced this edge is written (schema v3): the FIRST one in the
    /// source member, by document order, when the member refers to the target several times. Null
    /// for structural edges (<see cref="RelationshipKind.Contains"/>, <see cref="RelationshipKind.Inherits"/>,
    /// <see cref="RelationshipKind.Implements"/>, <see cref="RelationshipKind.HandledBy"/>), for edges
    /// another producer synthesized (the cross-stack linker), and for graphs built before v3 — a
    /// reader then falls back to the source node's own location.
    /// </summary>
    public EdgeLocation? Location { get; init; }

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
