using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Slnmap.Core.Routing;

namespace Slnmap.Analysis;

/// <summary>
/// The outcome of classifying one controller method: zero or more resolved routes, zero or more
/// counted refusals, and whether the method marks its class as conventionally routed (a different
/// routing system — noted, not counted). A method that is not an action at all (not public, not
/// ordinary, [NonAction], not on a controller) classifies to null.
/// </summary>
/// <remarks>
/// <see cref="RouteTokenSegments"/> is aligned with <see cref="Routes"/>: for each route, the
/// zero-based indexes of its path segments that contain a substituted [controller]/[action]/[area]
/// token value (v0.14.0) — the only segments an MVC <c>RouteTokenTransformerConvention</c> rewrites.
/// </remarks>
internal sealed record ControllerActionClassification(
    IReadOnlyList<(string Verb, string Template)> Routes,
    IReadOnlyList<string> UnresolvedReasons,
    bool IsConventionallyRouted,
    IReadOnlyList<IReadOnlyList<int>>? RouteTokenSegments = null,
    bool RouteAttributesUnresolved = false);

/// <summary>
/// Pure semantic-model extraction for attribute-routed ASP.NET Core controllers (the v1.1
/// controller-endpoints investigation). Everything reads <see cref="ISymbol.GetAttributes"/> —
/// attribute constructor arguments are compile-time constants by definition, so unlike the
/// Minimal-API extractor there is no constant folding, receiver tracing, or forwarder machinery.
/// Selector semantics mirror MVC's own model: attributes carrying a route template each produce a
/// route; template-less verb attributes constrain those routes (or, with no templated attribute,
/// use the class-level template alone). Deterministic-or-declared throughout: anything outside
/// the supported shapes is counted with a reason, never guessed.
/// </summary>
internal static partial class ControllerEndpointFacts
{
    private const string MvcNamespace = "Microsoft.AspNetCore.Mvc";

    private static readonly Dictionary<string, string> VerbAttributes = new(StringComparer.Ordinal)
    {
        ["HttpGetAttribute"] = "GET",
        ["HttpPostAttribute"] = "POST",
        ["HttpPutAttribute"] = "PUT",
        ["HttpDeleteAttribute"] = "DELETE",
        ["HttpPatchAttribute"] = "PATCH",
    };

    private static readonly string[] UnsupportedVerbAttributes =
        ["HttpHeadAttribute", "HttpOptionsAttribute", "AcceptVerbsAttribute"];

    [GeneratedRegex(@"\[(\w+)\]")]
    private static partial Regex RouteToken();

    /// <summary>
    /// Classifies a method declaration as a controller action (or not). Returns null when the
    /// method cannot be an action (wrong shape, [NonAction], not on a controller type) — callers
    /// emit nothing and count nothing for those.
    /// </summary>
    public static ControllerActionClassification? Classify(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary
            || method.DeclaredAccessibility != Accessibility.Public
            || method.IsStatic)
        {
            return null;
        }

        var type = method.ContainingType;
        if (type is null || !IsController(type))
        {
            return null;
        }

        if (HasAttribute(method, "NonActionAttribute"))
        {
            return null;
        }

        // Gather the action's routing attributes.
        var templatedProviders = new List<(string? Verb, string Template)>();
        var bareVerbs = new List<string>();
        var refusals = new List<string>();
        foreach (var attribute in method.GetAttributes())
        {
            if (attribute.AttributeClass is not { } attributeClass || !IsMvcAttribute(attributeClass))
            {
                continue;
            }

            string name = attributeClass.Name;
            if (VerbAttributes.TryGetValue(name, out string? verb))
            {
                if (FirstStringArgument(attribute) is { } template)
                {
                    templatedProviders.Add((verb, template));
                }
                else
                {
                    bareVerbs.Add(verb);
                }
            }
            else if (name == "RouteAttribute")
            {
                if (FirstStringArgument(attribute) is { } template)
                {
                    templatedProviders.Add((null, template));
                }
            }
            else if (UnsupportedVerbAttributes.Contains(name, StringComparer.Ordinal))
            {
                refusals.Add($"'{name[..^"Attribute".Length]}' is outside the modeled verb set (GET/POST/PUT/DELETE/PATCH)");
            }
        }

        var classTemplates = CollectClassRouteTemplates(type);

