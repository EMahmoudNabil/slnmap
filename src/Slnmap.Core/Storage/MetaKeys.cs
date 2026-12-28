namespace Slnmap.Core.Storage;

/// <summary>Well-known keys stored in the graph's <c>meta</c> table.</summary>
public static class MetaKeys
{
    /// <summary>Integer schema version the database was written with.</summary>
    public const string SchemaVersion = "schema_version";

    /// <summary>Round-trip ("O") timestamp of the last completed analysis.</summary>
    public const string LastAnalyzed = "last_analyzed";

    /// <summary>
    /// Round-trip ("O") timestamp of the start of the last analysis: a file written after it may differ
    /// from what was read. <see cref="LastAnalyzed"/> is the end, minutes later on a large solution.
    /// Absent in a graph built before it was recorded.
    /// </summary>
    public const string SourcesReadAt = "sources_read_at";

    /// <summary><see cref="SourcesReadAt"/> of the last `analyze-ts` run.</summary>
    public const string FrontendSourcesReadAt = "frontend_sources_read_at";

    /// <summary>Absolute path of the solution or project the graph was built from.</summary>
    public const string SolutionPath = "solution_path";

    /// <summary>
    /// Version of the slnmap tool that produced this graph (the CLI assembly's version, e.g.
    /// <c>"0.5.0"</c>). Absent in databases written before this key existed.
    /// </summary>
    public const string ToolVersion = "tool_version";

    /// <summary>
    /// Full SHA of HEAD in the git repository containing the solution when <c>analyze</c> last ran,
    /// so a stale graph can say so. Absent when the solution is not in a git repository, git is not
    /// installed, or git failed — <c>analyze</c> records nothing then and never fails because of it. Every
    /// <c>analyze</c> run rewrites or removes all four <c>git_*</c> keys together, so they always
    /// describe the same run. See <see cref="Slnmap.Core.Provenance.GraphProvenance"/>.
    /// </summary>
    public const string GitCommit = "git_commit";

    /// <summary>The branch HEAD was on at <see cref="GitCommit"/> (short name, e.g. <c>main</c>); absent on a detached HEAD.</summary>
    public const string GitBranch = "git_branch";

    /// <summary>
    /// <c>"true"</c> when the work tree had uncommitted changes (tracked or untracked files) at
    /// <see cref="GitCommit"/>, <c>"false"</c> when clean; absent when git could not tell in time.
    /// </summary>
    public const string GitDirty = "git_dirty";

    /// <summary>
    /// Absolute path of the working-tree root of the repository <see cref="GitCommit"/> was read
    /// from — where the MCP server checks the current HEAD to warn about a stale graph.
    /// </summary>
    public const string GitRepoRoot = "git_repo_root";

    /// <summary>
    /// <see cref="GitCommit"/>'s counterpart for the frontend root <c>analyze-ts</c> last read — it
    /// may live in a different repository than the solution. Every <c>analyze-ts</c> run rewrites
    /// or removes all four <c>frontend_git_*</c> keys together.
    /// </summary>
    public const string FrontendGitCommit = "frontend_git_commit";

    /// <summary><see cref="GitBranch"/>'s counterpart for the frontend repository.</summary>
    public const string FrontendGitBranch = "frontend_git_branch";

    /// <summary><see cref="GitDirty"/>'s counterpart for the frontend repository.</summary>
    public const string FrontendGitDirty = "frontend_git_dirty";

    /// <summary><see cref="GitRepoRoot"/>'s counterpart for the frontend repository.</summary>
    public const string FrontendGitRepoRoot = "frontend_git_repo_root";

    /// <summary>
    /// Count of endpoint registrations the last analysis could not resolve statically (counted,
    /// never guessed — see the endpoint-nodes design). Absent or "0" when everything resolved.
    /// </summary>
    public const string UnresolvedEndpoints = "unresolved_endpoints";

    /// <summary>
    /// Count of conventionally-routed controllers (no route attributes) the last analysis
    /// detected — a different routing system, disclosed so "0 endpoints" on an MVC codebase is
    /// never a silent mystery. Absent or "0" when none exist.
    /// </summary>
    public const string ConventionalControllers = "conventional_controllers";

    /// <summary>
    /// Count of Razor Pages (PageModel-derived classes with OnGet/OnPost/... handlers) the last
    /// analysis detected — route by file location, a different routing system, disclosed for the
    /// same reason as <see cref="ConventionalControllers"/> (v0.12.2). Absent or "0" when none exist.
    /// </summary>
    public const string RazorPagesNotModeled = "razor_pages_not_modeled";

    /// <summary>
    /// Count of <c>.razor</c> files the last analysis found on disk under an analyzed project's
    /// directory — Blazor component markup is not walked as an analyzer document at all, so this
    /// is a file-system count, not a graph one (v0.12.2). Absent or "0" when none exist.
    /// </summary>
    public const string RazorFilesDetected = "razor_files_detected";

    /// <summary>
    /// Count of classes that look like an MVC controller syntactically but were not recognized as
    /// one semantically — the last analysis disclosed each with a reason rather than silently
    /// skipping it (v0.13.1). Absent or "0" when none exist.
    /// </summary>
    public const string ControllerLikeClassesUnrecognized = "controller_like_classes_unrecognized";

