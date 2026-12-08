using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Slnmap.Core.Graph;

namespace Slnmap.Analysis;

/// <summary>The object-mapper part of the walk (schema v3) — see <see cref="MappingPairFacts"/>.</summary>
internal sealed partial class DocumentWalker
{
    private readonly List<MappingPair> _mappingPairs = [];

    /// <summary>
    /// A Mapster/AutoMapper call pairing a source type with a destination type: the mapper fills
    /// the destination's same-name members at runtime with no code reference, so there is no edge
    /// to emit — the pair is recorded as a fact, attributed to the enclosing member. The mapper
    /// methods are external, so this runs before the external-target early return.
    /// </summary>
    private void RecordMappingPair(InvocationExpressionSyntax invocation, IMethodSymbol method)
    {
        if (MappingPairFacts.TryRead(invocation, method, _model, _cancellationToken) is not { } mapping)
        {
            return;
        }

        _mappingPairs.Add(new MappingPair(
            mapping.SourceFqn,
            mapping.DestinationFqn,
            mapping.Kind,
            GetEnclosingMemberNode(invocation)?.Id,
            invocation.SyntaxTree.FilePath,
            mapping.SpanStart,
            mapping.DestinationMembers,
            mapping.ConfiguredMembers));
    }
}