        // No template anywhere = conventional routing (bare verb attributes are just verb
        // constraints on conventional routes — the eShop Identity shape). A different routing
        // system working as designed: noted once per class, never counted as a failure.
        bool hasAnyTemplate = classTemplates.Count > 0 || templatedProviders.Count > 0;
        if (!hasAnyTemplate)
        {
            // Route attributes that are written but whose types don't bind (the project wasn't
            // restored, or a reference is missing) are not conventional routing: saying so would
            // be a false statement about the code (v0.14.1, BACKLOG MED item).
            if (HasUnresolvedRouteAttribute(method))
            {
                return new ControllerActionClassification([], refusals, IsConventionallyRouted: false, RouteAttributesUnresolved: true);
            }

            return refusals.Count > 0
                ? new ControllerActionClassification([], refusals, IsConventionallyRouted: false)
                : new ControllerActionClassification([], [], IsConventionallyRouted: true);
        }

        // Attribute-routed action on an abstract controller: the [controller] token (and the
        // route table entry itself) binds to each derived type at runtime — one route per
        // derivative. Counted, not enumerated (v1.2 candidate; zero live field samples).
        if (type.IsAbstract)
        {
            refusals.Add($"declared on abstract controller '{type.Name}' — its route binds to each derived type; not enumerated");
            return new ControllerActionClassification([], refusals, IsConventionallyRouted: false);
        }

        // MVC selector semantics: every templated provider yields a route; its verb is its own
        // (verb attributes) unioned with the template-less verb attributes. A templated [Route]
        // takes the bare-verb constraints; with no verb anywhere the action matches every HTTP
        // verb — refused, because picking one would be a guess.
        var routes = new List<(string Verb, string Template)>();
        var tokenSegments = new List<IReadOnlyList<int>>();
        if (templatedProviders.Count > 0)
        {
            foreach (var (providerVerb, template) in templatedProviders)
            {
                var verbs = providerVerb is null ? bareVerbs : [providerVerb, .. bareVerbs];
                if (verbs.Count == 0)
                {
                    refusals.Add($"route '{template}' has no HTTP-verb attribute — it matches every verb");
                    continue;
                }

                foreach (string verb in verbs.Distinct(StringComparer.Ordinal))
                {
                    AddComposedRoutes(routes, tokenSegments, refusals, classTemplates, template, verb, method, type);
                }
            }
        }
        else
        {
            // Bare verb attributes only: the class template alone carries the route. A public
            // method with NO routing attributes at all on a class-routed controller is still an
            // action — matching every verb, refused for the same reason as above.
            if (bareVerbs.Count == 0 && refusals.Count == 0)
            {
                refusals.Add("action has no HTTP-verb attribute — it matches every verb");
            }

            foreach (string verb in bareVerbs.Distinct(StringComparer.Ordinal))
            {
                AddComposedRoutes(routes, tokenSegments, refusals, classTemplates, actionTemplate: null, verb, method, type);
            }
        }

