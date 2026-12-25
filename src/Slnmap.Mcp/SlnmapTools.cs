using System.ComponentModel;
using ModelContextProtocol.Server;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The MCP tool surface over the Slnmap code graph. Each tool reads from the graph store per call
/// (no graph is held in memory); inputs are fully qualified names, not internal ids. Logic lives in
/// <see cref="SlnmapQueries"/>; these methods only bind MCP arguments and the injected store.
/// </summary>
[McpServerToolType]
public static class SlnmapTools
{
    /// <summary>
    /// Liveness check kept callable in-process (e.g. from tests), but intentionally NOT decorated as an
    /// MCP tool — the advertised surface is exactly the fifteen documented, read-only tools.
    /// </summary>
    public static string Ping() => "pong";

    [McpServerTool(Name = "find_symbol")]
    [Description(
        "Search the code graph for symbols by name or fully qualified name (FQN). Each match comes " +
        "with its kind, FQN and file, shortest FQN first; the output states the exact total. Results " +
        "come 20 per call (50 with a kind filter); when more exist the output says which offset " +
        "fetches the next page. An FQN alone does not reveal whether a member is " +
        "an explicit interface implementation (those collapse to the Type.Member(params) form), so " +
        "when several symbols share an FQN all are returned — disambiguate by kind. " +
        "After `analyze-ts`, React components, hooks and source files are symbols too (kinds " +
        "FrontendComponent, FrontendHook, FrontendModule; FQN \"src/path/File.tsx#Name\" for the first " +
        "two, the relative path for a module). " +
        "Example: {\"query\": \"IShape\", \"kind\": \"Interface\"}")]
    public static Task<string> FindSymbol(
        IGraphStore store,
        [Description("Text matched against symbol name and FQN (case-insensitive substring).")] string query,
        [Description("Optional kind filter: Namespace, Class, Interface, Struct, Record, Enum, EnumMember, Delegate, Method, Constructor, Property, Field, Event, Endpoint, FrontendModule, FrontendComponent, FrontendHook, UnresolvedReference.")] string? kind = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindSymbolAsync(query, kind, offset, cancellationToken);

    [McpServerTool(Name = "get_dependencies")]
    [Description(
        "List a symbol's dependencies grouped by relationship kind (Calls, Implements, Inherits, " +
        "References; for frontend code Imports, ReExports, Renders, UsesHook), with optional " +
        "transitive depth. Pass the symbol's fully qualified name. " +
        "direction 'outgoing' = what this symbol depends on; 'incoming' = what depends on this symbol. " +
        "depth is 1-3. Results come 50 per call; when more exist the output says which offset " +
        "fetches the next page. " +
        "Example: {\"fqn\": \"Fixture.Lib.Circle.Area()\", \"direction\": \"incoming\", \"depth\": 1}")]
    public static Task<string> GetDependencies(
        IGraphStore store,
        [Description("Fully qualified name of the symbol.")] string fqn,
        [Description("'outgoing' (what it depends on) or 'incoming' (what depends on it).")] string direction = "outgoing",
        [Description("Transitive depth, 1-3.")] int depth = 1,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetDependenciesAsync(fqn, direction, depth, offset, cancellationToken);

    [McpServerTool(Name = "impact_analysis")]
    [Description(
        "Answer \"what breaks if I change this symbol?\". Returns every symbol that transitively " +
        "depends on the given FQN (depth 5; 30 for a React component or hook, and the answer says when it " +
        "stops at the limit): counts first (totals by project and by kind), then the " +
        "dependent list nearest-first. When the target is an interface or an interface member, its " +
        "concrete implementations/overrides and their dependents are included — that is the point of " +
        "the tool. A class member also counts the callers of the interface member it implements, and a " +
        "mediator handler (MediatR / Mediator) continues from its request type to whatever sends it, so a " +
        "service or a handler reaches its endpoints. On a C# handler method backing an HTTP endpoint (after `slnmap link` has run), " +
        "the walk continues through the endpoint to its frontend callers — \"what breaks in the " +
        "React app if I change this handler?\" is a real, checkable answer, not a separate query. " +
        "On a property or field, a separate section lists the same-name DTO members a Mapster/AutoMapper " +
        "mapping may fill by name — inferred, not counted as dependents. " +
        "On a React hook or component (after `analyze-ts`), it walks the render and hook-use edges " +
        "(a hook's components, their parent components) up to the Next.js route pages, listed on their own; " +
        "on a source file, its importers through any " +
        "barrel. " +
        "Pass a fully qualified name. Example: {\"fqn\": \"Fixture.Lib.IShape.Area()\"}")]
    public static Task<string> ImpactAnalysis(
        IGraphStore store,
        [Description("Fully qualified name of the symbol under consideration.")] string fqn,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ImpactAnalysisAsync(fqn, cancellationToken);

    [McpServerTool(Name = "get_architecture_overview")]
    [Description(
        "High-level map of the analyzed solution: projects, project-to-project dependencies derived " +
        "from symbol references, node/edge counts by kind, and top-level namespaces. " +
        "Takes no parameters. Example: {}")]
    public static Task<string> GetArchitectureOverview(
        IGraphStore store,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetArchitectureOverviewAsync(cancellationToken);

    [McpServerTool(Name = "find_usages")]
    [Description(
        "Find where a symbol is used (called or referenced). Returns the containing member for each " +
        "usage, with the file and line of its first reference to the symbol, 50 per call; when more " +
        "exist the output says which offset fetches the next page. Pass a fully qualified name. " +
        "An FQN does not reveal " +
        "explicit-interface-ness; if several symbols share the FQN, usages of all are reported. " +
        "By default only direct usages count; set includeImplementations to also count usages of " +
        "the types that implement/derive from the symbol, or of the matching member on each of them " +
        "(each such usage says which implementation it came through). A type naming the symbol as its " +
        "direct base is tagged [inherits] or [implements]; a member that never writes the name (var, " +
        "target-typed new()) is tagged [implicit]. For a React component, hook or source file " +
        "(\"src/path/File.tsx#Name\", or the relative path), the users are the components that render " +
        "it [renders], the components/hooks that call it [uses-hook] and the modules that import or " +
        "re-export it [imports]/[re-exports], with the file and line of the JSX tag, call or import. " +
        "On a property or field, the first " +
        "page adds a separate section listing the Mapster/AutoMapper mapping sites that may read it by " +
        "name (inferred, not counted as usages). " +
        "Example: {\"fqn\": \"Fixture.Lib.IShape.Area()\", \"includeImplementations\": true}")]
    public static Task<string> FindUsages(
        IGraphStore store,
        [Description("Fully qualified name of the symbol.")] string fqn,
        [Description("Also count usages of the symbol's implementations/overrides. Default false.")] bool includeImplementations = false,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindUsagesAsync(fqn, includeImplementations, offset, cancellationToken);

    [McpServerTool(Name = "find_implementations")]
    [Description(
        "List the concrete types that implement an interface / derive from a base type, or the members " +
        "that implement or override an interface member or virtual/abstract member. Transitive over " +
        "Implements + Inherits, grouped by project with file:line; the output states the exact total. " +
        "Results come 100 per call; when more exist the output says which offset fetches the next " +
        "page. Pass a fully qualified name; an " +
        "interface or base class from a package or the framework works too (e.g. " +
        "\"System.IDisposable\", \"System.IComparable<T>\" or just \"System.IComparable\" for every " +
        "construction, \"System.IComparable<Demo.Order>\" for one), listing the types that name it in " +
        "their base list. Use " +
        "this for \"who are the concrete types/overrides\"; for the full blast radius of a change use " +
        "impact_analysis; for the inheritance shape as a tree use get_type_hierarchy; for which one the " +
        "DI container is actually wired with use get_di_registrations. " +
        "Example: {\"fqn\": \"Fixture.Lib.IShape\"}")]
    public static Task<string> FindImplementations(
        IGraphStore store,
        [Description("Fully qualified name of an interface, base type, or interface/virtual member.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindImplementationsAsync(fqn, offset, cancellationToken);

    [McpServerTool(Name = "get_type_hierarchy")]
    [Description(
        "Show the base and/or derived type tree for a type as an indented text tree, transitive over " +
        "Inherits + Implements, depth-capped. direction: 'up' = base types/interfaces, 'down' = " +
        "derived types/implementers, 'both'. A base type or interface from outside the solution (a " +
        "package or the framework) is shown as an [external] line, as the type uses it (e.g. " +
        "System.IComparable<Demo.Order>); its own bases are not known. " +
        "Pass a fully qualified name. For just the concrete " +
        "implementer list use find_implementations; for a mixed one-hop dependency list use " +
        "get_dependencies. Example: {\"fqn\": \"Fixture.Lib.ShapeBase\", \"direction\": \"down\"}")]
    public static Task<string> GetTypeHierarchy(
        IGraphStore store,
        [Description("Fully qualified name of the type.")] string fqn,
        [Description("'up' (base types), 'down' (derived types), or 'both'.")] string direction = "both",
        [Description("Maximum transitive depth, 1-10.")] int depth = 5,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetTypeHierarchyAsync(fqn, direction, depth, cancellationToken);

    [McpServerTool(Name = "find_tests_for_symbol")]
    [Description(
        "Find the tests that transitively exercise a symbol: test methods ([Fact]/[Theory], " +
        "[Test]/[TestCase]/[TestCaseSource], [TestMethod]/[DataTestMethod]) among its incoming callers " +
        "(up to 5 hops), nearest first, each with its hop count, file:line and the helpers it goes " +
        "through (\"via\"); helpers and test-class constructors are never listed as tests. On a type, a " +
        "test that calls its members or reads a field/property of that type counts. The output states " +
        "the exact total; results come 60 per call and the output says which offset fetches the next " +
        "page. A graph with no test attributes falls back to every member of a project whose name " +
        "contains \"Test\", and says so. Pass a fully qualified name. For all usages (not just tests) " +
        "use find_usages; for the full set of dependents use impact_analysis. " +
        "Example: {\"fqn\": \"Fixture.Lib.Circle.Area()\"}")]
    public static Task<string> FindTestsForSymbol(
        IGraphStore store,
        [Description("Fully qualified name of the symbol under test.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindTestsForSymbolAsync(fqn, offset, cancellationToken);

    [McpServerTool(Name = "get_project_dependencies")]
    [Description(
        "Project-to-project reference map with cross-project reference counts, ending in a hotspot line " +
        "(the most-coupled pair). Pass a project name to focus on it, or 'all' (default) for the whole " +
        "map. This is the focused, per-project drill-down; get_architecture_overview includes the same " +
        "map plus node/edge/namespace census. To check for cycles use find_circular_dependencies. " +
        "Example: {\"project\": \"FixtureLib\"}")]
    public static Task<string> GetProjectDependencies(
        IGraphStore store,
        [Description("A project name, or 'all' for the full map.")] string project = "all",
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetProjectDependenciesAsync(project, cancellationToken);

    [McpServerTool(Name = "find_unused_symbols")]
    [Description(
        "Find public/internal types and members that nothing in the solution references (zero incoming " +
        "dependencies of any kind). Output LEADS with a caveat: zero static references is not dead code " +
        "(reflection, serialization, DI-only, framework-invoked, external consumers). Overrides, interface " +
        "implementations, entry points, test projects and generated files are excluded and counted. " +
        "scope: a project name or 'all'; kind: optional filter (Class, Interface, Struct, Record, Enum, " +
        "Delegate, Method, Property, Field, Event). For the usages of one symbol use " +
        "find_usages. Example: {\"scope\": \"all\", \"kind\": \"Method\"}")]
    public static Task<string> FindUnusedSymbols(
        IGraphStore store,
        [Description("A project name, or 'all'.")] string scope = "all",
        [Description("Optional kind filter, e.g. 'Method' or 'Class'.")] string? kind = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindUnusedSymbolsAsync(scope, kind, cancellationToken);

    [McpServerTool(Name = "get_attribute_usages")]
    [Description(
        "List where an attribute is applied — types, members, and (attributed to their member) " +
        "parameters/return values; assembly-level ones to the project. Grouped by project with " +
        "file:line. Accepts a short name or a fully qualified name, with or without the 'Attribute' " +
        "suffix or brackets; a short name matching several attribute types lists them instead of " +
        "guessing. Works for framework attributes ([Authorize], [Obsolete], [HttpPost]) too. " +
        "Example: {\"attribute\": \"Obsolete\"}")]
    public static Task<string> GetAttributeUsages(
        IGraphStore store,
        [Description("The attribute: a short name like 'Authorize' or a fully qualified name.")] string attribute,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetAttributeUsagesAsync(attribute, cancellationToken);

    [McpServerTool(Name = "get_di_registrations")]
    [Description(
        "List what the dependency-injection container is wired with — service -> implementation " +
        "[lifetime] — from Microsoft.Extensions.DependencyInjection calls in this solution's source " +
        "(AddScoped/AddSingleton/AddTransient incl. TryAdd/Keyed, typeof and open-generic forms, factory " +
        "lambdas, instances, AddDbContext, AddHostedService), grouped by project with file:line. " +
        "Registrations whose types can't be read statically are listed separately. project: a project " +
        "name or 'all'; type: optional substring matched against service and implementation FQNs. For " +
        "every type that COULD implement an interface use find_implementations. " +
        "Example: {\"project\": \"all\", \"type\": \"IShape\"}")]
    public static Task<string> GetDiRegistrations(
        IGraphStore store,
        [Description("A project name, or 'all'.")] string project = "all",
        [Description("Optional type filter: a substring of the service or implementation FQN, e.g. 'IBasketService'.")] string? type = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetDiRegistrationsAsync(project, type, cancellationToken);

    [McpServerTool(Name = "find_callers_of_external")]
    [Description(
        "Find where this solution calls into a package or framework: every member calling a method " +
        "(or constructor) whose namespace starts with the given prefix — or whose assembly has that " +
        "name — counts first (call sites, callers, most-called targets), then callers grouped by " +
        "project with file:line and what each calls. The only tool that looks outside the solution. " +
        "target: a namespace prefix like 'Microsoft.EntityFrameworkCore' or 'Newtonsoft.Json', or an " +
        "assembly name; project: a project name or 'all'. " +
        "Example: {\"target\": \"System.Linq\"}")]
    public static Task<string> FindCallersOfExternal(
        IGraphStore store,
        [Description("Namespace prefix or assembly name of the external code, e.g. 'Microsoft.EntityFrameworkCore'.")] string target,
        [Description("A project name, or 'all'.")] string project = "all",
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindCallersOfExternalAsync(target, project, cancellationToken);

    [McpServerTool(Name = "find_circular_dependencies")]
    [Description(
        "Detect dependency cycles between projects (scope='project') or namespaces (scope='namespace') " +
        "over the derived container graph. Each cycle is reported as a path chain, worst offenders " +
        "(most crossing references) first. An acyclic solution reports '0 cycles' — a real answer. To " +
        "see the underlying edges use get_project_dependencies. Example: {\"scope\": \"namespace\"}")]
    public static Task<string> FindCircularDependencies(
        IGraphStore store,
        [Description("'project' or 'namespace'.")] string scope = "project",
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindCircularDependenciesAsync(scope, cancellationToken);

    [McpServerTool(Name = "list_endpoints")]
    [Description(
        "List the HTTP endpoints extracted from ASP.NET Core Minimal API registrations AND " +
        "attribute-routed controllers ([Route]/[HttpGet]...), grouped by project: " +
        "\"VERB /route/template → handler — file:line\". Endpoint identity is the composed route " +
        "template as authored ({param} names and :int constraints preserved). Optionally filter by " +
        "verb and/or route prefix. Results come 100 per call; when more exist the output says which " +
        "offset fetches the next page. Registrations that could not be resolved statically are counted " +
        "in a trailing note, never guessed; conventionally-routed controllers (no route attributes) " +
        "are disclosed but not modeled. Example: {\"verb\": \"GET\", \"prefix\": \"/api/sellers\"}")]
    public static Task<string> ListEndpoints(
        IGraphStore store,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        [Description("Optional route prefix filter, e.g. '/api/sellers' (case-insensitive, compared against the composed template).")] string? prefix = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ListEndpointsAsync(verb, prefix, offset, cancellationToken);

    [McpServerTool(Name = "find_endpoint")]
    [Description(
        "Find the endpoint(s) matching a route — an exact template (\"/api/sellers/{id}\") or a " +
        "concrete path (\"/api/sellers/42\"), matched with the framework's own semantics: " +
        "case-insensitive, {param}/{param:constraint} holes bind concrete segments the constraint " +
        "accepts (\"/api/sellers/current\" does not bind {id:int}), an optional {id?} segment may be " +
        "absent, a catch-all {*path} binds the rest of the path, and a complex segment such as " +
        "{name}.{ext} binds its parts. A hole in a template query binds only a literal its own " +
        "constraint accepts ({id:int} never matches \"/current\"); when a parameter route matches, " +
        "literal sibling routes a {param} hole also matches are listed separately. Returns each " +
        "match with its handler method and registration file:line, plus (after `slnmap link` has " +
        "run) a \"Called from the frontend by:\" line naming its frontend callers; a miss suggests " +
        "near matches. Use impact_analysis on the handler to see an endpoint's blast radius, " +
        "including its frontend callers. Example: {\"route\": \"/api/sellers/42\"}")]
    public static Task<string> FindEndpoint(
        IGraphStore store,
        [Description("The route to find: a template or a concrete request path.")] string route,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindEndpointAsync(route, verb, cancellationToken);

    [McpServerTool(Name = "find_orphan_calls")]
    [Description(
        "Find frontend HTTP call sites (from `slnmap analyze-ts`) with no matching C# endpoint — " +
        "computed live against the current graph, never stale. Grouped into three disclosed " +
        "reasons: 'no-match' (nothing on the backend resembles this path at any verb), " +
        "'verb-mismatch' (an endpoint shares this exact route under a different verb — named in " +
        "the message, e.g. \"no POST registered; GET /api/Customers exists\"), and " +
        "'verb-unknown' (the extractor couldn't statically determine the HTTP verb). Never a " +
        "guess: a call site is only ever silent when it truly links. Optionally filter to one " +
        "category. Example: {\"category\": \"verb-mismatch\"}")]
    public static Task<string> FindOrphanCalls(
        IGraphStore store,
        [Description("Optional category filter: 'no-match', 'verb-mismatch', or 'verb-unknown'.")] string? category = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindOrphanCallsAsync(category, cancellationToken);

    [McpServerTool(Name = "list_frontend_callsites")]
    [Description(
        "List frontend HTTP call sites (from `slnmap analyze-ts`), each with its live linking " +
        "status: the endpoint(s) it hits, a set of endpoints for a truthful fan-out/ambiguity, or " +
        "its disclosed outcome (NoSkeletonMatch/VerbMismatch/UnknownVerb) when it doesn't link. " +
        "Optionally filter by verb and/or route prefix, same shape as list_endpoints. For just the " +
        "unlinked ones use find_orphan_calls. Set unresolved (or pass a reason) to list instead the " +
        "call sites whose URL could not be worked out statically, grouped by reason with a count per " +
        "reason in the header — e.g. {\"unresolved\": true, \"reason\": \"runtime-computed-segment\"}. " +
        "Results are paged; the output names the offset of the next page. " +
        "Example: {\"verb\": \"POST\", \"prefix\": \"/sellers\"}")]
    public static Task<string> ListFrontendCallSites(
        IGraphStore store,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        [Description("Optional route prefix filter, compared against the call site's resolved template (resolved call sites only).")] string? prefix = null,
        [Description("List the unresolved call sites instead of the resolved ones. Default false.")] bool unresolved = false,
        [Description("Optional unresolved reason filter (implies unresolved): dynamic-base-url, runtime-computed-segment, " +
            "non-constant-identifier, unrecognized-callee, dynamic-import-or-indirection, resolution-depth-exceeded, string-concatenation.")] string? reason = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ListFrontendCallSitesAsync(verb, prefix, unresolved, reason, offset, cancellationToken);

    [McpServerTool(Name = "get_symbol_source")]
    [Description(
        "Return the real source code of a symbol, read from its file at the stored declaration span and " +
        "expanded by context_lines on each side (capped at 120 lines). Pass a fully qualified name. " +
        "find_symbol locates a symbol (kind + path, no body); this prints the body — the natural next " +
        "call after find_symbol. Example: {\"fqn\": \"Fixture.Lib.Circle.Area()\", \"context_lines\": 3}")]
    public static Task<string> GetSymbolSource(
        IGraphStore store,
        [Description("Fully qualified name of the symbol.")] string fqn,
        [Description("Context lines to show on each side of the declaration, 0-20.")] int context_lines = 5,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetSymbolSourceAsync(fqn, context_lines, cancellationToken);
}
