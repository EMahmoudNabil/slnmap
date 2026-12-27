using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Slnmap.Analysis;

/// <summary>
/// The outcome of classifying one Map* invocation. <see cref="None"/> (null) means the call is
/// not an endpoint registration at all (an unrelated method that happens to be named Map*, or a
/// forwarder's own body — the registration lives at the forwarder's call sites). A non-null
/// result with an <see cref="UnresolvedReason"/> is a real registration whose route could not be
/// resolved statically: the caller must count it, never guess it.
/// <see cref="Templates"/> holds one route, or one per group when the method that registers is called for
/// several groups. Both are set when only some of those groups could be resolved.
/// <see cref="Verbs"/> holds one verb for MapGet/MapPost/...; a <c>MapMethods</c> registration
/// carries every statically known method in the modeled verb set, and
/// <see cref="OutOfSetVerbs"/> the ones outside it (HEAD, OPTIONS, ...), each of which the caller
/// counts as a refusal of its own.
/// </summary>
internal sealed record EndpointExtraction(
    IReadOnlyList<string> Verbs,
    IReadOnlyList<string> Templates,
    ExpressionSyntax? HandlerExpression,
    string? UnresolvedReason)
{
    public IReadOnlyList<string> OutOfSetVerbs { get; init; } = [];
}

/// <summary>
/// Pure semantic-model queries for ASP.NET Core Minimal API endpoint extraction (the endpoint-nodes
/// investigation, reports/endpoint-nodes-investigation.md). Argument roles are decided by overload
/// resolution — the resolved method symbol's parameter types — never by argument position: the same
/// verb name is used both by the framework's <c>MapGet("pattern", handler)</c> and by
/// CleanArchitecture-style in-source extensions with the reversed <c>MapGet(handler, "pattern")</c>
/// order. Everything here is deterministic-or-declared: a registration either resolves through
/// compiler facts (constants, overload defaults, in-source forwarder folding, the leaf-class-guarded
/// <c>GetType().Name</c> prefix convention, the constructor argument of a helper object, the calls of a
/// private method) or is reported unresolved with a reason.
/// </summary>
internal static class EndpointFacts
{
    private const int MaxResolutionDepth = 8;
    private const int MaxReceiverHops = 16;

    /// <summary>What a step to the callers of a private method takes off the hops: a method that calls itself ends soon.</summary>
    private const int CallerHopCost = 5;

    /// <summary>A helper that calls a <c>Map*</c> extension that calls the framework: two steps, and one to spare.</summary>
    private const int MaxForwarderDepth = 3;
    private const string MapMethodsName = "MapMethods";

    /// <summary>
    /// The verbs an Endpoint node may carry — the same set controller extraction models
    /// (<see cref="ControllerEndpointFacts"/>); a registration for any other method is counted
    /// with a reason, never modeled.
    /// </summary>
    internal static readonly IReadOnlyList<string> ModeledVerbs = ["GET", "POST", "PUT", "DELETE", "PATCH"];

    /// <summary>
    /// Whether a call of this method can register an endpoint: the framework's Map*, or a method of the solution
    /// that takes a text and a delegate. Cheap, because it is asked for every call; the body is read afterwards.
    /// </summary>
    public static bool MayRegister(IMethodSymbol method) =>
        method.Name.StartsWith("Map", StringComparison.Ordinal)
        || (method.Parameters.Length >= 2
            && method.Parameters.Any(static p => p.Type.SpecialType == SpecialType.System_String)
            && method.Parameters.Any(static p => IsDelegateLike(p.Type))
            && SymbolFacts.IsInSource((method.ReducedFrom ?? method).OriginalDefinition));

    /// <summary>
    /// Classifies an invocation of a method that <see cref="MayRegister"/>.
    /// <paramref name="method"/> must be the symbol exactly as GetSymbolInfo returned it (reduced for
    /// extension-syntax calls), so its parameter list aligns with the syntactic argument list.
    /// </summary>
    public static EndpointExtraction? TryExtract(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        if (method.Name == MapMethodsName)
        {
            // Only the framework's MapMethods: an in-source method of that name is not folded.
            var mapMethods = (method.ReducedFrom ?? method).OriginalDefinition;
            return IsFrameworkMapMethod(mapMethods)
                ? ExtractFromFrameworkCall(invocation, method, mapMethods, model, cancellationToken)
                : null;
        }

        var original = OriginalOf(method);

        if (IsFrameworkMapMethod(original))
        {
            return IsVerbName(original.Name)
                ? ExtractFromFrameworkCall(invocation, method, original, model, cancellationToken)
                : null;
        }

        if (!SymbolFacts.IsInSource(original))
        {
            // Some other library's Map*-named method — not the minimal-API registration surface.
            return null;
        }

        return ExtractFromInSourceCall(invocation, method, original, model, cancellationToken);
    }

    private static EndpointExtraction? ExtractFromFrameworkCall(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        IMethodSymbol original,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        bool isMapMethods = original.Name == MapMethodsName;
        IReadOnlyList<string> verbs = isMapMethods ? [] : [VerbOf(original.Name)];
        if (!TryFindPatternAndHandlerParameters(asResolved, out var patternParam, out var handlerParam))
        {
            return new EndpointExtraction(verbs, [], null,
                $"unrecognized framework {original.Name} overload (no single string pattern + delegate handler parameter pair)");
        }

        var patternExpr = FindArgumentExpression(invocation, asResolved, patternParam.Name, out bool patternOmitted);
        var handlerExpr = FindArgumentExpression(invocation, asResolved, handlerParam.Name, out _);

        if (IsForwarderBody(invocation, patternExpr, verbs, model, cancellationToken, out var body))
        {
            return body;
        }

        string? pattern = patternOmitted
            ? DefaultPatternValue(patternParam)
            : patternExpr is null ? null : TryResolveRoutePattern(patternExpr, model, scope: null, MaxResolutionDepth, cancellationToken);
        if (pattern is null)
        {
            return new EndpointExtraction(verbs, [], handlerExpr,
                $"route pattern does not resolve to a compile-time string ({Describe(patternExpr)})");
        }

        IReadOnlyList<string> outOfSet = [];
        if (isMapMethods)
        {
            var methodsExpr = FindHttpMethodsParameter(asResolved) is { } methodsParam
                ? FindArgumentExpression(invocation, asResolved, methodsParam.Name, out _)
                : null;
            if (methodsExpr is null || TryResolveHttpMethods(methodsExpr, model, MaxResolutionDepth, cancellationToken) is not { } methods)
            {
                return new EndpointExtraction(verbs, [], handlerExpr,
                    $"HTTP methods of {MapMethodsName} do not resolve to compile-time strings ({Describe(methodsExpr)})");
            }

            if (methods.Count == 0)
            {
                return new EndpointExtraction(verbs, [], handlerExpr,
                    $"{MapMethodsName} with an empty HTTP method list accepts every method — outside the modeled verb set ({string.Join('/', ModeledVerbs)})");
            }

            verbs = methods.Where(m => ModeledVerbs.Contains(m, StringComparer.Ordinal)).ToList();
            outOfSet = methods.Where(m => !ModeledVerbs.Contains(m, StringComparer.Ordinal)).ToList();
        }

        var prefixes = TraceGroupPrefix(ReceiverOf(invocation, asResolved), model, scope: null, MaxReceiverHops, cancellationToken);
        return new EndpointExtraction(verbs, Compose(prefixes, pattern), handlerExpr, prefixes.Reason) { OutOfSetVerbs = outOfSet };
    }