        return new ControllerActionClassification(routes, refusals, IsConventionallyRouted: false, tokenSegments);
    }

    /// <summary>
    /// True when the type transitively derives from <c>Microsoft.AspNetCore.Mvc.ControllerBase</c>
    /// (covers <c>Controller</c>), and is not opted out via [NonController]. The base-chain walk
    /// runs FIRST: it is pure symbol-pointer chasing, while GetAttributes() binds attribute data —
    /// on a large solution this check runs for every method in every class with a base list, and
    /// almost none of them are controllers.
    ///
    /// v0.13.1 (reports/v0131-poco-controller-investigation.md): ASP.NET Core's REAL controller
    /// discovery (<c>Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider.IsController</c>)
    /// has never required <c>ControllerBase</c> derivation at all — a "POCO controller" (public,
    /// concrete, non-generic, name ending in <c>Controller</c> or <c>[Controller]</c>-attributed,
    /// not opted out via <c>[NonController]</c>) is an equally real controller. Confirmed against
    /// the real `gothinkster/aspnetcore-realworld-example-app`: `UserController`/`UsersController`
    /// use exactly this shape and were previously invisible to this extractor entirely (a 0/22
    /// cross-stack-linking regression traced back to here, not to the linker). Checked SECOND,
    /// after the ControllerBase walk fails — the common case (a real ControllerBase-derived
    /// controller) never pays this extra check.
    /// </summary>
    public static bool IsController(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType.Name == "ControllerBase" && IsMvcType(baseType))
            {
                return !HasAttribute(type, "NonControllerAttribute");
            }
        }

        return IsPocoController(type);
    }

    /// <summary>
    /// ASP.NET Core's own POCO-controller discovery rule, replicated from
    /// <c>ControllerFeatureProvider.IsController</c> (a public, documented, stable framework
    /// contract — not a guess): public, a concrete (non-abstract) class, no generic type
    /// parameters, name ends in "Controller" (case-insensitive, ASP.NET's own comparison) OR is
    /// decorated with <c>[Controller]</c>, and not opted out via <c>[NonController]</c>.
    /// </summary>
    private static bool IsPocoController(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class
        && type.DeclaredAccessibility == Accessibility.Public
        && !type.IsAbstract
        && !type.IsGenericType
        && (type.Name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) || HasAttribute(type, "ControllerAttribute"))
        && !HasAttribute(type, "NonControllerAttribute");

    /// <summary>
    /// True when <paramref name="method"/> is action-shaped on its own terms — public, ordinary,
    /// non-static, not <c>[NonAction]</c> — independent of whether its containing type classifies
    /// as a controller at all. Exposed for <see cref="Slnmap.Analysis.DocumentWalker"/>'s
    /// syntactic-candidate disclosure (v0.13.1): a class that LOOKS controller-ish but fails
    /// <see cref="IsController"/> must be disclosed with a reason, never silently skipped — this
    /// lets the caller distinguish "not a controller" from "not even an action-shaped method"
    /// without duplicating <see cref="Classify"/>'s own logic.
    /// </summary>
    public static bool IsActionShaped(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary
        && method.DeclaredAccessibility == Accessibility.Public
        && !method.IsStatic
        && !HasAttribute(method, "NonActionAttribute");

    /// <summary>
    /// The class-level [Route] templates: the type's own if declared, else the nearest base
    /// class's (RouteAttribute is Inherited = true; ASP.NET honors the most-derived declarations).
    /// </summary>
    private static IReadOnlyList<string> CollectClassRouteTemplates(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            var templates = current.GetAttributes()
                .Where(a => a.AttributeClass is { Name: "RouteAttribute" } attributeClass && IsMvcAttribute(attributeClass))
                .Select(FirstStringArgument)
                .OfType<string>()
                .ToList();
            if (templates.Count > 0)
            {
                return templates;
            }
        }

        return [];
    }

    /// <summary>
    /// Composes class × action templates for one verb, substitutes tokens, and appends the result
    /// — or a refusal when a token cannot be resolved. An action template starting with '/' or
    /// '~/' is absolute and ignores the class prefix (ASP.NET's own rule).
    /// </summary>
    private static void AddComposedRoutes(
        List<(string Verb, string Template)> routes,
        List<IReadOnlyList<int>> tokenSegments,
        List<string> refusals,
        IReadOnlyList<string> classTemplates,
        string? actionTemplate,
        string verb,
        IMethodSymbol method,
        INamedTypeSymbol type)
    {
        var combined = new List<string>();
        if (actionTemplate is not null && IsAbsolute(actionTemplate, out string absolute))
        {
            combined.Add(absolute);
        }
        else if (classTemplates.Count == 0)
        {
            if (actionTemplate is not null)
            {
                combined.Add(actionTemplate);
            }
        }
        else
        {
            foreach (string classTemplate in classTemplates)
            {
                combined.Add(actionTemplate is null ? classTemplate : classTemplate + "/" + actionTemplate);
            }
        }

        foreach (string template in combined)
        {
            if (TrySubstituteTokens(template, method, type, out string substituted, out string? reason))
            {
                routes.Add((verb, EndpointFacts.ComposeTemplate(string.Empty, substituted)));

                // Same substitution again with each token value wrapped in a marker, so the
                // composed route reveals which segments carry a token value.
                TrySubstituteTokens(template, method, type, out string marked, out _, markTokens: true);
                tokenSegments.Add(TokenSegmentIndexes(EndpointFacts.ComposeTemplate(string.Empty, marked)));
            }
            else
            {
                refusals.Add(reason!);
            }
        }
    }

    private static bool IsAbsolute(string template, out string normalized)
    {
        if (template.StartsWith("~/", StringComparison.Ordinal))
        {
            normalized = template[1..];
            return true;
        }

        if (template.StartsWith('/'))
        {
            normalized = template;
            return true;
        }

        normalized = template;
        return false;
    }

    /// <summary>
    /// Substitutes the MVC route tokens, case-insensitively: [controller] = class name minus a
    /// trailing "Controller", [action] = method name minus a trailing "Async" (MVC's action-name
    /// convention), [area] = the [Area("…")] value. Any other token — or [area] without an [Area]
    /// attribute — refuses.
    /// </summary>
    private static bool TrySubstituteTokens(
        string template,
        IMethodSymbol method,
        INamedTypeSymbol type,
        out string substituted,
        out string? reason,
        bool markTokens = false)
    {
        string? failure = null;
        string Mark(string value) => markTokens ? TokenMarker + value : value;
        substituted = RouteToken().Replace(template, match =>
        {
            string token = match.Groups[1].Value;
            if (token.Equals("controller", StringComparison.OrdinalIgnoreCase))
            {
                return Mark(TrimSuffix(type.Name, "Controller"));
            }

            if (token.Equals("action", StringComparison.OrdinalIgnoreCase))
            {
                return Mark(TrimSuffix(method.Name, "Async"));
            }

            if (token.Equals("area", StringComparison.OrdinalIgnoreCase))
            {
                if (FindAreaName(type) is { } area)
                {
                    return Mark(area);
                }

                failure = $"route '{template}' uses [area] but the controller has no [Area] attribute";
                return match.Value;
            }

            failure = $"route '{template}' uses unrecognized token [{token}]";
            return match.Value;
        });

        reason = failure;
        return failure is null;
    }

    /// <summary>A character no route template or C# identifier contains.</summary>
    private const char TokenMarker = '';

    /// <summary>
    /// Indexes of the segments of a marked, composed route that contain a token value — split the
    /// way the query side's skeleton splits them (<see cref="RouteTemplateText.PathSegments"/>),
    /// so a <c>/</c> inside a parameter before the token (a regex constraint) does not shift them.
    /// </summary>
    private static IReadOnlyList<int> TokenSegmentIndexes(string markedComposed)
    {
        string[] segments = RouteTemplateText.PathSegments(markedComposed);
        var indexes = new List<int>();
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Contains(TokenMarker, StringComparison.Ordinal))
            {
                indexes.Add(i);
            }
        }

        return indexes;
    }

    private static string? FindAreaName(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            var area = current.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass is { Name: "AreaAttribute" } attributeClass && IsMvcAttribute(attributeClass));
            if (area is not null)
            {
                return FirstStringArgument(area);
            }
        }

        return null;
    }

    private static string TrimSuffix(string name, string suffix) =>
        name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal)
            ? name[..^suffix.Length]
            : name;

    private static string? FirstStringArgument(AttributeData attribute) =>
        attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is string s
            ? s
            : null;

    /// <summary>
    /// True when the controller — the class, a base class, or ANY of their methods — carries a
    /// <c>[Route]</c> or <c>[Http*]</c> attribute whose type does not resolve (an error type,
    /// matched by the name as written, with or without the <c>Attribute</c> suffix). A class-level
    /// fact: with method-only routes, an attribute-less helper method on the same controller must
    /// not get the class called conventionally routed (QA review of v0.14.1).
    /// </summary>
    private static bool HasUnresolvedRouteAttribute(IMethodSymbol method)
    {
        if (method.GetAttributes().Any(IsUnresolvedRouteAttribute))
        {
            return true;
        }

        for (INamedTypeSymbol? current = method.ContainingType; current is not null; current = current.BaseType)
        {
            if (current.GetAttributes().Any(IsUnresolvedRouteAttribute)
                || current.GetMembers().OfType<IMethodSymbol>().Any(m => m.GetAttributes().Any(IsUnresolvedRouteAttribute)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnresolvedRouteAttribute(AttributeData attribute)
    {
        if (attribute.AttributeClass is not { TypeKind: TypeKind.Error } attributeClass)
        {
            return false;
        }

        string name = attributeClass.Name.EndsWith("Attribute", StringComparison.Ordinal)
            ? attributeClass.Name
            : attributeClass.Name + "Attribute";
        return name == "RouteAttribute" || VerbAttributes.ContainsKey(name);
    }

    /// <summary>
    /// True when <paramref name="symbol"/> carries the MVC attribute <paramref name="attributeName"/>.
    /// An attribute whose type doesn't resolve (an unrestored project) still counts, matched by the
    /// name as written: an unresolved <c>[NonAction]</c> means the same thing to the reader.
    /// </summary>
    private static bool HasAttribute(ISymbol symbol, string attributeName) =>
        symbol.GetAttributes().Any(a => a.AttributeClass is { } attributeClass
            && (attributeClass.TypeKind == TypeKind.Error
                ? attributeClass.Name == attributeName || attributeClass.Name + "Attribute" == attributeName
                : attributeClass.Name == attributeName && IsMvcAttribute(attributeClass)));

    private static bool IsMvcAttribute(INamedTypeSymbol attributeClass) =>
        attributeClass.ContainingNamespace?.ToDisplayString() == MvcNamespace;

    private static bool IsMvcType(INamedTypeSymbol type) =>
        type.ContainingNamespace?.ToDisplayString() == MvcNamespace;
}
