namespace Slnmap.Core.Graph;

/// <summary>The mapping-pair facts (schema v3) — kept apart from the v2 fact kinds in CodeGraph.cs.</summary>
public sealed partial class CodeGraph
{
    private readonly HashSet<MappingPair> _mappingPairs = [];

    /// <summary>Object-mapper calls pairing a source type with a destination type (schema v3).</summary>
    public IEnumerable<MappingPair> MappingPairs => _mappingPairs;

    public bool AddMappingPair(MappingPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return _mappingPairs.Add(pair);
    }

    private void CopyMappingPairsFrom(CodeGraph source, Func<string, bool>? keepFile)
    {
        foreach (var pair in source._mappingPairs)
        {
            if (keepFile is null || keepFile(pair.FilePath))
            {
                _mappingPairs.Add(pair);
            }
        }
    }

    private bool MappingPairsEqual(CodeGraph other) => _mappingPairs.SetEquals(other._mappingPairs);
}
