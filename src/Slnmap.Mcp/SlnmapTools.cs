using System.ComponentModel;
using ModelContextProtocol.Server;
using Slnmap.Core.Provenance;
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
    /// Claude Code keeps the tools of a server behind a search until they are asked for. The three that answer most
    /// questions are few enough to be there from the start; without this an agent searches the text instead.
    /// </summary>
    private const string AlwaysLoad = "anthropic/alwaysLoad";

    /// <summary>
    /// Liveness check kept callable in-process (e.g. from tests), but intentionally NOT decorated as an
    /// MCP tool — the advertised surface is exactly the documented, read-only tools.
    /// </summary>
    public static string Ping() => "pong";

    [McpServerTool(Name = "find_symbol")]
    [Description(
        "Search symbols by part of a name, by several words of it (`cancel order`) or by a file's path, 20 per call, 50 with a kind filter. Finds C# " +
        "symbols, endpoints, and what the frontend declares (kinds FrontendComponent, FrontendHook, " +
        "FrontendFunction, FrontendType, FrontendValue, FrontendModule). Only needed when the name is unknown: the other tools take a unique short name. " +
        "Example: {\"query\": \"IShape\", \"kind\": \"Interface\"}")]
    public static Task<string> FindSymbol(
        IGraphStore store,
        [Description("Part of the name or FQN, in any case; or words, all of which it has.")] string query,
        [Description("Optional kind filter: Namespace, Class, Interface, Struct, Record, Enum, EnumMember, Delegate, Method, Constructor, Property, Field, Event, Endpoint, FrontendModule, FrontendComponent, FrontendHook, FrontendFunction, FrontendType, FrontendValue, UnresolvedReference.")] string? kind = null,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).FindSymbolAsync(query, kind, offset, cancellationToken);

    [McpServerTool(Name = "get_dependencies")]
    [Description(
        "Direct dependencies of a symbol grouped by kind (Calls, Implements, Inherits, References; for " +
        "frontend code Imports, ReExports, Renders, UsesHook, Uses; Writes is what it changes), 50 per call, optionally with their " +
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
    [McpMeta(AlwaysLoad, true)]
    [Description(
        "\"What breaks if I change this symbol?\" Everything that depends on it, directly or not: the " +
        "endpoints, frontend calls and Next.js pages it reaches, then the code, nearest first. Goes through " +
        "interfaces, base members and mediator requests (MediatR / Mediator), so a service or a handler " +
        "reaches its endpoints. Works for C# symbols and for React components, hooks and files. For a " +
        "property, same-name DTO members a Mapster/AutoMapper mapping may fill are listed apart. Name: a " +
        "unique short name (`Repo.Get`, `Order`) or the full one; otherwise the candidates are listed. " +
        "Example: {\"fqn\": \"Fixture.Lib.IShape.Area()\"}")]
    public static Task<string> ImpactAnalysis(
        IGraphStore store,
        [Description("Name of the symbol under consideration.")] string fqn,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        CancellationToken cancellationToken = default,
        AnswerStyle? style = null)
        => new SlnmapQueries(store, style).ImpactAnalysisAsync(fqn, offset, cancellationToken);

    [McpServerTool(Name = "explain")]
    [McpMeta(AlwaysLoad, true)]
    [Description(
        "Read code by what it does instead of by file. One endpoint (\"PUT /api/sellers/{id}\", or its " +
        "command, query, handler or action): the registration, the frontend calls with the hooks, components and " +
        "pages they come from, the request with its attributes (permissions), the validator, the handler and " +
        "the code of the short methods it calls, the database rules of the entities it writes, the HTTP status of " +
        "each exception, the constants, what runs around every request, the tests. " +
        "A whole feature (\"/api/sellers/*\", or the class that maps its endpoints): every endpoint with its " +
        "permissions and every check of its handler with the condition, and the code of the checks they share; " +
        "enough for a permission review without opening each endpoint. An entity: its class, how it is stored " +
        "(unique indexes, query filter, row version), what a delete does to the entities that point to it and who changes it. A property: who sets it. Any other " +
        "method, or a component, hook or function of the frontend: its code, what it calls, and in the " +
        "frontend who uses it on which page. Example: {\"target\": \"PUT /api/sellers/{id}\"}")]
    public static Task<string> Explain(
        IGraphStore store,
        [Description("A route, with its verb when several share it; the start of a route with /*; or the name of a symbol.")] string target,
        [Description("false: the outline without the code (attributes stay), about half the length or less. Enough to find what a change touches; every piece has its file and line, to read the one that matters.")] bool code = true,
        CancellationToken cancellationToken = default,
        AnswerStyle? style = null)
        => new SlnmapQueries(store, style).ExplainAsync(target, code, cancellationToken);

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
    [McpMeta(AlwaysLoad, true)]
    [Description(
        "Where a symbol is used, in C# and in the frontend (components, hooks, functions, types, constants): " +
        "every member that uses it, with file and lines, 50 per call, with the exact total. Members that " +
        "change a property, field or DbSet come first, tagged [writes]. Callers that hold the interface or base member count too, tagged [via interface] or [via " +
        "base]. Other tags: [inherits], [implements], [implicit] (var, new() or an argument, the name is not written); " +
        "in React [renders], [uses-hook], [imports], [re-exports]. For a property, mapping sites that may " +
        "read it by name are listed apart. Name: a unique short name (`Repo.Get`, `Order`) or the full one; " +
        "otherwise the candidates are listed. Example: {\"fqn\": \"Fixture.Lib.IShape.Area()\"}")]
    public static Task<string> FindUsages(
        IGraphStore store,
        [Description("Name of the symbol.")] string fqn,
        [Description("Also count usages of the symbol's implementations/overrides. Default false.")] bool includeImplementations = false,
        [Description("Zero-based position to start listing from; the previous page's output names it. Default 0.")] int offset = 0,
        [Description("Lines of code to show around each usage, with its method's signature and the values of the constants it names; 10 is enough to review every caller without opening files. At most 25. Default 0: the line alone.")] int context = 0,
        CancellationToken cancellationToken = default,
        AnswerStyle? style = null)
        => new SlnmapQueries(store, style).FindUsagesAsync(fqn, includeImplementations, offset, context, cancellationToken);

    [McpServerTool(Name = "find_implementations")]
    [Description(
        "The types that implement an interface or derive from a base type, or the members that implement or " +
        "override a member; transitive, with file:line. A framework interface works too " +
        "(\"System.IDisposable\", \"System.IComparable<Demo.Order>\"). Example: {\"fqn\": \"Fixture.Lib.IShape\"}")]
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

    [McpServerTool(Name = "changes")]
    [Description(
        "What your edits reach: git tells which lines differ, the graph which symbols they are in, and from those the " +
        "endpoints, the route pages and the test files, nearest first. Ask it after an edit for the tests to run, and " +
        "before a review for what a branch touches. Without base: the uncommitted changes. With base: everything " +
        "since the branch left it, uncommitted changes included. Example: {\"base\": \"origin/main\"}")]
    public static Task<string> Changes(
        IGraphStore store,
        [Description("Branch, tag or commit to compare with. Leave it out for the uncommitted changes.")] string? @base = null,
        CancellationToken cancellationToken = default)
        => new SlnmapQueries(store).ChangesAsync(new GitCommandReader(), @base, cancellationToken);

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
        "implementations, entry points, test projects and generated files are excluded and counted; properties are a number without kind Property. " +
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
        "The endpoint(s) matching a route template (\"/api/sellers/{id}\") or a concrete path " +
        "(\"/api/sellers/42\"): handler, file:line and the frontend calls to it. A miss suggests near matches. " +
        "Example: {\"route\": \"/api/sellers/42\"}")]
    public static Task<string> FindEndpoint(
        IGraphStore store,
        [Description("The route to find: a template or a concrete request path.")] string route,
        [Description("Optional HTTP verb filter: GET, POST, PUT, DELETE, or PATCH.")] string? verb = null,
        CancellationToken cancellationToken = default,
        AnswerStyle? style = null)
        => new SlnmapQueries(store, style).FindEndpointAsync(route, verb, cancellationToken);

    [McpServerTool(Name = "find_orphan_calls")]
    [Description(
        "Frontend HTTP call sites (from `slnmap analyze-ts`) with no matching C# endpoint, computed " +
        "live: first those a page gets to, with the way there, then those nothing uses. " +
        "Categories: 'no-match' (no such path at any verb), 'verb-mismatch' (the route " +
        "exists under another verb, which is named), 'verb-unknown' (the verb could not be read). " +
        "Example: {\"category\": \"verb-mismatch\"}")]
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