    private static List<string> Compose(GroupPrefixes prefixes, string pattern) =>
        [.. prefixes.Values.Select(prefix => ComposeTemplate(prefix, pattern)).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// A call whose pattern argument is a parameter of the enclosing method is a forwarder BODY, not a
    /// registration site. If the enclosing method is a forwarder that can be folded, its call sites carry
    /// the registrations: the body is skipped silently (<paramref name="extraction"/> is null), or it
    /// would be counted twice. Any other wrapper hides what it registers, so the body is the one place
    /// the gap can be surfaced: count it.
    /// </summary>
    private static bool IsForwarderBody(
        InvocationExpressionSyntax invocation,
        ExpressionSyntax? patternExpr,
        IReadOnlyList<string> verbs,
        SemanticModel model,
        CancellationToken cancellationToken,
        out EndpointExtraction? extraction)
    {
        extraction = null;
        if (patternExpr is null
            || model.GetSymbolInfo(patternExpr, cancellationToken).Symbol is not IParameterSymbol { ContainingSymbol: IMethodSymbol enclosing })
        {
            return false;
        }

        var shape = TryGetForwarderShape(enclosing.OriginalDefinition, model.Compilation, MaxForwarderDepth, cancellationToken);
        if (shape is null || !shape.Calls.Any(call => call.SyntaxTree == invocation.SyntaxTree && call.Span == invocation.Span))
        {
            extraction = new EndpointExtraction(verbs, [], null,
                $"route pattern is a parameter of the enclosing method '{enclosing.Name}' — registrations routed through this wrapper are not statically resolvable");
        }

        return true;
    }

    /// <summary>The MapMethods parameter that takes the HTTP methods: the unique <c>IEnumerable&lt;string&gt;</c> one.</summary>
    private static IParameterSymbol? FindHttpMethodsParameter(IMethodSymbol method)
    {
        IParameterSymbol? found = null;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.Type is INamedTypeSymbol { Name: "IEnumerable", Arity: 1 } enumerable
                && enumerable.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
                && enumerable.TypeArguments[0].SpecialType == SpecialType.System_String)
            {
                if (found is not null)
                {
                    return null;
                }

                found = parameter;
            }
        }

