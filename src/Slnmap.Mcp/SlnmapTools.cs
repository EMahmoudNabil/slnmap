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
        "Search symbols by name or fully qualified name (case-insensitive substring). Each match has " +
        "its kind, FQN and file, shortest FQN first, 20 per call (50 with a kind filter), with the " +
        "exact total. After `analyze-ts`, React components, hooks and source files are symbols too " +
        "(kinds FrontendComponent, FrontendHook, FrontendModule; FQN \"src/path/File.tsx#Name\", or the " +
        "relative path of a module). The other tools accept a unique short name directly, so this is " +
        "for when you do not know the name. Example: {\"query\": \"IShape\", \"kind\": \"Interface\"}")]
    public static Task<string> FindSymbol(
        IGraphStore store,
        [Description("Text matched against symbol name and FQN (case-insensitive substring).")] string query,
        [Description("Optional kind filter: Namespace, Class, Interface, Struct, Record, Enum, EnumMember, Delegate, Method, Constructor, Property, Field, Event, Endpoint, FrontendModule, FrontendComponent, FrontendHook, UnresolvedReference.")] string? kind = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindSymbolAsync(query, kind, offset, cancellationToken);

    [McpServerTool(Name = "get_dependencies")]
    [Description(
        "Direct dependencies of a symbol grouped by kind (Calls, Implements, Inherits, References; for " +
        "frontend code Imports, ReExports, Renders, UsesHook), 50 per call, optionally with their " +
        "transitive reach. direction: 'outgoing' = what it depends on, 'incoming' = what depends on it. " +
        "A type includes what its members depend on. Framework and package calls are not listed; use " +
        "find_callers_of_external for those. Name: fully qualified, or shorter when it is unique " +
        "(`Repo.Get`, `Order`); otherwise the candidates are listed. Example: {\"fqn\": " +
        "\"Fixture.App.ShapeService\", \"direction\": \"outgoing\", \"depth\": 1}")]
    public static Task<string> GetDependencies(
        IGraphStore store,
        [Description("Name of the symbol.")] string fqn,
        [Description("'outgoing' (what it depends on) or 'incoming' (what depends on it).")] string direction = "outgoing",
        [Description("Transitive depth, 1-3.")] int depth = 1,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetDependenciesAsync(fqn, direction, depth, offset, cancellationToken);

    [McpServerTool(Name = "impact_analysis")]
    [Description(
        "\"What breaks if I change this symbol?\" Every symbol that transitively depends on it (depth 5; " +
        "30 for a React component or hook; the answer says when it stops at the limit): totals by " +
        "project and kind, the endpoints and Next.js pages reached, then the dependents nearest first, " +
        "100 per call. An interface or its member includes the implementations and their dependents; a " +
        "class or its member includes the callers of the interface or base member it implements or " +
        "overrides; a mediator handler (MediatR / Mediator) continues from its request type to whatever " +
        "sends it; a handler of an HTTP endpoint continues to its frontend callers (after `slnmap " +
        "link`). A React hook, component or source file walks renders, hook uses and imports up to the " +
        "pages. For a property or field, same-name DTO members a Mapster/AutoMapper mapping may fill " +
        "are listed apart, inferred and not counted. Name: fully qualified, or shorter when it is " +
        "unique (`Repo.Get`, `Order`); otherwise the candidates are listed. Example: {\"fqn\": " +
        "\"Fixture.Lib.IShape.Area()\"}")]
    public static Task<string> ImpactAnalysis(
        IGraphStore store,
        [Description("Name of the symbol under consideration.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ImpactAnalysisAsync(fqn, offset, cancellationToken);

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
        "Where a symbol is used: the containing member of each usage with the file and line of its " +
        "first reference, 50 per call, with the exact total. A caller that names the interface or base " +
        "member this one implements or overrides counts too, tagged [via interface] or [via base]. " +
        "Other tags: [inherits], [implements]; [implicit] = the member never writes the name (var, " +
        "target-typed new()); for a React component, hook or source file [renders], [uses-hook], " +
        "[imports], [re-exports]. includeImplementations also counts usages of what implements or " +
        "derives from the symbol, saying which one. For a property or field, Mapster/AutoMapper mapping " +
        "sites that may read it by name are listed apart, inferred and not counted. Name: fully " +
        "qualified, or shorter when it is unique (`Repo.Get`, `Order`); otherwise the candidates are " +
        "listed. Example: {\"fqn\": \"Fixture.Lib.IShape.Area()\"}")]
    public static Task<string> FindUsages(
        IGraphStore store,
        [Description("Name of the symbol.")] string fqn,
        [Description("Also count usages of the symbol's implementations/overrides. Default false.")] bool includeImplementations = false,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindUsagesAsync(fqn, includeImplementations, offset, cancellationToken);

    [McpServerTool(Name = "find_implementations")]
    [Description(
        "The concrete types that implement an interface or derive from a base type, or the members that " +
        "implement or override an interface, virtual or abstract member. Transitive, grouped by project " +
        "with file:line, 100 per call, with the exact total. An interface or base class from a package " +
        "or the framework works too (\"System.IDisposable\", \"System.IComparable\" for every construction, " +
        "\"System.IComparable<Demo.Order>\" for one). For the tree use get_type_hierarchy; for what the " +
        "DI container is wired with, get_di_registrations. Name: fully qualified, or shorter when it is " +
        "unique (`Repo.Get`, `Order`); otherwise the candidates are listed. Example: {\"fqn\": " +
        "\"Fixture.Lib.IShape\"}")]
    public static Task<string> FindImplementations(
        IGraphStore store,
        [Description("Name of an interface, base type, or interface/virtual member.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindImplementationsAsync(fqn, offset, cancellationToken);

    [McpServerTool(Name = "get_type_hierarchy")]
    [Description(
        "Base and/or derived type tree as indented text, transitive, 200 types per call. direction: " +
        "'up' = base types and interfaces, 'down' = derived types and implementers, 'both'. A base from " +
        "outside the solution is an [external] line. For a flat implementer list use " +
        "find_implementations. Name: fully qualified, or shorter when it is unique (`Repo.Get`, " +
        "`Order`); otherwise the candidates are listed. Example: {\"fqn\": \"Fixture.Lib.ShapeBase\", " +
        "\"direction\": \"down\"}")]
    public static Task<string> GetTypeHierarchy(
        IGraphStore store,
        [Description("Name of the type.")] string fqn,
        [Description("'up' (base types), 'down' (derived types), or 'both'.")] string direction = "both",
        [Description("Maximum transitive depth, 1-10.")] int depth = 5,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetTypeHierarchyAsync(fqn, direction, depth, offset, cancellationToken);

    [McpServerTool(Name = "find_tests_for_symbol")]
    [Description(
        "The tests that exercise a symbol: xUnit, NUnit and MSTest test methods among its callers (up " +
        "to 5 hops), nearest first, each with its hop count, file:line and the helpers it goes through " +
        "(\"via\"), 60 per call, with the exact total. On a type, a test that calls its members or reads " +
        "a field or property of that type counts. Without test attributes in the graph, every member of " +
        "a project whose name contains \"Test\" is taken, and the answer says so. Name: fully qualified, " +
        "or shorter when it is unique (`Repo.Get`, `Order`); otherwise the candidates are listed. " +
        "Example: {\"fqn\": \"Fixture.Lib.Circle.Area()\"}")]
    public static Task<string> FindTestsForSymbol(
        IGraphStore store,
        [Description("Name of the symbol under test.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindTestsForSymbolAsync(fqn, offset, cancellationToken);

    [McpServerTool(Name = "get_project_dependencies")]
    [Description(
        "Project-to-project reference counts, ending with the most-coupled pair. Pass a project name to " +
        "focus on it, or 'all'. get_architecture_overview adds node, edge and namespace counts; for " +
        "cycles use find_circular_dependencies. Example: {\"project\": \"FixtureLib\"}")]
    public static Task<string> GetProjectDependencies(
        IGraphStore store,
        [Description("A project name, or 'all' for the full map.")] string project = "all",
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetProjectDependenciesAsync(project, cancellationToken);

    [McpServerTool(Name = "find_unused_symbols")]
    [Description(
        "Public/internal types and members nothing in the solution references, 50 per call, with the " +
        "exact total. Zero static references is not dead code (reflection, serialization, DI-only, " +
        "framework-invoked, external consumers), and the answer leads with that. Overrides, interface " +
        "implementations, entry points, test projects and generated files are excluded and counted. " +
        "Example: {\"scope\": \"all\", \"kind\": \"Method\"}")]
    public static Task<string> FindUnusedSymbols(
        IGraphStore store,
        [Description("A project name, or 'all'.")] string scope = "all",
        [Description("Optional kind filter, e.g. 'Method' or 'Class'.")] string? kind = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindUnusedSymbolsAsync(scope, kind, offset, cancellationToken);

    [McpServerTool(Name = "get_attribute_usages")]
    [Description(
        "Where an attribute is applied - types, members, and (attributed to their member) parameters " +
        "and return values; assembly-level ones to the project - grouped by project with file:line, 50 " +
        "per call, with the exact total. Accepts a short or fully qualified name, with or without " +
        "'Attribute' or brackets; a short name matching several attribute types lists them. Framework " +
        "attributes ([Authorize], [Obsolete], [HttpPost]) work too. Example: {\"attribute\": \"Obsolete\"}")]
    public static Task<string> GetAttributeUsages(
        IGraphStore store,
        [Description("The attribute: a short name like 'Authorize' or a fully qualified name.")] string attribute,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetAttributeUsagesAsync(attribute, offset, cancellationToken);

    [McpServerTool(Name = "get_di_registrations")]
    [Description(
        "What the dependency-injection container is wired with - service -> implementation [lifetime] - " +
        "from the Microsoft.Extensions.DependencyInjection calls in this solution " +
        "(AddScoped/AddSingleton/AddTransient incl. TryAdd/Keyed, typeof and open generics, factories, " +
        "instances, AddDbContext, AddHostedService), grouped by project with file:line, 60 per call. " +
        "Registrations whose types can't be read statically are listed apart. For every type that COULD " +
        "implement an interface use find_implementations. Example: {\"type\": \"IShape\"}")]
    public static Task<string> GetDiRegistrations(
        IGraphStore store,
        [Description("A project name, or 'all'.")] string project = "all",
        [Description("Optional type filter: a substring of the service or implementation FQN, e.g. 'IBasketService'.")] string? type = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetDiRegistrationsAsync(project, type, offset, cancellationToken);

    [McpServerTool(Name = "find_callers_of_external")]
    [Description(
        "Where this solution calls into a package or the framework: call sites, callers and most-called " +
        "targets, then the callers grouped by project with file:line, 30 per call. target: a namespace " +
        "prefix (\"Microsoft.EntityFrameworkCore\"), a type (\"System.IO.File\"), a member " +
        "(\"System.IO.File.Delete\") or an assembly name. Calls and object creations only, not property " +
        "reads. Example: {\"target\": \"System.IO.File.Delete\"}")]
    public static Task<string> FindCallersOfExternal(
        IGraphStore store,
        [Description("Namespace prefix, type, member or assembly name of the external code, with its namespace.")] string target,
        [Description("A project name, or 'all'.")] string project = "all",
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindCallersOfExternalAsync(target, project, offset, cancellationToken);

    [McpServerTool(Name = "find_circular_dependencies")]
    [Description(
        "Dependency cycles between projects (scope='project') or namespaces (scope='namespace'), each " +
        "as a path, most crossing references first. An acyclic solution reports '0 cycles'. Example: " +
        "{\"scope\": \"namespace\"}")]
    public static Task<string> FindCircularDependencies(
        IGraphStore store,
        [Description("'project' or 'namespace'.")] string scope = "project",
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindCircularDependenciesAsync(scope, cancellationToken);

    [McpServerTool(Name = "list_endpoints")]
    [Description(
        "The HTTP endpoints of ASP.NET Core Minimal APIs and attribute-routed controllers, grouped by " +
        "project: \"VERB /route/template → handler — file:line\", 100 per call, with the exact total. The " +
        "route is the composed template as authored ({param} names and :int constraints kept). " +
        "Registrations that could not be read statically are counted in a note, never guessed; " +
        "conventionally-routed controllers are disclosed, not modeled. Example: {\"verb\": \"GET\", " +
        "\"prefix\": \"/api/sellers\"}")]
    public static Task<string> ListEndpoints(
        IGraphStore store,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        [Description("Optional route prefix filter, e.g. '/api/sellers' (case-insensitive, compared against the composed template).")] string? prefix = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ListEndpointsAsync(verb, prefix, offset, cancellationToken);

    [McpServerTool(Name = "find_endpoint")]
    [Description(
        "The endpoint(s) matching a route: a template (\"/api/sellers/{id}\") or a concrete path " +
        "(\"/api/sellers/42\"), matched as the framework does (case-insensitive, constraints, optional " +
        "and catch-all segments, complex segments such as {name}.{ext}). Each match has its handler and " +
        "file:line, plus its frontend callers after `slnmap link`; literal siblings a {param} hole also " +
        "matches are listed apart, and a miss suggests near matches. For the blast radius run " +
        "impact_analysis on the handler. Example: {\"route\": \"/api/sellers/42\"}")]
    public static Task<string> FindEndpoint(
        IGraphStore store,
        [Description("The route to find: a template or a concrete request path.")] string route,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindEndpointAsync(route, verb, cancellationToken);

    [McpServerTool(Name = "find_orphan_calls")]
    [Description(
        "Frontend HTTP call sites (from `slnmap analyze-ts`) with no matching C# endpoint, computed " +
        "live and grouped by reason: 'no-match' (no such path at any verb), 'verb-mismatch' (the route " +
        "exists under another verb, which is named), 'verb-unknown' (the verb could not be read). " +
        "Optionally one category. Example: {\"category\": \"verb-mismatch\"}")]
    public static Task<string> FindOrphanCalls(
        IGraphStore store,
        [Description("Optional category filter: 'no-match', 'verb-mismatch', or 'verb-unknown'.")] string? category = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindOrphanCallsAsync(category, cancellationToken);

    [McpServerTool(Name = "list_frontend_callsites")]
    [Description(
        "Frontend HTTP call sites (from `slnmap analyze-ts`) with their live linking status: the " +
        "endpoint(s) hit, or why none (NoSkeletonMatch/VerbMismatch/UnknownVerb). Filter by verb and/or " +
        "route prefix. unresolved (or a reason) lists instead the call sites whose URL could not be " +
        "worked out statically, grouped by reason with counts. Paged. For just the unlinked ones use " +
        "find_orphan_calls. Example: {\"verb\": \"POST\", \"prefix\": \"/sellers\"}")]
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
        "The source code of a symbol, body included, with line numbers and context_lines around it (up " +
        "to 120 lines). A type longer than that comes as an outline: the line each member starts on. " +
        "Name: fully qualified, or shorter when it is unique (`Repo.Get`, `Order`); otherwise the " +
        "candidates are listed. Example: {\"fqn\": \"Fixture.Lib.Circle.Area()\", \"context_lines\": 0}")]
    public static Task<string> GetSymbolSource(
        IGraphStore store,
        [Description("Name of the symbol.")] string fqn,
        [Description("Context lines to show on each side of the declaration, 0-20.")] int context_lines = 5,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).GetSymbolSourceAsync(fqn, context_lines, cancellationToken);
}
