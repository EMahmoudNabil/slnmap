using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Slnmap.Core.Graph;

namespace Slnmap.Analysis;

/// <summary>What one object-mapper call maps, before it is tied to a file and caller.</summary>
/// <param name="SpanStart">Where the call's name starts (<c>NewConfig</c>, <c>Adapt</c>, ...), so a fluent chain reports the line of the call itself.</param>
internal sealed record MappingPairShape(
    string SourceFqn, string DestinationFqn, string Kind, int SpanStart, string DestinationMembers, string? ConfiguredMembers);

/// <summary>
/// Recognizes the generic calls of Mapster and AutoMapper that map a source type S onto a
/// destination type D — <c>TypeAdapterConfig&lt;S, D&gt;.NewConfig()/ForType()</c>,
/// <c>config.NewConfig&lt;S, D&gt;()/ForType&lt;S, D&gt;()</c>, <c>s.Adapt&lt;D&gt;()</c> (and its
/// two-type-argument and <c>Adapt(destination)</c> forms), <c>query.ProjectToType&lt;D&gt;()</c> on an
/// <c>IQueryable&lt;S&gt;</c>, AutoMapper <c>CreateMap&lt;S, D&gt;()</c> and its <c>ReverseMap()</c>.
/// Read from the semantic model: the method must resolve to the library's own (metadata) method,
/// and S and D must resolve to source-declared classes or structs — anything else (an
/// <c>object</c>-typed receiver, a type parameter, an unrestored package) is skipped, never guessed.
/// For a registration, the explicit member configuration of the same fluent chain
/// (<c>.Map(...)</c>, <c>.Ignore(...)</c>, <c>.ForMember(...)</c>) is read too, so those destination
/// members are not presented as filled by name.
/// </summary>
internal static class MappingPairFacts
{
    private const string Mapster = "Mapster";
    private const string AutoMapper = "AutoMapper";

    /// <summary>Returns the pair when <paramref name="method"/> is a recognized mapper call, else null.</summary>
    public static MappingPairShape? TryRead(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model, CancellationToken cancellationToken)
    {
        // Name prefilter first: this runs for every invocation in the solution.
        string? library = method.Name switch
        {
            "NewConfig" or "ForType" or "Adapt" or "ProjectToType" => Mapster,
            "CreateMap" or "ReverseMap" => AutoMapper,
            _ => null,
        };
        if (library is null || !IsLibraryMethod(method, library))
        {
            return null;
        }

        var (kind, source, destination) = method.Name switch
        {
            "NewConfig" => (MappingPairKinds.MapsterNewConfig, TypeArgument(method, 0), TypeArgument(method, 1)),
            "ForType" => (MappingPairKinds.MapsterForType, TypeArgument(method, 0), TypeArgument(method, 1)),
            "CreateMap" => (MappingPairKinds.AutoMapperCreateMap, TypeArgument(method, 0), TypeArgument(method, 1)),
            // ReverseMap() on IMappingExpression<S, D> returns IMappingExpression<D, S>: the reverse pair.
            "ReverseMap" => (MappingPairKinds.AutoMapperReverseMap, ReturnTypeArgument(method, 0), ReturnTypeArgument(method, 1)),
            "Adapt" => (MappingPairKinds.MapsterAdapt, AdaptSource(invocation, method, model, cancellationToken), LastTypeArgument(method)),
            "ProjectToType" => (MappingPairKinds.MapsterProjectToType,
                QueryableElementType(ReceiverType(invocation, method, model, cancellationToken)), LastTypeArgument(method)),
            _ => default,
        };

        if (source is null || destination is null)
        {
            return null;
        }

        // A collection maps element-wise (orders.Adapt<List<OrderDto>>()): both sides unwrap, or neither.
        var sourceElement = ElementType(source);
        var destinationElement = ElementType(destination);
        if ((sourceElement is null) != (destinationElement is null))
        {
            return null;
        }

        source = sourceElement ?? source;
        destination = destinationElement ?? destination;
        if (!IsMappableSourceType(source) || !IsMappableSourceType(destination)
            || SymbolEqualityComparer.Default.Equals(source.OriginalDefinition, destination.OriginalDefinition))
        {
            return null;
        }

        // A destination with nothing a mapper can write by name pairs nothing.
        string members = WritableMembers(destination);
        if (members.Length == 0)
        {
            return null;
        }

        string? configured = kind is MappingPairKinds.MapsterAdapt or MappingPairKinds.MapsterProjectToType
            ? null
            : ConfiguredMembers(invocation, library, model, cancellationToken);
        return new MappingPairShape(Fqn(source), Fqn(destination), kind, NameStart(invocation), members, configured);
    }