        return found;
    }

    /// <summary>
    /// Resolves MapMethods' HTTP method list to its upper-cased, de-duplicated methods (ASP.NET
    /// compares them case-insensitively), or null when any part is not statically known.
    /// Supported: an array creation (<c>new[] { ... }</c>, <c>new string[] { ... }</c>), a
    /// collection expression without spreads (<c>[ ... ]</c>), and a single-initializer local
    /// holding one; each element a compile-time string or one of the framework's
    /// <c>HttpMethods.Get</c>-style fields (static readonly, so not compile-time constants — the
    /// well-known members are special-cased, like <c>string.Empty</c> for patterns).
    /// </summary>
    private static List<string>? TryResolveHttpMethods(
        ExpressionSyntax expression,
        SemanticModel model,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth <= 0)
        {
            return null;
        }

        expression = Unwrap(expression);
        IEnumerable<ExpressionSyntax>? elements = expression switch
        {
            ImplicitArrayCreationExpressionSyntax implicitArray => implicitArray.Initializer.Expressions,
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions,
            CollectionExpressionSyntax collection when collection.Elements.All(static e => e is ExpressionElementSyntax) =>
                collection.Elements.Cast<ExpressionElementSyntax>().Select(static e => e.Expression),
            _ => null,
        };

        if (elements is null)
        {
            return model.GetSymbolInfo(expression, cancellationToken).Symbol is ILocalSymbol local
                && local.DeclaringSyntaxReferences.Length == 1
                && local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax { Initializer.Value: { } initializer }
                    ? TryResolveHttpMethods(initializer, model, depth - 1, cancellationToken)
                    : null;
        }

        var methods = new List<string>();
        foreach (var element in elements)
        {
            if (TryResolveHttpMethod(element, model, cancellationToken) is not { } method)
            {
                return null;
            }

            if (!methods.Contains(method, StringComparer.Ordinal))
            {
                methods.Add(method);
            }
        }

        return methods;
    }

    private static string? TryResolveHttpMethod(ExpressionSyntax expression, SemanticModel model, CancellationToken cancellationToken)
    {
        expression = Unwrap(expression);
        var constant = model.GetConstantValue(expression, cancellationToken);
        if (constant.HasValue)
        {
            return constant.Value is string value && value.Length > 0 ? value.ToUpperInvariant() : null;
        }

        // Microsoft.AspNetCore.Http.HttpMethods.Get = "GET", ... — each field's value is its name upper-cased.
        return model.GetSymbolInfo(expression, cancellationToken).Symbol is IFieldSymbol
            {
                IsStatic: true,
                Type.SpecialType: SpecialType.System_String,
                ContainingType: { Name: "HttpMethods" } containing,
            } field
            && !SymbolFacts.IsInSource(field)
            && containing.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Http"
                ? field.Name.ToUpperInvariant()
                : null;
    }

    private static EndpointExtraction? ExtractFromInSourceCall(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        IMethodSymbol original,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        if (DeclarationTreeOf(original) is not { } declarationTree || !model.Compilation.ContainsSyntaxTree(declarationTree))
        {
            // In-source but declared in another project: this compilation cannot inspect the body,
            // so the forwarder cannot be verified. Declared, not guessed.
            return IsVerbName(original.Name) || ReadsLikeForwarder(original, cancellationToken)
                ? new EndpointExtraction([], [], null,
                    $"'{original.Name}' is declared in another project — its body cannot be verified as a forwarder from this compilation")
                : null;
        }

        if (TryGetForwarderShape(original, model.Compilation, MaxForwarderDepth, cancellationToken) is not { } shape)
        {
            // A method of the solution that provably does not forward to a framework Map* —
            // not an endpoint registration.
            return null;
        }

        IReadOnlyList<string> verb = [shape.Verb];
        var patternExpr = FindArgumentExpression(invocation, asResolved, shape.PatternParameter.Name, out bool patternOmitted);
        var handlerExpr = FindArgumentExpression(invocation, asResolved, shape.HandlerParameter.Name, out _);
        if (IsForwarderBody(invocation, patternExpr, verb, model, cancellationToken, out var body))
        {
            return body;
        }

        string? pattern = patternOmitted
            ? DefaultPatternValue(shape.PatternParameter)
            : patternExpr is null ? null : TryResolveRoutePattern(patternExpr, model, scope: null, MaxResolutionDepth, cancellationToken);
        if (pattern is null)
        {
            return new EndpointExtraction(verb, [], handlerExpr,
                $"route pattern does not resolve to a compile-time string ({Describe(patternExpr)})");
        }

        // An incremental run reads a file again when a file it calls into changed, not when a file behind that
        // one did. Of the two steps to the framework, only one may leave the file.
        if (shape.Called is not null
            && declarationTree != invocation.SyntaxTree
            && DeclarationTreeOf(OriginalOf(shape.CalledAsResolved)) != declarationTree)
        {
            return new EndpointExtraction(verb, [], handlerExpr,
                $"'{original.Name}' forwards to '{shape.CalledAsResolved.Name}' in a third file — not followed");
        }

        var prefixes = TraceCallPrefix(invocation, asResolved, shape, model, outer: null, MaxReceiverHops, cancellationToken);
        return new EndpointExtraction(verb, Compose(prefixes, pattern), handlerExpr, prefixes.Reason);
    }

    /// <summary>The group a forwarder's framework call ends up on, seen from one call of the forwarder.</summary>
    private static GroupPrefixes TraceCallPrefix(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        ForwarderShape shape,
        SemanticModel model,
        BindingScope? outer,
        int hops,
        CancellationToken cancellationToken)
    {
        var scope = BindArguments(invocation, asResolved, model, outer);
        var call = shape.Calls[0];
        return shape.Called is { } next
            ? TraceCallPrefix(call, shape.CalledAsResolved, next, shape.Model, scope, hops - 1, cancellationToken)
            : TraceGroupPrefix(ReceiverOf(call, shape.CalledAsResolved), shape.Model, scope, hops, cancellationToken);
    }

    // ---- Map* classification helpers ------------------------------------------------------------

    private static bool IsVerbName(string name) =>
        name is "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch";

    private static string VerbOf(string mapMethodName) => mapMethodName["Map".Length..].ToUpperInvariant();

    private static bool IsFrameworkMapMethod(IMethodSymbol original) =>
        !SymbolFacts.IsInSource(original)
        && original.ContainingType is { Name: "EndpointRouteBuilderExtensions" } type
        && type.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Builder";

    private static IMethodSymbol OriginalOf(IMethodSymbol method) => (method.ReducedFrom ?? method).OriginalDefinition;

    /// <summary>
    /// A method that hands its own route and handler to a Map* call. <see cref="Calls"/> holds that call (several
    /// only when they are alike, as in two branches), <see cref="CalledAsResolved"/> the method it calls, and
    /// <see cref="Called"/> that method's own shape when it is an in-source Map* extension.
    /// </summary>
    private sealed record ForwarderShape(
        IParameterSymbol PatternParameter,
        IParameterSymbol HandlerParameter,
        string Verb,
        IReadOnlyList<InvocationExpressionSyntax> Calls,
        IMethodSymbol CalledAsResolved,
        ForwarderShape? Called,
        SemanticModel Model);

    /// <summary>
    /// Verifies the forwarder shape: an in-source method, of any name, whose body invokes a framework Map*
    /// (or an in-source Map* that does) passing its own string parameter as the pattern and its own
    /// delegate parameter as the handler. Returns the two OUTER parameters (on
    /// <paramref name="original"/>, un-reduced) and the call. Anything that does not match exactly is not
    /// folded, and neither is a method that registers more than one route.
    /// </summary>
    private static ForwarderShape? TryGetForwarderShape(
        IMethodSymbol original,
        Compilation compilation,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth <= 0
            || !SymbolFacts.IsInSource(original)
            || DeclarationTreeOf(original) is not { } tree
            || !compilation.ContainsSyntaxTree(tree)
            || BodyOf(original.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)) is not { } body)
        {
            return null;
        }

        ForwarderShape? shape = null;
        SemanticModel? forwarderModel = null;
        foreach (var inner in body.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(static i => IsVerbName(InvokedName(i))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            forwarderModel ??= compilation.GetSemanticModel(tree);
            if (forwarderModel.GetSymbolInfo(inner, cancellationToken).Symbol is not IMethodSymbol innerMethod)
            {
                continue;
            }

            var innerOriginal = OriginalOf(innerMethod);
            ForwarderShape? called = null;
            IParameterSymbol innerPattern, innerHandler;
            if (IsFrameworkMapMethod(innerOriginal))
            {
                if (!TryFindPatternAndHandlerParameters(innerMethod, out innerPattern, out innerHandler))
                {
                    continue;
                }
            }
            else if ((called = TryGetForwarderShape(innerOriginal, compilation, depth - 1, cancellationToken)) is not null)
            {
                (innerPattern, innerHandler) = (called.PatternParameter, called.HandlerParameter);
            }
            else
            {
                continue;
            }

            if (FindArgumentExpression(inner, innerMethod, innerPattern.Name, out _) is not { } innerPatternExpr
                || FindArgumentExpression(inner, innerMethod, innerHandler.Name, out _) is not { } innerHandlerExpr)
            {
                continue;
            }

            if (forwarderModel.GetSymbolInfo(innerPatternExpr, cancellationToken).Symbol is not IParameterSymbol outerPattern
                || forwarderModel.GetSymbolInfo(innerHandlerExpr, cancellationToken).Symbol is not IParameterSymbol outerHandler
                || !SymbolEqualityComparer.Default.Equals(outerPattern.ContainingSymbol, original)
                || !SymbolEqualityComparer.Default.Equals(outerHandler.ContainingSymbol, original))
            {
                continue;
            }

            if (shape is null)
            {
                shape = new ForwarderShape(outerPattern, outerHandler, called?.Verb ?? VerbOf(innerOriginal.Name), [inner], innerMethod, called, forwarderModel);
            }
            else if (SymbolEqualityComparer.Default.Equals(OriginalOf(shape.CalledAsResolved), innerOriginal)
                && SymbolEqualityComparer.Default.Equals(shape.PatternParameter, outerPattern)
                && SymbolEqualityComparer.Default.Equals(shape.HandlerParameter, outerHandler)
                && ReceiverOf(shape.Calls[0], shape.CalledAsResolved) is { } first
                && ReceiverOf(inner, innerMethod) is { } second
                && first.IsEquivalentTo(second))
            {
                shape = shape with { Calls = [.. shape.Calls, inner] };
            }
            else
            {
                return null;
            }
        }

        return shape;
    }

    /// <summary>
    /// The same question for a method of another project, whose body can only be read as text: a Map* call that is
    /// given its text parameter and its delegate parameter.
    /// </summary>
    private static bool ReadsLikeForwarder(IMethodSymbol original, CancellationToken cancellationToken) =>
        original.DeclaringSyntaxReferences.Length > 0
        && BodyOf(original.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)) is { } body
        && body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(inner =>
        {
            if (!IsVerbName(InvokedName(inner)))
            {
                return false;
            }

            var handedOn = inner.ArgumentList.Arguments.Select(static a => a.Expression).OfType<IdentifierNameSyntax>()
                .Select(static i => i.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            return original.Parameters.Any(p => p.Type.SpecialType == SpecialType.System_String && handedOn.Contains(p.Name))
                && original.Parameters.Any(p => IsDelegateLike(p.Type) && handedOn.Contains(p.Name));
        });

    private static SyntaxNode? BodyOf(SyntaxNode declaration) => declaration switch
    {
        MethodDeclarationSyntax method => method.Body ?? (SyntaxNode?)method.ExpressionBody,
        LocalFunctionStatementSyntax local => local.Body ?? (SyntaxNode?)local.ExpressionBody,
        _ => null,
    };

    private static string InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => string.Empty,
    };

    /// <summary>
    /// Locates the route-pattern parameter (the unique string) and the handler parameter (the unique
    /// System.Delegate or delegate-typed one) on the method form whose parameter list aligns with the
    /// call syntax. Type-based, because parameter names are a convention, not a contract.
    /// </summary>
    private static bool TryFindPatternAndHandlerParameters(
        IMethodSymbol method,
        out IParameterSymbol patternParameter,
        out IParameterSymbol handlerParameter)
    {
        patternParameter = null!;
        handlerParameter = null!;
        IParameterSymbol? pattern = null, handler = null;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.Type.SpecialType == SpecialType.System_String)
            {
                if (pattern is not null)
                {
                    return false;
                }

                pattern = parameter;
            }
            else if (IsDelegateLike(parameter.Type))
            {
                if (handler is not null)
                {
                    return false;
                }

                handler = parameter;
            }
        }

        if (pattern is null || handler is null)
        {
            return false;
        }

        patternParameter = pattern;
        handlerParameter = handler;
        return true;
    }

    private static bool IsDelegateLike(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Delegate
        || (type is { Name: "Delegate" or "MulticastDelegate" }
            && type.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true });

    private static string? DefaultPatternValue(IParameterSymbol parameter) =>
        parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is string s ? s : null;

    private static SyntaxTree? DeclarationTreeOf(IMethodSymbol method) =>
        method.DeclaringSyntaxReferences.Length > 0 ? method.DeclaringSyntaxReferences[0].SyntaxTree : null;

    /// <summary>
    /// Maps a parameter name to the argument expression supplied for it at the call site, honoring
    /// named arguments; <paramref name="omitted"/> reports an optional parameter with no argument.
    /// <paramref name="asResolved"/> must be the form whose parameters align with the argument list.
    /// </summary>
    private static ExpressionSyntax? FindArgumentExpression(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        string parameterName,
        out bool omitted) => FindArgumentExpression(invocation.ArgumentList, asResolved, parameterName, out omitted);

    private static ExpressionSyntax? FindArgumentExpression(
        ArgumentListSyntax argumentList,
        IMethodSymbol asResolved,
        string parameterName,
        out bool omitted)
    {
        omitted = false;
        var arguments = argumentList.Arguments;
        for (int i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument.NameColon is { } nameColon)
            {
                if (nameColon.Name.Identifier.ValueText == parameterName)
                {
                    return argument.Expression;
                }
            }
            else if (i < asResolved.Parameters.Length && asResolved.Parameters[i].Name == parameterName)
            {
                return argument.Expression;
            }
        }

        omitted = true;
        return null;
    }

    /// <summary>The receiver expression carrying a possible group prefix: the extension-syntax receiver, or the first argument of a static-form call.</summary>
    private static ExpressionSyntax? ReceiverOf(InvocationExpressionSyntax invocation, IMethodSymbol asResolved)
    {
        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess && asResolved.ReducedFrom is not null)
        {
            return memberAccess.Expression;
        }

        // Static-form invocation of the extension: the builder is the first argument.
        return asResolved.IsExtensionMethod && invocation.ArgumentList.Arguments.Count > 0
            ? invocation.ArgumentList.Arguments[0].Expression
            : null;
    }

    // ---- route pattern resolution ----------------------------------------------------------------

    /// <summary>
    /// A parameter-substitution scope for forwarder folding: maps the forwarder's own
    /// parameters back to the caller-side argument expressions (with the caller's semantic model),
    /// or to the overload's default value when the argument was omitted. <paramref name="outer"/> is the
    /// scope those expressions stand in, when the caller is a forwarder itself.
    /// </summary>
    private sealed class BindingScope(BindingScope? outer)
    {
        public BindingScope? Outer => outer;

        /// <summary>The object an instance forwarder is called on, in the caller's words.</summary>
        public (ExpressionSyntax Expression, SemanticModel Model)? Instance { get; init; }

        private readonly Dictionary<IParameterSymbol, (ExpressionSyntax? Expression, SemanticModel? Model, string? Constant)> _bindings =
            new(SymbolEqualityComparer.Default);

        public void Bind(IParameterSymbol parameter, ExpressionSyntax expression, SemanticModel model) =>
            _bindings[parameter] = (expression, model, null);

        public void BindConstant(IParameterSymbol parameter, string value) =>
            _bindings[parameter] = (null, null, value);

        public bool TryGet(IParameterSymbol parameter, out ExpressionSyntax? expression, out SemanticModel? model, out string? constant)
        {
            if (_bindings.TryGetValue(parameter, out var binding))
            {
                (expression, model, constant) = binding;
                return true;
            }

            (expression, model, constant) = (null, null, null);
            return false;
        }
    }

    /// <summary>
    /// Resolves a route-pattern expression to its compile-time string, or null. Supported:
    /// compile-time constants (literals, const fields, concatenations), <c>string.Empty</c>,
    /// single-initializer locals, forwarder parameters via <paramref name="scope"/>, and
    /// interpolated strings whose every hole resolves — including the guarded
    /// <c>receiver.GetType().Name</c> convention.
    /// </summary>
    private static string? TryResolveRoutePattern(
        ExpressionSyntax expression,
        SemanticModel model,
        BindingScope? scope,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth <= 0)
        {
            return null;
        }

        expression = Unwrap(expression);

        var constant = model.GetConstantValue(expression, cancellationToken);
        if (constant.HasValue && constant.Value is string constantString)
        {
            return constantString;
        }

        // The guarded GetType().Name convention — checked here (not only at interpolation holes)
        // because it typically arrives via a local: `var groupName = group.GetType().Name;`.
        if (TryResolveGetTypeName(expression, model, scope, cancellationToken, out string? typeName))
        {
            return typeName;
        }

        var symbol = model.GetSymbolInfo(expression, cancellationToken).Symbol;

        if (symbol is IFieldSymbol { Name: nameof(string.Empty), ContainingType.SpecialType: SpecialType.System_String })
        {
            return string.Empty;
        }

        if (symbol is ILocalSymbol local
            && local.DeclaringSyntaxReferences.Length == 1
            && local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax { Initializer.Value: { } initializer })
        {
            return TryResolveRoutePattern(initializer, model, scope, depth - 1, cancellationToken);
        }

        if (symbol is IParameterSymbol parameter && scope is not null
            && scope.TryGet(parameter, out var callerExpr, out var callerModel, out var callerConstant))
        {
            if (callerConstant is not null)
            {
                return callerConstant;
            }

            return callerExpr is not null && callerModel is not null
                ? TryResolveRoutePattern(callerExpr, callerModel, scope.Outer, depth - 1, cancellationToken)
                : null;
        }

        if (expression is InterpolatedStringExpressionSyntax interpolated)
        {
            var builder = new System.Text.StringBuilder();
            foreach (var content in interpolated.Contents)
            {
                switch (content)
                {
                    case InterpolatedStringTextSyntax text:
                        builder.Append(text.TextToken.ValueText);
                        break;
                    case InterpolationSyntax { AlignmentClause: null, FormatClause: null } hole:
                        string? value = TryResolveRoutePattern(hole.Expression, model, scope, depth - 1, cancellationToken);
                        if (value is null)
                        {
                            return null;
                        }

                        builder.Append(value);
                        break;
                    default:
                        return null;
                }
            }

            return builder.ToString();
        }

        return null;
    }

    /// <summary>
    /// The CleanArchitecture prefix convention: a hole of the shape <c>x.GetType().Name</c>.
    /// <c>GetType()</c> returns the RUNTIME type, so folding it to the receiver's static type name
    /// is sound only when no type in this compilation derives from that static type (sealed, or a
    /// verified leaf). Any other receiver refuses — the registration is counted, never guessed.
    /// When <c>x</c> is a forwarder parameter, the guard applies to the CALLER argument's static
    /// type (the parameter's own declared type is typically the abstract group base).
    /// </summary>
    private static bool TryResolveGetTypeName(
        ExpressionSyntax expression,
        SemanticModel model,
        BindingScope? scope,
        CancellationToken cancellationToken,
        out string? typeName)
    {
        typeName = null;
        if (expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Name" } nameAccess
            || Unwrap(nameAccess.Expression) is not InvocationExpressionSyntax getTypeCall
            || model.GetSymbolInfo(getTypeCall, cancellationToken).Symbol is not IMethodSymbol { Name: "GetType", Parameters.Length: 0 })
        {
            return false;
        }

        // Receiver of GetType(): explicit (x.GetType()) or implicit this (GetType()).
        ExpressionSyntax? receiver = getTypeCall.Expression is MemberAccessExpressionSyntax getTypeAccess
            ? Unwrap(getTypeAccess.Expression)
            : null;

        ITypeSymbol? staticType;
        SemanticModel guardModel = model;
        if (receiver is null)
        {
            staticType = model.GetEnclosingSymbol(expression.SpanStart, cancellationToken)?.ContainingType;
        }
        else if (model.GetSymbolInfo(receiver, cancellationToken).Symbol is IParameterSymbol parameter
            && scope is not null
            && scope.TryGet(parameter, out var callerExpr, out var callerModel, out _)
            && callerExpr is not null && callerModel is not null)
        {
            staticType = callerModel.GetTypeInfo(callerExpr, cancellationToken).Type;
            guardModel = callerModel;
        }
        else
        {
            staticType = model.GetTypeInfo(receiver, cancellationToken).Type;
        }

        if (staticType is not INamedTypeSymbol { TypeKind: TypeKind.Class } namedType
            || !IsLeafInCompilation(namedType, guardModel.Compilation, cancellationToken))
        {
            // Matched the convention but the guard refused: report "false" so the caller falls
            // through to the generic resolvers, which will fail and count the registration.
            return false;
        }

        typeName = namedType.Name;
        return true;
    }

    /// <summary>
    /// True when no type in this compilation's source assembly derives from <paramref name="type"/>
    /// — then (and only then) <c>GetType().Name</c> on a receiver of that static type equals the
    /// type's declared name. Sealed classes are leaves by definition.
    /// </summary>
    private static bool IsLeafInCompilation(INamedTypeSymbol type, Compilation compilation, CancellationToken cancellationToken)
    {
        if (type.IsSealed)
        {
            return true;
        }

        var stack = new Stack<INamespaceOrTypeSymbol>();
        stack.Push(compilation.Assembly.GlobalNamespace);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var member in stack.Pop().GetMembers())
            {
                if (member is INamespaceSymbol ns)
                {
                    stack.Push(ns);
                }
                else if (member is INamedTypeSymbol candidate)
                {
                    for (var baseType = candidate.BaseType; baseType is not null; baseType = baseType.BaseType)
                    {
                        if (SymbolEqualityComparer.Default.Equals(baseType.OriginalDefinition, type.OriginalDefinition))
                        {
                            return false;
                        }
                    }

                    stack.Push(candidate);
                }
            }
        }

        return true;
    }

    // ---- group prefix resolution -----------------------------------------------------------------

    /// <summary>
    /// The prefixes a route group can have: one, or several when the method that registers is called for several
    /// groups. A <see cref="Reason"/> says that at least one of them is not known.
    /// </summary>
    private sealed record GroupPrefixes(IReadOnlyList<string> Values, string? Reason)
    {
        public static GroupPrefixes Of(string prefix) => new([prefix], null);

        public static GroupPrefixes Refused(string reason) => new([], reason);

        public static GroupPrefixes Union(IReadOnlyCollection<GroupPrefixes> parts) =>
            new([.. parts.SelectMany(static p => p.Values).Distinct(StringComparer.Ordinal)], parts.Select(static p => p.Reason).FirstOrDefault(static r => r is not null));
    }

    /// <summary>
    /// Traces the receiver of a Map* call back to its route-group prefix. Follows locals to their
    /// initializers, fluent convention chains back to their receivers, framework MapGroup calls
    /// (recursing for nested groups), in-source MapGroup forwarders (the guarded convention), a helper
    /// object to the constructor argument it was made with, and a parameter of a private method to the
    /// calls of that method. Answers with a reason whenever a receiver that could carry a prefix
    /// cannot be traced: count, never guess.
    /// </summary>
    private static GroupPrefixes TraceGroupPrefix(
        ExpressionSyntax? receiver,
        SemanticModel model,
        BindingScope? scope,
        int hops,
        CancellationToken cancellationToken)
    {
        if (receiver is null)
        {
            return GroupPrefixes.Of(string.Empty);
        }

        var expression = Unwrap(receiver);
        for (int hop = 0; hop < hops; hop++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            expression = Unwrap(expression);

            if (expression is InvocationExpressionSyntax invocation
                && model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol method)
            {
                var original = OriginalOf(method);

                if (original.Name == "MapGroup" && IsFrameworkMapMethod(original))
                {
                    return ResolveFrameworkMapGroup(invocation, method, model, scope, hops - hop - 1, cancellationToken);
                }

                if (original.Name == "MapGroup" && SymbolFacts.IsInSource(original))
                {
                    return ResolveMapGroupForwarder(invocation, method, original, model, scope, hops - hop - 1, cancellationToken);
                }

                // Fluent convention chain (WithTags(...).RequireRateLimiting(...)): an extension
                // whose constructed return type is exactly its receiver's type returns the same
                // builder — step through to the receiver. Anything else is not a pass-through.
                if (method.ReducedFrom is not null
                    && invocation.Expression is MemberAccessExpressionSyntax chainAccess
                    && SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ReceiverType))
                {
                    expression = chainAccess.Expression;
                    continue;
                }

                return Terminal(invocation, model, cancellationToken);
            }

            var symbol = model.GetSymbolInfo(expression, cancellationToken).Symbol;
            if (InitializerOf(symbol, cancellationToken) is { } initializer)
            {
                expression = initializer;
                continue;
            }

            if (symbol is IParameterSymbol parameter && scope is not null
                && scope.TryGet(parameter, out var callerExpr, out var callerModel, out _)
                && callerExpr is not null && callerModel is not null)
            {
                // Cross back into the caller: from here on the caller's model governs.
                return TraceGroupPrefix(callerExpr, callerModel, scope.Outer, hops - hop - 1, cancellationToken);
            }

            var terminal = Terminal(expression, model, cancellationToken);
            if (terminal.Reason is null || symbol is null)
            {
                return terminal;
            }

            if (scope?.Instance is { } instance && ConstructorParameterOf(symbol, model.Compilation, cancellationToken) is { } held)
            {
                return TraceHeldGroup(held, instance.Expression, instance.Model, scope.Outer, hops - hop - 1, cancellationToken);
            }

            int left = hops - hop - CallerHopCost;
            return symbol is IParameterSymbol passed
                && FollowCalls(passed, model, (argument, at) => TraceGroupPrefix(argument, at, scope: null, left, cancellationToken), cancellationToken) is { } followed
                    ? followed
                    : terminal;
        }

        return GroupPrefixes.Refused("group receiver chain exceeds the traceable depth");
    }

    /// <summary>
    /// The prefix of a group that a helper object holds: <paramref name="held"/> is the constructor parameter it came
    /// in through, <paramref name="instance"/> the object. Follows the object to the place that creates it.
    /// </summary>
    private static GroupPrefixes TraceHeldGroup(
        IParameterSymbol held,
        ExpressionSyntax instance,
        SemanticModel model,
        BindingScope? scope,
        int hops,
        CancellationToken cancellationToken)
    {
        var refused = GroupPrefixes.Refused($"the helper object {Describe(instance)} cannot be traced to the place that creates it");
        for (int hop = 0; hop < hops; hop++)
        {
            instance = Unwrap(instance);
            if (instance is BaseObjectCreationExpressionSyntax { ArgumentList: { } arguments } creation)
            {
                return model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol constructor
                    && SymbolEqualityComparer.Default.Equals(constructor.OriginalDefinition, held.ContainingSymbol)
                    && FindArgumentExpression(arguments, constructor, held.Name, out _) is { } argument
                        ? TraceGroupPrefix(argument, model, scope, hops - hop - 1, cancellationToken)
                        : refused;
            }

            var symbol = model.GetSymbolInfo(instance, cancellationToken).Symbol;
            if (InitializerOf(symbol, cancellationToken) is { } initializer)
            {
                instance = initializer;
                continue;
            }

            if (symbol is not IParameterSymbol parameter)
            {
                return refused;
            }

            if (scope is not null && scope.TryGet(parameter, out var callerExpr, out var callerModel, out _))
            {
                return callerExpr is not null && callerModel is not null
                    ? TraceHeldGroup(held, callerExpr, callerModel, scope.Outer, hops - hop - 1, cancellationToken)
                    : refused;
            }

            int left = hops - hop - CallerHopCost;
            return FollowCalls(parameter, model, (argument, at) => TraceHeldGroup(held, argument, at, scope: null, left, cancellationToken), cancellationToken) ?? refused;
        }

        return refused;
    }

    /// <summary>
    /// Answers for a parameter by answering for what each call passes. Only where every call can be seen in
    /// the file at hand, which is also what an incremental run reads again: a local function, or a private method of a
    /// type declared in one file. Null for any other method.
    /// </summary>
    private static GroupPrefixes? FollowCalls(
        IParameterSymbol parameter,
        SemanticModel model,
        Func<ExpressionSyntax, SemanticModel, GroupPrefixes> trace,
        CancellationToken cancellationToken)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method
            || DeclarationTreeOf(method) is not { } tree
            || !model.Compilation.ContainsSyntaxTree(tree)
            || !(method.MethodKind == MethodKind.LocalFunction
                || (method is { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Private }
                    && method.ContainingType.DeclaringSyntaxReferences.All(r => r.SyntaxTree == tree))))
        {
            return null;
        }

        var at = model.SyntaxTree == tree ? model : model.Compilation.GetSemanticModel(tree);
        var parts = new List<GroupPrefixes>();
        foreach (var name in tree.GetRoot(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>().Where(n => n.Identifier.ValueText == method.Name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (at.GetSymbolInfo(name, cancellationToken).Symbol is not IMethodSymbol asResolved
                || !SymbolEqualityComparer.Default.Equals(OriginalOf(asResolved), method.OriginalDefinition))
            {
                continue;
            }

            ExpressionSyntax callee = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name;
            if (callee.Parent is not InvocationExpressionSyntax call || call.Expression != callee)
            {
                return GroupPrefixes.Refused($"'{method.Name}' is also handed on as a delegate, so not every group it is called for can be seen");
            }

            var argument = asResolved.ReducedFrom is not null && parameter.Ordinal == 0
                ? (callee as MemberAccessExpressionSyntax)?.Expression
                : FindArgumentExpression(call, asResolved, parameter.Name, out _);
            parts.Add(argument is null ? GroupPrefixes.Refused($"a call of '{method.Name}' does not name its route group") : trace(argument, at));
        }

        return parts.Count == 0 ? GroupPrefixes.Refused($"'{method.Name}' is not called in its own type") : GroupPrefixes.Union(parts);
    }

    /// <summary>
    /// The constructor parameter a member of a helper object stands for: a primary constructor's parameter itself, or a
    /// read-only field or property that is given one, where it is declared or in the only constructor.
    /// </summary>
    private static IParameterSymbol? ConstructorParameterOf(ISymbol member, Compilation compilation, CancellationToken cancellationToken)
    {
        member = member.OriginalDefinition;
        if (member is IParameterSymbol parameter)
        {
            return IsConstructorParameter(parameter) ? parameter : null;
        }

        if (member is not (IFieldSymbol { IsReadOnly: true, IsStatic: false } or IPropertySymbol { SetMethod: null, IsStatic: false })
            || member.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        var declaration = member.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        var value = declaration switch
        {
            VariableDeclaratorSyntax field => field.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            _ => null,
        };

        if (!compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        {
            return null;
        }

        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        if (value is null)
        {
            var constructors = member.ContainingType.InstanceConstructors.Where(static c => !c.IsImplicitlyDeclared).ToList();
            if (constructors.Count != 1
                || constructors[0].DeclaringSyntaxReferences.Length != 1
                || constructors[0].DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not ConstructorDeclarationSyntax constructor)
            {
                return null;
            }

            model = compilation.GetSemanticModel(constructor.SyntaxTree);
            var assignments = constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Where(a => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left, cancellationToken).Symbol, member)).ToList();
            if (assignments.Count != 1)
            {
                return null;
            }

            value = assignments[0].Right;
        }

        // _group = group ?? throw new ArgumentNullException(nameof(group))
        if (Unwrap(value) is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression, Right: ThrowExpressionSyntax } orThrow)
        {
            value = orThrow.Left;
        }

        return model.GetSymbolInfo(Unwrap(value), cancellationToken).Symbol is IParameterSymbol given && IsConstructorParameter(given) ? given : null;
    }

    private static bool IsConstructorParameter(IParameterSymbol parameter) =>
        parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor };

    /// <summary>What a local is declared with.</summary>
    private static ExpressionSyntax? InitializerOf(ISymbol? symbol, CancellationToken cancellationToken) =>
        symbol is ILocalSymbol { DeclaringSyntaxReferences.Length: 1 } local
        && local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax { Initializer.Value: { } value }
            ? value
            : null;

    private static GroupPrefixes ResolveFrameworkMapGroup(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        SemanticModel model,
        BindingScope? scope,
        int hops,
        CancellationToken cancellationToken)
    {
        var patternParam = asResolved.Parameters.FirstOrDefault(p => p.Type.SpecialType == SpecialType.System_String);
        if (patternParam is null)
        {
            return GroupPrefixes.Refused("MapGroup overload takes a non-string route pattern");
        }

        var patternExpr = FindArgumentExpression(invocation, asResolved, patternParam.Name, out bool omitted);
        string? segment = omitted
            ? DefaultPatternValue(patternParam)
            : patternExpr is null ? null : TryResolveRoutePattern(patternExpr, model, scope, MaxResolutionDepth, cancellationToken);
        if (segment is null)
        {
            return GroupPrefixes.Refused($"group prefix does not resolve to a compile-time string ({Describe(patternExpr)})");
        }

        var parents = TraceGroupPrefix(ReceiverOf(invocation, asResolved), model, scope, hops, cancellationToken);
        return parents with { Values = [.. parents.Values.Select(parent => CombinePrefix(parent, segment))] };
    }

    /// <summary>
    /// Folds a single-hop in-source MapGroup forwarder (the CleanArchitecture convention:
    /// <c>MapGroup(this WebApplication app, EndpointGroupBase group)</c> returning
    /// <c>app.MapGroup($"/api/{group.GetType().Name}")</c>). The forwarder's parameters are bound to
    /// the caller's argument expressions so the interpolation and the inner receiver resolve — and
    /// the <c>GetType().Name</c> leaf guard applies to the caller's static argument type.
    /// </summary>
    private static GroupPrefixes ResolveMapGroupForwarder(
        InvocationExpressionSyntax invocation,
        IMethodSymbol asResolved,
        IMethodSymbol original,
        SemanticModel model,
        BindingScope? outer,
        int hops,
        CancellationToken cancellationToken)
    {
        if (DeclarationTreeOf(original) is not { } tree || !model.Compilation.ContainsSyntaxTree(tree))
        {
            return GroupPrefixes.Refused($"'{original.Name}' is declared in another project — its body cannot be folded from this compilation");
        }

        if (BodyOf(original.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)) is not { } body)
        {
            return GroupPrefixes.Refused($"'{original.Name}' has no inspectable body");
        }

        var scope = BindArguments(invocation, asResolved, model, outer);
        var forwarderModel = model.Compilation.GetSemanticModel(tree);
        foreach (var inner in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (forwarderModel.GetSymbolInfo(inner, cancellationToken).Symbol is not IMethodSymbol innerMethod)
            {
                continue;
            }

            var innerOriginal = OriginalOf(innerMethod);
            if (innerOriginal.Name != "MapGroup" || !IsFrameworkMapMethod(innerOriginal))
            {
                continue;
            }

            return ResolveFrameworkMapGroup(inner, innerMethod, forwarderModel, scope, hops, cancellationToken);
        }

        return GroupPrefixes.Refused($"'{original.Name}' does not forward to the framework MapGroup in a single hop");
    }

    /// <summary>
    /// Binds a forwarder's parameters to the caller's arguments (receiver included for the
    /// extension this-parameter, so the inner builder receiver can cross back to the caller), and an
    /// instance method to the object it is called on.
    /// </summary>
    private static BindingScope BindArguments(InvocationExpressionSyntax invocation, IMethodSymbol asResolved, SemanticModel model, BindingScope? outer)
    {
        var original = OriginalOf(asResolved);
        var callee = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
        var scope = new BindingScope(outer) { Instance = !original.IsStatic && callee is not null ? (callee, model) : null };
        if (asResolved.ReducedFrom is not null && callee is not null && original.Parameters.Length > 0)
        {
            scope.Bind(original.Parameters[0], callee, model);
        }

        foreach (var parameter in original.Parameters)
        {
            if (FindArgumentExpression(invocation, asResolved, parameter.Name, out bool omitted) is { } argument)
            {
                scope.Bind(parameter, argument, model);
            }
            else if (omitted && parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is string defaultValue)
            {
                scope.BindConstant(parameter, defaultValue);
            }
        }

        return scope;
    }

    /// <summary>
    /// End of the receiver chain: a RouteGroupBuilder we failed to trace (or the ambiguous
    /// IEndpointRouteBuilder interface, which may hold a group at runtime) is refused; any other
    /// concrete builder type (WebApplication, ...) carries no prefix.
    /// </summary>
    private static GroupPrefixes Terminal(ExpressionSyntax expression, SemanticModel model, CancellationToken cancellationToken) =>
        model.GetTypeInfo(expression, cancellationToken).Type switch
        {
            { Name: "RouteGroupBuilder" } type when type.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Routing" =>
                GroupPrefixes.Refused("receiver is a route group whose MapGroup origin cannot be traced statically"),
            { TypeKind: TypeKind.Interface, Name: "IEndpointRouteBuilder" } =>
                GroupPrefixes.Refused("receiver is an IEndpointRouteBuilder parameter — it may carry a group prefix at runtime that cannot be seen statically"),
            _ => GroupPrefixes.Of(string.Empty),
        };

    // ---- composition -------------------------------------------------------------------------------

    /// <summary>Prefix of a nested group: parent prefix + this group's segment (no trailing-slash trim yet).</summary>
    private static string CombinePrefix(string parent, string segment) =>
        parent.Length == 0 ? segment : parent + "/" + segment;

    /// <summary>
    /// Composes the effective route template: prefix + "/" + pattern, duplicate slashes collapsed,
    /// a single trailing slash trimmed, always rooted; the bare root route stays "/".
    /// </summary>
    internal static string ComposeTemplate(string prefix, string pattern)
    {
        string combined = "/" + prefix + "/" + pattern;
        var builder = new System.Text.StringBuilder(combined.Length);
        foreach (char c in combined)
        {
            if (c == '/' && builder.Length > 0 && builder[^1] == '/')
            {
                continue;
            }

            builder.Append(c);
        }

        if (builder.Length > 1 && builder[^1] == '/')
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case CastExpressionSyntax cast:
                    expression = cast.Expression;
                    break;
                default:
                    return expression;
            }
        }
    }

    private static string Describe(ExpressionSyntax? expression) =>
        expression is null ? "no pattern argument" : $"'{Truncate(expression.ToString(), 60)}'";

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
