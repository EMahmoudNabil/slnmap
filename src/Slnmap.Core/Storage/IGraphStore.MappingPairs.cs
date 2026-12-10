using Slnmap.Core.Graph;

namespace Slnmap.Core.Storage;

/// <summary>Read access to the mapping-pair facts (schema v3).</summary>
public partial interface IGraphStore
{
    /// <summary>
    /// Mapping pairs whose source type is the type node <paramref name="sourceTypeId"/> or a type
    /// deriving from it (transitively, over Inherits edges — a mapper reads inherited members too),
    /// ordered by file and position. Empty for a graph built before schema v3.
    /// </summary>
    Task<IReadOnlyList<MappingPair>> GetMappingPairsFromTypeAsync(string sourceTypeId, CancellationToken cancellationToken = default);
}
