namespace Slnmap.Storage;

/// <summary>DDL and versioning for the Slnmap SQLite database.</summary>
internal static class SqliteSchema
{
    /// <summary>
    /// Current schema version, stored in <c>meta('schema_version')</c>. Bump whenever the DDL below
    /// changes in a way that makes an existing database unreadable.
    /// </summary>
    /// <remarks>
    /// v2 (v0.14.0): <c>nodes.accessibility</c> plus the file-owned fact tables
    /// (<c>external_calls</c>, <c>di_registrations</c>, <c>attribute_usages</c>, <c>disclosures</c>). A v1 database is
    /// never migrated in place — <c>analyze</c> rebuilds it — but read paths must still tolerate
    /// one (a running server pointed at a not-yet-rebuilt graph).
    /// <para>
    /// v3, three additions in one version:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>edges.file</c> / <c>edges.span_start</c> — where the edge's first reference is written, so
    /// usage tools print the reference's line instead of the containing member's. <c>file</c> is
    /// NULL when it equals the source node's file (nearly always), so the cost is the offset alone.
    /// </description></item>
    /// <item><description>
    /// <c>external_bases</c> — a type's direct base class and interfaces that live outside the
    /// solution: the definition's FQN through <c>external_targets</c> (shared with
    /// <c>external_calls</c>; the lookup key) and, in <c>constructed_fqn</c>, the form the type
    /// actually uses (<c>IComparable&lt;Order&gt;</c>, shown by get_type_hierarchy) — NULL when it
    /// reads the same as the definition.
    /// </description></item>
    /// <item><description>
    /// <c>mapping_pairs</c> — object-mapper calls (Mapster, AutoMapper) pairing a source type with
    /// a destination type, so impact_analysis/find_usages can list the destination members a mapper
    /// fills by name.
    /// </description></item>
    /// </list>
    /// <para>
    /// A v2 database is rebuilt by <c>analyze</c> like a v1 one (the version differs), and read
    /// paths tolerate it: no edge locations (tools fall back to the member's line), no external
    /// bases, no mapping pairs (the mapping section says the graph predates them).
    /// </para>
    /// <para>
    /// v4: <c>edges.is_implicit</c> — 1 when no reference behind the edge writes the target's name
    /// (<c>var</c>, a target-typed <c>new()</c>), so find_usages can mark the row; NULL otherwise,
    /// so it costs nothing on the common edge. The same graph also gains the references written
    /// in type headers (base lists, primary-constructor parameters, constraints) and base-list
    /// locations on Inherits/Implements edges; a v3 graph has none of it, so the version forces
    /// the rebuild. Read paths tolerate a v3 database: no edge is implicit.
    /// </para>
    /// <para>
    /// v5: <c>edges.more_spans</c> — the offsets of the member's other references to the target, behind the first
    /// one, as "120,344"; NULL for the common edge with one reference. Without it an answer names the first line
    /// only and hides the rest. A v4 graph does not have them, so the version forces the rebuild. Read paths
    /// tolerate a v4 database: every edge has its first reference only.
    /// </para>
    /// </remarks>
    public const int Version = 5;

    /// <summary>
    /// Schema per the E3 plan. <c>nodes.kind</c> / <c>edges.kind</c> store the enum member
    /// <em>name</em> (e.g. <c>"Class"</c>, <c>"Calls"</c>) as TEXT; span is split into
    /// <c>span_start</c> / <c>span_end</c>, both null for symbols without a single location.
    /// </summary>
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS nodes (
            id         TEXT PRIMARY KEY,
            kind       TEXT NOT NULL,
            name       TEXT NOT NULL,
            fqn        TEXT NOT NULL,
            file       TEXT NULL,
            span_start INTEGER NULL,
            span_end   INTEGER NULL,
            accessibility TEXT NULL,
            member_flags  TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_nodes_name ON nodes(name);
        CREATE INDEX IF NOT EXISTS idx_nodes_fqn ON nodes(fqn);

        CREATE TABLE IF NOT EXISTS edges (
            source_id  TEXT NOT NULL,
            target_id  TEXT NOT NULL,
            kind       TEXT NOT NULL,
            file       TEXT NULL,
            span_start INTEGER NULL,
            is_implicit INTEGER NULL,
            more_spans TEXT NULL,
            PRIMARY KEY (source_id, target_id, kind)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_edges_source ON edges(source_id, kind);
        CREATE INDEX IF NOT EXISTS idx_edges_target ON edges(target_id, kind);

        CREATE TABLE IF NOT EXISTS files (
            path         TEXT PRIMARY KEY,
            content_hash TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS file_lines (
            path         TEXT PRIMARY KEY,
            content_hash TEXT NOT NULL,
            lines        BLOB NOT NULL
        );

        CREATE TABLE IF NOT EXISTS projects (
            id      INTEGER PRIMARY KEY CHECK (id = 1),
            content BLOB NOT NULL
        );

        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS external_targets (
            id        INTEGER PRIMARY KEY,
            fqn       TEXT NOT NULL UNIQUE,
            namespace TEXT NOT NULL,
            assembly  TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_external_targets_namespace ON external_targets(namespace);
        CREATE INDEX IF NOT EXISTS idx_external_targets_assembly ON external_targets(assembly);

        CREATE TABLE IF NOT EXISTS external_calls (
            caller_id  TEXT NOT NULL,
            target_id  INTEGER NOT NULL,
            call_count INTEGER NOT NULL,
            file       TEXT NOT NULL,
            span_start INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_external_calls_target ON external_calls(target_id);

        CREATE TABLE IF NOT EXISTS external_bases (
            type_id         TEXT NOT NULL,
            target_id       INTEGER NOT NULL,
            kind            TEXT NOT NULL,
            file            TEXT NOT NULL,
            span_start      INTEGER NOT NULL,
            constructed_fqn TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_external_bases_type ON external_bases(type_id);
        CREATE INDEX IF NOT EXISTS idx_external_bases_target ON external_bases(target_id);

        CREATE TABLE IF NOT EXISTS di_registrations (
            service_fqn       TEXT NOT NULL,
            impl_fqn          TEXT NULL,
            lifetime          TEXT NOT NULL,
            registration_kind TEXT NOT NULL,
            caller_id         TEXT NULL,
            file              TEXT NOT NULL,
            span_start        INTEGER NOT NULL,
            project           TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_di_registrations_service ON di_registrations(service_fqn);
        CREATE INDEX IF NOT EXISTS idx_di_registrations_impl ON di_registrations(impl_fqn);

        CREATE TABLE IF NOT EXISTS attribute_usages (
            target_id     TEXT NOT NULL,
            attribute_fqn TEXT NOT NULL,
            file          TEXT NOT NULL,
            span_start    INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_attribute_usages_fqn ON attribute_usages(attribute_fqn);

        CREATE TABLE IF NOT EXISTS mapping_pairs (
            source_fqn          TEXT NOT NULL,
            destination_fqn     TEXT NOT NULL,
            kind                TEXT NOT NULL,
            caller_id           TEXT NULL,
            file                TEXT NOT NULL,
            span_start          INTEGER NOT NULL,
            destination_members TEXT NOT NULL,
            configured_members  TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_mapping_pairs_source ON mapping_pairs(source_fqn);

        CREATE TABLE IF NOT EXISTS disclosures (
            kind       TEXT NOT NULL,
            detail     TEXT NOT NULL,
            file       TEXT NOT NULL,
            span_start INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_disclosures_kind ON disclosures(kind);
        """;
}
