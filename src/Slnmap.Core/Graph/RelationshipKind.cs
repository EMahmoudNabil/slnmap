namespace Slnmap.Core.Graph;

/// <summary>
/// The kind of relationship a <see cref="RelationshipEdge"/> represents.
/// Persisted in the database as the enum member's name (TEXT, not its integer value) —
/// never rename an existing member without a migration, and only append new members
/// (viz indexes edge kinds positionally).
/// </summary>
public enum RelationshipKind
{
    /// <summary>Source invokes target (method/constructor invocation).</summary>
    Calls = 0,

    /// <summary>Source implements target interface.</summary>
    Implements = 1,

    /// <summary>Source derives from target class.</summary>
    Inherits = 2,

    /// <summary>Source mentions target (type usage, member access) without a more specific relationship.</summary>
    References = 3,

    /// <summary>Source lexically contains target (project → namespace → type → member).</summary>
    Contains = 4,

    /// <summary>Source endpoint is handled by target method (Endpoint —HandledBy→ Method).</summary>
    HandledBy = 5,

    /// <summary>
    /// Never persisted by this version: the graceful fallback a reader maps an edge kind
    /// written by a newer slnmap onto, instead of crashing (see SqliteGraphStore.ParseEnum).
    /// </summary>
    Unknown = 6,

    /// <summary>
    /// Source frontend call site hits target endpoint (FrontendCallSite —CallsEndpoint→
    /// Endpoint) — mirrors HandledBy's own source-is-caller convention so a plain incoming-edge
    /// walk from a changed handler Method reaches its Endpoint, then the Endpoint's frontend
    /// callers, with zero traversal special-casing (cross-stack-linker-investigation.md §Q1).
    /// One call site may carry several of these edges (a truthful set: real runtime fan-out, or
    /// an irreducible ambiguity route precedence can't resolve statically — §Q1/§Q2.2).
    /// </summary>
    CallsEndpoint = 7,

    /// <summary>Source frontend module imports target module (<c>import</c>, <c>import()</c>, <c>require</c>, <c>import type</c>), resolved with the project's tsconfig (paths aliases included).</summary>
    Imports = 8,

    /// <summary>Source frontend module re-exports target module (<c>export * from</c>, <c>export { x } from</c>) — a barrel.</summary>
    ReExports = 9,

    /// <summary>Source component (or module) renders target component as a JSX element, resolved to its declaration through any barrel or alias.</summary>
    Renders = 10,

    /// <summary>Source component, hook (or module) calls target hook, resolved to its declaration.</summary>
    UsesHook = 11,

    /// <summary>
    /// Source frontend declaration (or module) mentions target declaration, component or hook — a call, a
    /// type, a value handed over — where <see cref="Renders"/> and <see cref="UsesHook"/> do not say it
    /// already; and the declaration an HTTP call is written in uses that <see cref="NodeKind.FrontendCallSite"/>.
    /// </summary>
    Uses = 12,

    /// <summary>
    /// Source member changes target property or field: assigns it (object initializers, <c>with</c>,
    /// <c>++</c>, <c>out</c>/<c>ref</c>, EF Core's <c>SetProperty</c>), or adds to, removes from or clears
    /// the collection or <c>DbSet</c> it holds. In addition to the <see cref="References"/> edge every
    /// mention has, located at the first write.
    /// </summary>
    Writes = 13,

    /// <summary>
    /// Source frontend declaration names target only to reach a member of it that has an edge of its own:
    /// <c>orderService.save()</c> uses <c>save</c> and names <c>orderService</c>. Without the difference,
    /// everything that uses any function of a service object would seem to reach every other one.
    /// </summary>
    UsesMember = 14,

    /// <summary>
    /// Source C# member names target, a type that can be created, for nothing but a static member or a
    /// constant of it, or in <c>nameof</c>: it neither creates one nor takes or passes one on. In
    /// addition to the <see cref="References"/> edge every mention has, and without a place of its own.
    /// </summary>
    NamesOnly = 15,
}