    /// <summary>
    /// The members a by-name mapper can fill on <paramref name="destination"/>: public instance
    /// properties with a setter (<c>set</c> or <c>init</c> — positional record parameters included)
    /// and public writable fields, inherited ones too (a hiding member wins), in declaration order.
    /// </summary>
    private static string WritableMembers(ITypeSymbol destination)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var type = destination as INamedTypeSymbol;
            type is not null && type.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
            type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                bool writable = member switch
                {
                    IPropertySymbol { IsStatic: false, IsIndexer: false, SetMethod: not null } property =>
                        property.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public,
                    IFieldSymbol { IsStatic: false, IsConst: false, IsReadOnly: false, IsImplicitlyDeclared: false } field =>
                        field.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public,
                    _ => false,
                };
                if (writable && seen.Add(member.Name))
                {
                    names.Add(member.Name);
                }
            }
        }

        return MappingDestinationMembers.Format(names);
    }

    /// <summary>The library's own method, by its containing namespace — never a same-named method in source.</summary>
    private static bool IsLibraryMethod(IMethodSymbol method, string library)
    {
        var original = (method.ReducedFrom ?? method).OriginalDefinition;
        return !SymbolFacts.IsInSource(original)
            && original.ContainingType?.ContainingNamespace?.ToDisplayString() is { } ns
            && (ns == library || ns.StartsWith(library + ".", StringComparison.Ordinal));
    }

    /// <summary>
    /// Type argument <paramref name="index"/> of a two-type-argument call (<c>NewConfig&lt;S, D&gt;()</c>),
    /// or else of the static generic class it is called on (<c>TypeAdapterConfig&lt;S, D&gt;.NewConfig()</c>).
    /// </summary>
    private static ITypeSymbol? TypeArgument(IMethodSymbol method, int index)
    {
        if (method.TypeArguments.Length == 2)
        {
            return method.TypeArguments[index];
        }

        return method.TypeArguments.Length == 0 && method.ContainingType is { TypeArguments.Length: 2 } type
            ? type.TypeArguments[index]
            : null;
    }

    private static ITypeSymbol? ReturnTypeArgument(IMethodSymbol method, int index) =>
        method.ReturnType is INamedTypeSymbol { TypeArguments.Length: 2 } returned ? returned.TypeArguments[index] : null;

    /// <summary>The destination of <c>Adapt&lt;D&gt;</c> / <c>Adapt&lt;S, D&gt;</c> / <c>ProjectToType&lt;D&gt;</c>: the last type argument.</summary>
    private static ITypeSymbol? LastTypeArgument(IMethodSymbol method)
    {
        var full = Unreduced(method);
        return full.TypeArguments.Length is 1 or 2 ? full.TypeArguments[^1] : null;
    }

    /// <summary>
    /// The source of an <c>Adapt</c> call: the first type argument of <c>Adapt&lt;S, D&gt;</c> (also
    /// what <c>s.Adapt(d)</c> infers), else the static type of the receiver of <c>s.Adapt&lt;D&gt;()</c>.
    /// </summary>
    private static ITypeSymbol? AdaptSource(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model, CancellationToken cancellationToken)
    {
        var full = Unreduced(method);
        return full.TypeArguments.Length switch
        {
            2 => full.TypeArguments[0],
            1 => ReceiverType(invocation, method, model, cancellationToken),
            _ => null,
        };
    }

    /// <summary>An extension method as declared, with every type argument (the reduced form may drop the inferred ones).</summary>
    private static IMethodSymbol Unreduced(IMethodSymbol method) =>
        method.ReducedFrom is not null ? method.GetConstructedReducedFrom() ?? method : method;

    /// <summary>
    /// The static type of an extension call's receiver — <c>x</c> in <c>x.Adapt&lt;D&gt;()</c> or
    /// <c>x?.Adapt&lt;D&gt;()</c>, the first argument in the static form <c>TypeAdapter.Adapt&lt;D&gt;(x)</c>.
    /// </summary>
    private static ITypeSymbol? ReceiverType(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model, CancellationToken cancellationToken)
    {
        ExpressionSyntax? receiver = null;
        if (method.ReducedFrom is not null)
        {
            receiver = invocation.Expression switch
            {
                MemberAccessExpressionSyntax access => access.Expression,
                MemberBindingExpressionSyntax => invocation.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
                _ => null,
            };
        }
        else if (method.IsExtensionMethod && invocation.ArgumentList.Arguments.Count > 0)
        {
            receiver = invocation.ArgumentList.Arguments[0].Expression;
        }

        return receiver is null ? null : model.GetTypeInfo(receiver, cancellationToken).Type;
    }

    /// <summary>T of an <c>IQueryable&lt;T&gt;</c> (or of a type implementing it, such as a <c>DbSet&lt;T&gt;</c>).</summary>
    private static ITypeSymbol? QueryableElementType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        foreach (var candidate in named.AllInterfaces.Prepend(named))
        {
            if (candidate is { Name: "IQueryable", TypeArguments: [var element], ContainingNamespace: { } ns }
                && ns.ToDisplayString() == "System.Linq")
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>T of an array or an <c>IEnumerable&lt;T&gt;</c> (never of a string); null when not a collection.</summary>
    private static ITypeSymbol? ElementType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return array.ElementType;
        }

        if (type is not INamedTypeSymbol named || named.SpecialType == SpecialType.System_String)
        {
            return null;
        }

        foreach (var candidate in named.AllInterfaces.Prepend(named))
        {
            if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                && candidate.TypeArguments is [var element])
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>A source-declared, nameable class or struct (records included) — the only types the graph has members for.</summary>
    private static bool IsMappableSourceType(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAnonymousType: false, IsTupleType: false } named
        && SymbolFacts.IsInSource(named.OriginalDefinition);

    private static string Fqn(ITypeSymbol type) => type.OriginalDefinition.ToDisplayString(SymbolFacts.FqnFormat);

    private static int NameStart(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.SpanStart,
        MemberBindingExpressionSyntax binding => binding.Name.SpanStart,
        _ => invocation.SpanStart,
    };

    /// <summary>
    /// Destination members the registration's own fluent chain configures explicitly, in source
    /// order (see <see cref="MappingConfiguredMembers"/>). Only the chain hanging off this call is
    /// read; for AutoMapper it stops at <c>ReverseMap()</c>, whose own chain configures the reverse pair.
    /// </summary>
    private static string? ConfiguredMembers(InvocationExpressionSyntax registration, string library, SemanticModel model, CancellationToken cancellationToken)
    {
        var entries = new List<(string Member, string Verb)>();
        ExpressionSyntax current = registration;
        while (current.Parent is MemberAccessExpressionSyntax access && access.Expression == current
            && access.Parent is InvocationExpressionSyntax next && next.Expression == access)
        {
            string name = access.Name.Identifier.ValueText;
            if (library == AutoMapper && name == "ReverseMap")
            {
                break;
            }

            bool configures = library == Mapster
                ? name is "Map" or "Ignore" or "IgnoreNonMapped"
                : name is "ForMember";
            if (configures
                && model.GetSymbolInfo(next, cancellationToken).Symbol is IMethodSymbol chained
                && IsLibraryMethod(chained, library))
            {
                ReadConfiguration(name, next.ArgumentList.Arguments, model, cancellationToken, entries);
            }

            current = next;
        }

        return MappingConfiguredMembers.Format(entries);
    }

    private static void ReadConfiguration(
        string name,
        SeparatedSyntaxList<ArgumentSyntax> arguments,
        SemanticModel model,
        CancellationToken cancellationToken,
        List<(string Member, string Verb)> entries)
    {
        switch (name)
        {
            // Mapster: .Map(dest => dest.X, ...) / .Map("X", ...) — the first argument is the destination member.
            case "Map" when arguments.Count > 0 && DestinationMember(arguments[0].Expression, model, cancellationToken) is { } mapped:
                entries.Add((mapped, MappingConfiguredMembers.Map));
                break;

            // Mapster: .Ignore(dest => dest.X, dest => dest.Y) / .Ignore("X", "Y").
            case "Ignore":
                foreach (var argument in arguments)
                {
                    if (DestinationMember(argument.Expression, model, cancellationToken) is { } ignored)
                    {
                        entries.Add((ignored, MappingConfiguredMembers.Ignore));
                    }
                }

                break;

            // Mapster: .IgnoreNonMapped(true) — only the members the chain maps explicitly are mapped.
            case "IgnoreNonMapped" when arguments.Count > 0
                && model.GetConstantValue(arguments[0].Expression, cancellationToken) is { HasValue: true, Value: true }:
                entries.Add((MappingConfiguredMembers.AllMembers, MappingConfiguredMembers.Ignore));
                break;

            // AutoMapper: .ForMember(dest => dest.X, opt => opt.Ignore() / opt.MapFrom(...)). Options that
            // keep the by-name source (Condition, NullSubstitute, ...) leave the member convention-mapped.
            case "ForMember" when arguments.Count > 1
                && DestinationMember(arguments[0].Expression, model, cancellationToken) is { } member
                && AutoMapperOptionVerb(arguments[1].Expression) is { } verb:
                entries.Add((member, verb));
                break;
        }
    }

    /// <summary>
    /// The destination member an argument names: <c>d =&gt; d.X</c> (a single member of the lambda's
    /// own parameter), or a constant string such as <c>"X"</c> or <c>nameof(Dto.X)</c>. Nested paths
    /// (<c>d =&gt; d.Address.City</c>, <c>"Address.City"</c>) configure a member only partly: null.
    /// </summary>
    private static string? DestinationMember(ExpressionSyntax expression, SemanticModel model, CancellationToken cancellationToken)
    {
        (string? Parameter, SyntaxNode? Body) lambda = expression switch
        {
            SimpleLambdaExpressionSyntax simple => (simple.Parameter.Identifier.ValueText, simple.Body),
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var only] } parenthesized => (only.Identifier.ValueText, parenthesized.Body),
            _ => (null, null),
        };

        if (lambda.Parameter is not null)
        {
            return lambda.Body is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax target } access
                && target.Identifier.ValueText == lambda.Parameter
                ? access.Name.Identifier.ValueText
                : null;
        }

        return model.GetConstantValue(expression, cancellationToken) is { HasValue: true, Value: string text } && IsIdentifier(text)
            ? text
            : null;
    }

    /// <summary>Ignore for <c>opt =&gt; opt.Ignore()</c>; Map for a <c>MapFrom</c>/<c>ConvertUsing</c> source; null otherwise.</summary>
    private static string? AutoMapperOptionVerb(ExpressionSyntax options)
    {
        if (options is not LambdaExpressionSyntax lambda)
        {
            return null;
        }

        var called = lambda.Body.DescendantNodesAndSelf()
            .OfType<InvocationExpressionSyntax>()
            .Select(static i => i.Expression is MemberAccessExpressionSyntax access ? access.Name.Identifier.ValueText : null)
            .ToList();
        if (called.Contains("Ignore"))
        {
            return MappingConfiguredMembers.Ignore;
        }

        return called.Any(static c => c is "MapFrom" or "ConvertUsing") ? MappingConfiguredMembers.Map : null;
    }

    private static bool IsIdentifier(string text) =>
        text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(static c => char.IsLetterOrDigit(c) || c == '_');
}