    /// <summary>
    /// Round-trip ("O") timestamp of the last completed `analyze-ts` run. Compared against
    /// <see cref="LastAnalyzed"/> to surface the ts-extractor-investigation.md §Q1.2 ordering
    /// note: `analyze` rebuilds the graph from Roslyn output alone and does not know about
    /// frontend-producer node kinds, so it silently drops them on its next full rebuild — a
    /// newer <see cref="LastAnalyzed"/> than <see cref="FrontendLastAnalyzed"/> means the
    /// frontend data `analyze-ts` is about to write is restoring exactly what that rebuild
    /// dropped. Absent in a database that has never run `analyze-ts`.
    /// </summary>
    public const string FrontendLastAnalyzed = "frontend_last_analyzed";

    /// <summary>
    /// Count of frontend call sites the last `analyze-ts` run could not resolve statically
    /// (counted, never guessed — the six closed categories in
    /// ts-extractor-investigation.md §Q3.3). Absent or "0" when everything resolved, or when
    /// `analyze-ts` has never run.
    /// </summary>
    public const string FrontendUnresolvedCallSites = "frontend_unresolved_call_sites";

    /// <summary>
    /// Count of imports, JSX tags and hook calls the last `analyze-ts` run could not resolve to a
    /// declaration (the <see cref="Graph.NodeKind.UnresolvedReference"/> nodes). Absent when that
    /// run produced no structure section (<c>--no-structure</c>, an older extractor), or when
    /// `analyze-ts` has never run.
    /// </summary>
    public const string FrontendStructureUnresolved = "frontend_structure_unresolved";

    /// <summary>
    /// How many frontend source files the last `analyze-ts` run left out of the walk because an
    /// <c>--exclude</c>/<c>--exclude-tests</c> glob matched them — their call sites are not
    /// in the graph, and the frontend listings say so. Absent when that run excluded nothing
    /// (each run rewrites or removes it), or when `analyze-ts` has never run.
    /// </summary>
    public const string FrontendExcludedFiles = "frontend_excluded_files";

    /// <summary>
    /// The exclude globs the last `analyze-ts` run passed to the extractor, newline-separated —
    /// shown beside <see cref="FrontendExcludedFiles"/>. Absent under the same conditions.
    /// </summary>
    public const string FrontendExcludePatterns = "frontend_exclude_patterns";

    /// <summary>
    /// Round-trip ("O") timestamp of the last completed `slnmap link` run (the cross-stack
    /// linker, cross-stack-linker-investigation.md §Q3/§Q6). Neither <c>analyze</c> nor
    /// <c>analyze-ts</c> clears this key — both preserve whatever meta they don't own — but
    /// either one changing the graph makes the last `link` run's <c>CallsEndpoint</c> edges
    /// stale; each prints a one-line note when this key is present, per the same staleness
    /// pattern <see cref="FrontendLastAnalyzed"/> already established. Absent when `link` has
    /// never run.
    /// </summary>
    public const string LinkerLastRun = "linker_last_run";

    /// <summary>
    /// The base-path prefix the last `slnmap link` run was given (`--base-path`, v0.12.3;
    /// defaults to <c>"/api"</c> when the flag isn't passed). Persisted so the live-recomputing
    /// MCP query tools (`find_orphan_calls`, `list_frontend_callsites`) match what `link`
    /// actually used rather than silently reverting to the hardcoded default — see
    /// cross-stack-linker-implementation.md Part 3's "never stale relative to the current node
    /// set" guarantee, which would otherwise quietly stop being true for a non-default prefix.
    /// Absent when `link` has never run (or predates this key).
    /// </summary>
    public const string LinkerBasePathPrefix = "linker_base_path_prefix";

    /// <summary>
    /// The routes of the frontend that the last `slnmap link` run was told lead to the backend (`--proxy
    /// "/bff=/api"`), one per line; empty when it was told none. Kept for the same reason as
    /// <see cref="LinkerBasePathPrefix"/>.
    /// </summary>
    public const string LinkerProxyRoutes = "linker_proxy_routes";

    /// <summary>
    /// Count of MVC model-convention registrations that can rewrite route templates at startup
    /// (v0.14.0, <see cref="Slnmap.Core.Graph.DisclosureKinds.RouteConvention"/>). The per-location
    /// detail lives in the <c>disclosures</c> table.
    /// </summary>
    public const string RouteConventionsRegistered = "route_conventions_registered";

    /// <summary>
    /// The prefix passed to <c>slnmap analyze --route-prefix</c> (normalized, e.g. <c>/api</c>),
    /// applied to every controller endpoint. User-stated, never inferred. Absent when none was
    /// given. A change forces a full re-analysis — carried-over endpoints would otherwise mix
    /// prefixed and unprefixed templates.
    /// </summary>
    public const string RoutePrefix = "route_prefix";

    /// <summary>
    /// Count of projects analyzed without their dependencies (v0.14.0,
    /// <see cref="Slnmap.Core.Graph.DisclosureKinds.ProjectNotRestored"/>): no resolved references,
    /// or a restore that recorded errors. Their results are incomplete. The per-project reason lives
    /// in the <c>disclosures</c> table. Absent or "0" when every project resolved.
    /// </summary>
    public const string ProjectsNotRestored = "projects_not_restored";

    /// <summary>
    /// Count of controllers whose route attributes are written but don't resolve (v0.14.1,
    /// <see cref="Slnmap.Core.Graph.DisclosureKinds.RouteAttributesUnresolved"/>). Absent or "0"
    /// when there are none.
    /// </summary>
    public const string ControllersRouteAttributesUnresolved = "controllers_route_attributes_unresolved";
}
