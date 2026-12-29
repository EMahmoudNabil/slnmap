using System.Text.Json;
using System.Text.Json.Serialization;
using Slnmap.Core.Graph;

namespace Slnmap.Analysis;

/// <summary>
/// Raised for a malformed or unsupported `slnmap-ts` JSON artifact — caught at the CLI boundary
/// and reported without a stack trace, in the spirit of slnmap's own CLI error conventions
/// (corrective, actionable; see <c>Slnmap.Analysis.TsConfigError</c>'s counterpart on the Node
/// side, which this deliberately mirrors).
/// </summary>
public sealed class TsArtifactException(string message) : Exception(message);

/// <summary>One call site as the `slnmap-ts` JSON artifact represents it (schemaVersion 2).</summary>
public sealed record TsArtifactCallSite(
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("verb")] string? Verb,
    [property: JsonPropertyName("template")] string? Template,
    [property: JsonPropertyName("resolutionTier")] string? ResolutionTier,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("spanStart")] int SpanStart,
    [property: JsonPropertyName("spanEnd")] int SpanEnd,
    [property: JsonPropertyName("fromFactory")] bool FromFactory = false,
    [property: JsonPropertyName("numberHoles")] IReadOnlyList<int>? NumberHoles = null);

public sealed record TsArtifactStats(
    [property: JsonPropertyName("resolvedCount")] int ResolvedCount,
    [property: JsonPropertyName("unresolvedCount")] int UnresolvedCount,
    [property: JsonPropertyName("coveragePercent")] double CoveragePercent,
    [property: JsonPropertyName("byCategory")] Dictionary<string, int>? ByCategory);

/// <summary>
/// What `--exclude` left out of the extractor's walk. Additive to schemaVersion 2: an
/// artifact from a slnmap-ts that predates it simply has no <c>exclusions</c> object, which reads
/// as <see langword="null"/> here — never a parse failure.
/// </summary>
public sealed record TsArtifactExclusions(
    [property: JsonPropertyName("patterns")] IReadOnlyList<string>? Patterns,
    [property: JsonPropertyName("excludedFileCount")] int ExcludedFileCount,
    [property: JsonPropertyName("unmatchedPatterns")] IReadOnlyList<string>? UnmatchedPatterns);

/// <summary>A component or hook the structure section declares (<c>kind</c> is <c>component</c> or <c>hook</c>).</summary>
public sealed record TsStructureSymbol(
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("fqn")] string? Fqn,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("spanStart")] int SpanStart,
    [property: JsonPropertyName("spanEnd")] int SpanEnd,
    [property: JsonPropertyName("exported")] bool Exported);

/// <summary>One structural edge: <c>kind</c> is imports, reExports, renders or usesHook; <c>from</c>/<c>to</c> are fqns.</summary>
public sealed record TsStructureEdge(
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("from")] string? From,
    [property: JsonPropertyName("to")] string? To,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("spanStart")] int SpanStart,
    [property: JsonPropertyName("memberOnly")] bool MemberOnly = false,
    [property: JsonPropertyName("moreSpanStarts")] IReadOnlyList<int>? MoreSpanStarts = null);

public sealed record TsStructureUnresolved(
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("spanStart")] int SpanStart,
    [property: JsonPropertyName("spanEnd")] int SpanEnd);

public sealed record TsStructureStats(
    [property: JsonPropertyName("modules")] int Modules,
    [property: JsonPropertyName("components")] int Components,
    [property: JsonPropertyName("hooks")] int Hooks,
    [property: JsonPropertyName("unresolvedCount")] int UnresolvedCount,
    [property: JsonPropertyName("byCategory")] Dictionary<string, int>? ByCategory);

/// <summary>
/// The structural React/TypeScript graph (imports, hook usage, component renders). Additive to
/// schemaVersion 2: an artifact from a slnmap-ts that predates it, or that ran with
/// <c>--no-structure</c>, has no <c>structure</c> object, which reads as <see langword="null"/>. The same
/// for <c>declarations</c> (functions, types and values; <c>kind</c> says which) and <c>uses</c> (edges
/// without a <c>kind</c>), which slnmap-ts has since 0.6.0.
/// </summary>
public sealed record TsStructure(
    [property: JsonPropertyName("modules")] IReadOnlyList<string>? Modules,
    [property: JsonPropertyName("symbols")] IReadOnlyList<TsStructureSymbol>? Symbols,
    [property: JsonPropertyName("edges")] IReadOnlyList<TsStructureEdge>? Edges,
    [property: JsonPropertyName("unresolved")] IReadOnlyList<TsStructureUnresolved>? Unresolved,
    [property: JsonPropertyName("stats")] TsStructureStats? Stats,
    [property: JsonPropertyName("declarations")] IReadOnlyList<TsStructureSymbol>? Declarations = null,
    [property: JsonPropertyName("uses")] IReadOnlyList<TsStructureEdge>? Uses = null);

public sealed record TsArtifact(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("producer")] string? Producer,
    [property: JsonPropertyName("producerVersion")] string? ProducerVersion,
    [property: JsonPropertyName("stats")] TsArtifactStats? Stats,
    [property: JsonPropertyName("callSites")] IReadOnlyList<TsArtifactCallSite>? CallSites,
    [property: JsonPropertyName("exclusions")] TsArtifactExclusions? Exclusions = null,
    [property: JsonPropertyName("structure")] TsStructure? Structure = null);

/// <summary>
/// Parsing, validation, and graph-node construction for the `slnmap-ts` JSON artifact
/// (reports/ts-extractor-investigation.md §Q1/§Q2; schemaVersion 2 per
/// reports/analyze-ts-verb-report.md Part 0). Everything here is pure — no SQLite, no process
/// spawning; the `analyze-ts` CLI verb (Program.cs) orchestrates around it.
/// </summary>
public static class TsArtifactFacts
{
    public const int SupportedSchemaVersion = 2;
    private const string ExpectedProducer = "slnmap-ts";

    /// <summary>The node kinds frontend ingestion owns: each run replaces all of them (§Q1.2).</summary>
    public static IReadOnlyList<NodeKind> NodeKinds { get; } = [NodeKind.FrontendCallSite, NodeKind.UnresolvedCallSite];

    /// <summary>
    /// The node kinds the structure section owns. Replaced as a set when (and only when) the
    /// artifact has a structure section: an artifact without one leaves the stored structure alone.
    /// </summary>
    public static IReadOnlyList<NodeKind> StructureNodeKinds { get; } =
    [
        NodeKind.FrontendModule, NodeKind.FrontendComponent, NodeKind.FrontendHook, NodeKind.UnresolvedReference,
        NodeKind.FrontendFunction, NodeKind.FrontendType, NodeKind.FrontendValue,
    ];

    /// <summary>The edge kinds the structure section owns, each replaced as a whole on ingestion.</summary>
    public static IReadOnlyList<RelationshipKind> StructureEdgeKinds { get; } =
        [RelationshipKind.Imports, RelationshipKind.ReExports, RelationshipKind.Renders, RelationshipKind.UsesHook, RelationshipKind.Uses, RelationshipKind.UsesMember];

    /// <summary>The node kinds an ingestion of <paramref name="artifact"/> replaces.</summary>
    public static IReadOnlyList<NodeKind> NodeKindsFor(TsArtifact artifact) =>
        artifact.Structure is null ? NodeKinds : [.. NodeKinds, .. StructureNodeKinds];

    /// <summary>
    /// The globs `analyze-ts --exclude-tests` adds: the file- and folder-name conventions
    /// of Jest/Vitest (<c>__tests__</c>, <c>__mocks__</c>, <c>*.test.*</c>, <c>*.spec.*</c>),
    /// Playwright (<c>e2e/</c>, <c>*.spec.*</c>) and Cypress (<c>cypress/</c>, <c>*.cy.*</c>) —
    /// names that mean test code and nothing else. Deliberately NOT <c>test/</c> or
    /// <c>tests/</c>: those also name app routes and features. Opt-in, never a default: test code
    /// that calls the API (a Playwright <c>request.get</c>) is a real consumer of an endpoint, and
    /// leaving it out silently would change existing graphs on upgrade.
    /// </summary>
    public static IReadOnlyList<string> TestFileGlobs { get; } =
    [
        "**/__tests__/**",
        "**/__mocks__/**",
        "**/*.test.*",
        "**/*.spec.*",
        "**/*.cy.*",
        "**/e2e/**",
        "**/cypress/**",
    ];

    /// <summary>
    /// The globs `analyze-ts` passes to the extractor as <c>--exclude</c>: the user's own
    /// (trimmed, empties dropped, duplicates removed, order kept), then <see cref="TestFileGlobs"/>
    /// when <paramref name="excludeTests"/> is set. Empty when neither was asked for — and then
    /// no <c>--exclude</c> reaches the extractor at all, so a slnmap-ts that predates the option
    /// keeps working for everyone who doesn't use it.
    /// </summary>
    public static IReadOnlyList<string> ExcludeGlobs(IEnumerable<string>? userGlobs, bool excludeTests)
    {
        var globs = new List<string>();
        foreach (string glob in (userGlobs ?? []).Concat(excludeTests ? TestFileGlobs : []))
        {
            string trimmed = glob.Trim();
            if (trimmed.Length > 0 && !globs.Contains(trimmed, StringComparer.Ordinal))
            {
                globs.Add(trimmed);
            }
        }

        return globs;
    }

    /// <summary>
    /// Parses and fully validates the artifact — every call site is checked before any node is
    /// built from any of them, so a malformed artifact is always a clean failure, never a
    /// partial ingest (Task B Part 2 step 4).
    /// </summary>
    public static TsArtifact Parse(string json)
    {
        TsArtifact? artifact;
        try
        {
            artifact = JsonSerializer.Deserialize<TsArtifact>(json);
        }
        catch (JsonException e)
        {
            throw new TsArtifactException($"Malformed slnmap-ts artifact: not valid JSON ({e.Message}).");
        }

        if (artifact is null)
        {
            throw new TsArtifactException("Malformed slnmap-ts artifact: the JSON document is empty or 'null'.");
        }

        Validate(artifact);
        return WithoutGeneratedFiles(artifact);
    }

    /// <summary>
    /// Drops what frameworks generate next to the source: Next.js writes route types under
    /// <c>.next/</c> that import every page, and its default tsconfig includes them, so each page
    /// would have a dependent nobody wrote. slnmap-ts skips these from 0.5.0; this covers the
    /// versions before it.
    /// </summary>
    private static TsArtifact WithoutGeneratedFiles(TsArtifact artifact)
    {
        var sites = artifact.CallSites!.Where(static s => !IsGenerated(s.File!)).ToList();
        var structure = artifact.Structure;
        bool sitesChanged = sites.Count != artifact.CallSites!.Count;
        bool structureChanged = structure is not null
            && (structure.Modules!.Any(IsGenerated) || structure.Unresolved!.Any(static u => IsGenerated(u.File!)));
        if (!sitesChanged && !structureChanged)
        {
            return artifact;
        }

        if (sitesChanged)
        {
            var unresolved = sites.Where(static s => s.Kind == "UnresolvedCallSite").ToList();
            int resolved = sites.Count - unresolved.Count;
            artifact = artifact with
            {
                CallSites = sites,
                Stats = artifact.Stats is null ? null : new TsArtifactStats(
                    resolved,
                    unresolved.Count,
                    sites.Count == 0 ? 100 : Math.Round(100.0 * resolved / sites.Count, 1),
                    CountByCategory(unresolved.Select(static s => s.Category!))),
            };
        }

        if (structureChanged)
        {
            var modules = structure!.Modules!.Where(static m => !IsGenerated(m)).ToList();
            var symbols = structure.Symbols!.Where(static s => !IsGenerated(s.File!)).ToList();
            var unresolved = structure.Unresolved!.Where(static u => !IsGenerated(u.File!)).ToList();
            artifact = artifact with
            {
                Structure = new TsStructure(
                    modules,
                    symbols,
                    structure.Edges!.Where(static e => !IsGenerated(e.File!) && !IsGenerated(e.To!)).ToList(),
                    unresolved,
                    structure.Stats is null ? null : new TsStructureStats(
                        modules.Count,
                        symbols.Count(static s => s.Kind == "component"),
                        symbols.Count(static s => s.Kind == "hook"),
                        unresolved.Count,
                        CountByCategory(unresolved.Select(static u => u.Category!))),
                    structure.Declarations?.Where(static d => !IsGenerated(d.File!)).ToList(),
                    structure.Uses?.Where(static u => !IsGenerated(u.File!) && !IsGenerated(u.To!)).ToList()),
            };
        }

        return artifact;
    }

    private static Dictionary<string, int> CountByCategory(IEnumerable<string> categories) =>
        categories.GroupBy(static c => c, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);

    /// <summary>Whether a project-relative path (or a symbol's "path#Name") is in a framework's output directory.</summary>
    private static bool IsGenerated(string path) =>
        GeneratedDirectories.Any(d => path.StartsWith(d, StringComparison.Ordinal) || path.Contains("/" + d, StringComparison.Ordinal));

    private static readonly string[] GeneratedDirectories = [".next/", ".nuxt/", ".svelte-kit/", ".astro/", ".vercel/"];

    private static void Validate(TsArtifact artifact)
    {
        if (artifact.SchemaVersion == 1)
        {
            throw new TsArtifactException(
                "This artifact was produced by slnmap-ts < 0.2.0 (schemaVersion 1), which analyze-ts no " +
                "longer supports — it predates spanStart/spanEnd. Re-run extraction with slnmap-ts >= 0.2.0.");
        }

        if (artifact.SchemaVersion != SupportedSchemaVersion)
        {
            throw new TsArtifactException(
                $"Unsupported slnmap-ts artifact schemaVersion {artifact.SchemaVersion} (expected {SupportedSchemaVersion}).");
        }

        if (!string.Equals(artifact.Producer, ExpectedProducer, StringComparison.Ordinal))
        {
            throw new TsArtifactException(
                $"Unexpected artifact producer '{artifact.Producer ?? "(none)"}' (expected '{ExpectedProducer}').");
        }

        if (artifact.CallSites is null)
        {
            throw new TsArtifactException("Malformed slnmap-ts artifact: 'callSites' is missing.");
        }

        for (int i = 0; i < artifact.CallSites.Count; i++)
        {
            ValidateCallSite(artifact.CallSites[i], i);
        }

        if (artifact.Structure is { } structure)
        {
            ValidateStructure(structure);
        }
    }

    private static void ValidateStructure(TsStructure structure)
    {
        if (structure.Modules is null || structure.Symbols is null || structure.Edges is null || structure.Unresolved is null)
        {
            throw new TsArtifactException(
                "Malformed slnmap-ts artifact: 'structure' must have 'modules', 'symbols', 'edges' and 'unresolved'.");
        }

        for (int i = 0; i < structure.Modules.Count; i++)
        {
            if (string.IsNullOrEmpty(structure.Modules[i]))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.modules[{i}] is empty.");
            }
        }

        for (int i = 0; i < structure.Symbols.Count; i++)
        {
            var symbol = structure.Symbols[i];
            if (string.IsNullOrEmpty(symbol.Fqn) || string.IsNullOrEmpty(symbol.Name) || string.IsNullOrEmpty(symbol.File))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.symbols[{i}] is missing 'fqn', 'name' or 'file'.");
            }

            if (symbol.Kind is not ("component" or "hook"))
            {
                throw new TsArtifactException(
                    $"Malformed slnmap-ts artifact: structure.symbols[{i}] has unrecognized kind '{symbol.Kind ?? "(none)"}'.");
            }
        }

        for (int i = 0; i < (structure.Declarations?.Count ?? 0); i++)
        {
            // A kind this slnmap does not know is skipped when the nodes are built, like an unknown edge kind.
            var declaration = structure.Declarations![i];
            if (string.IsNullOrEmpty(declaration.Kind) || string.IsNullOrEmpty(declaration.Fqn) || string.IsNullOrEmpty(declaration.Name) || string.IsNullOrEmpty(declaration.File))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.declarations[{i}] is missing 'kind', 'fqn', 'name' or 'file'.");
            }
        }

        for (int i = 0; i < (structure.Uses?.Count ?? 0); i++)
        {
            var use = structure.Uses![i];
            if (string.IsNullOrEmpty(use.From) || string.IsNullOrEmpty(use.To) || string.IsNullOrEmpty(use.File))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.uses[{i}] is missing 'from', 'to' or 'file'.");
            }
        }

        // An edge of a kind this slnmap does not know is skipped when the edges are built (a newer
        // extractor may add kinds); one missing its endpoints is malformed whatever its kind.
        for (int i = 0; i < structure.Edges.Count; i++)
        {
            var edge = structure.Edges[i];
            if (string.IsNullOrEmpty(edge.Kind) || string.IsNullOrEmpty(edge.From) || string.IsNullOrEmpty(edge.To) || string.IsNullOrEmpty(edge.File))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.edges[{i}] is missing 'kind', 'from', 'to' or 'file'.");
            }
        }

        for (int i = 0; i < structure.Unresolved.Count; i++)
        {
            var item = structure.Unresolved[i];
            if (string.IsNullOrEmpty(item.Category) || string.IsNullOrEmpty(item.Reason) || string.IsNullOrEmpty(item.File))
            {
                throw new TsArtifactException($"Malformed slnmap-ts artifact: structure.unresolved[{i}] is missing 'category', 'reason' or 'file'.");
            }
        }
    }

    private static void ValidateCallSite(TsArtifactCallSite site, int index)
    {
        if (string.IsNullOrEmpty(site.File))
        {
            throw new TsArtifactException($"Malformed slnmap-ts artifact: callSites[{index}] is missing 'file'.");
        }

        if (string.IsNullOrEmpty(site.Verb))
        {
            throw new TsArtifactException($"Malformed slnmap-ts artifact: callSites[{index}] is missing 'verb'.");
        }

        switch (site.Kind)
        {
            case "FrontendCallSite":
                if (string.IsNullOrEmpty(site.Template))
                {
                    throw new TsArtifactException(
                        $"Malformed slnmap-ts artifact: callSites[{index}] (FrontendCallSite) is missing 'template'.");
                }

                break;
            case "UnresolvedCallSite":
                if (string.IsNullOrEmpty(site.Category) || string.IsNullOrEmpty(site.Reason))
                {
                    throw new TsArtifactException(
                        $"Malformed slnmap-ts artifact: callSites[{index}] (UnresolvedCallSite) is missing 'category' or 'reason'.");
                }

                break;
            default:
                throw new TsArtifactException(
                    $"Malformed slnmap-ts artifact: callSites[{index}] has unrecognized kind '{site.Kind ?? "(none)"}'.");
        }
    }

    /// <summary>
    /// Builds the frontend graph nodes from a validated artifact. Identity (<c>fqn</c>) is built
    /// from the artifact's project-root-relative <c>file</c> — portable across machines, per the
    /// investigation §Q2.2 scheme (<c>"{VERB} {relativeFile}:{line}:{column}"</c> /
    /// <c>"{VERB-or-UNKNOWN} {category} {relativeFile}:{line}:{column}"</c>). The <c>file</c>/span
    /// columns instead store the ABSOLUTE path (resolved against <paramref name="frontendRoot"/>)
    /// — matching the Roslyn side's own convention of storing whatever MSBuildWorkspace's syntax
    /// tree gives it (an absolute path), so file-based navigation and incremental tooling work
    /// identically for nodes from either producer. Node identity therefore stays portable
    /// (survives the frontend root moving to a different path on a different machine) while
    /// navigation data is machine-accurate — the same split the Roslyn side already has between
    /// its symbol-based <c>fqn</c> and its absolute <c>file</c> column.
    /// One call of a factory makes every call of the service it returns, all at one place: those carry
    /// their URL behind the place (<see cref="CallSiteIdentity"/>).
    /// </summary>
    public static IReadOnlyList<SymbolNode> BuildNodes(TsArtifact artifact, string frontendRoot)
    {
        var nodes = new List<SymbolNode>(artifact.CallSites!.Count);
        var shared = artifact.CallSites.Where(static s => s.Kind == "FrontendCallSite")
            .GroupBy(static s => (s.Verb, s.File, s.Line, s.Column)).Where(static g => g.Select(static s => s.Template).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(static g => g.Key).ToHashSet();
        foreach (var site in artifact.CallSites)
        {
            string relativeFile = site.File!;
            string absoluteFile = Path.GetFullPath(Path.Combine(frontendRoot, relativeFile.Replace('/', Path.DirectorySeparatorChar)));
            var span = new SourceSpan(site.SpanStart, site.SpanEnd);
            string location = $"{relativeFile}:{site.Line}:{site.Column}";

            SymbolNode node = site.Kind == "FrontendCallSite"
                ? SymbolNode.Create(
                    NodeKind.FrontendCallSite,
                    name: site.Template!,
                    fqn: CallSiteIdentity.Of(site.Verb, location, site.Template, shared.Contains((site.Verb, site.File, site.Line, site.Column))),
                    filePath: absoluteFile,
                    span: span,
                    memberFlags: CallSiteIdentity.MemberFlagsOf(site.FromFactory, site.NumberHoles))
                : SymbolNode.Create(
                    NodeKind.UnresolvedCallSite,
                    name: $"{site.Category}: {site.Reason}",
                    fqn: $"{site.Verb} {site.Category} {location}",
                    filePath: absoluteFile,
                    span: span);

            nodes.Add(node);
        }

        if (artifact.Structure is { } structure)
        {
            nodes.AddRange(BuildStructureNodes(structure, frontendRoot));
        }

        return nodes;
    }

    private static string AbsolutePath(string frontendRoot, string relativeFile) =>
        Path.GetFullPath(Path.Combine(frontendRoot, relativeFile.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Nodes of the structure section: a <see cref="NodeKind.FrontendModule"/> per file
    /// (fqn = relative path), a component/hook per declaration (fqn = <c>file#Name</c>, member flag
    /// <c>exported</c>), and an <see cref="NodeKind.UnresolvedReference"/> per reference the
    /// extractor could not resolve. As with call sites, identity is project-relative (portable) and
    /// the file column is absolute (navigable).
    /// </summary>
    private static List<SymbolNode> BuildStructureNodes(TsStructure structure, string frontendRoot)
    {
        var nodes = new List<SymbolNode>();
        foreach (string module in structure.Modules!)
        {
            nodes.Add(SymbolNode.Create(
                NodeKind.FrontendModule,
                name: Path.GetFileName(module),
                fqn: module,
                filePath: AbsolutePath(frontendRoot, module)));
        }

        foreach (var (symbol, kind) in DeclaredBy(structure))
        {
            nodes.Add(SymbolNode.Create(
                kind,
                name: symbol.Name!,
                fqn: symbol.Fqn!,
                filePath: AbsolutePath(frontendRoot, symbol.File!),
                span: new SourceSpan(symbol.SpanStart, symbol.SpanEnd),
                memberFlags: symbol.Exported ? "exported" : null));
        }

        foreach (var item in structure.Unresolved!)
        {
            nodes.Add(SymbolNode.Create(
                NodeKind.UnresolvedReference,
                name: $"{item.Category}: {item.Reason}",
                fqn: $"{item.Category} {item.File}:{item.Line}:{item.Column}",
                filePath: AbsolutePath(frontendRoot, item.File!),
                span: new SourceSpan(item.SpanStart, item.SpanEnd)));
        }

        return nodes;
    }

    /// <summary>The components, hooks and other declarations of the section, each with its node kind.</summary>
    private static IEnumerable<(TsStructureSymbol Symbol, NodeKind Kind)> DeclaredBy(TsStructure structure) =>
        structure.Symbols!.Concat(structure.Declarations ?? [])
            .Select(static symbol => (symbol, symbol.Kind switch
            {
                "component" => NodeKind.FrontendComponent,
                "hook" => NodeKind.FrontendHook,
                "function" => NodeKind.FrontendFunction,
                "type" => NodeKind.FrontendType,
                "value" => NodeKind.FrontendValue,
                _ => NodeKind.Unknown,
            }))
            .Where(static declared => declared.Item2 != NodeKind.Unknown);

    /// <summary>
    /// The edges of the structure section, one list per kind (what <c>ReplaceEdgesAsync</c>
    /// takes), each located at the first reference written in the source file. An edge whose
    /// endpoint is not a node of the section, or of a kind this slnmap does not know, is skipped.
    /// Every kind in <see cref="StructureEdgeKinds"/> has an entry, empty when there are none, so
    /// the stored edges of a kind the new artifact no longer has are removed.
    /// </summary>
    public static IReadOnlyDictionary<RelationshipKind, IReadOnlyList<RelationshipEdge>> BuildStructureEdges(TsArtifact artifact, string frontendRoot)
    {
        var result = StructureEdgeKinds.ToDictionary(static kind => kind, static _ => new List<RelationshipEdge>());
        if (artifact.Structure is not { } structure)
        {
            return result.ToDictionary(static e => e.Key, static e => (IReadOnlyList<RelationshipEdge>)e.Value);
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string module in structure.Modules!)
        {
            ids[module] = SymbolNode.CreateId(NodeKind.FrontendModule, module);
        }

        foreach (var (symbol, kind) in DeclaredBy(structure))
        {
            ids[symbol.Fqn!] = SymbolNode.CreateId(kind, symbol.Fqn!);
        }

        foreach (var use in structure.Uses ?? [])
        {
            if (ids.TryGetValue(use.From!, out string? user) && ids.TryGetValue(use.To!, out string? used))
            {
                var kind = use.MemberOnly ? RelationshipKind.UsesMember : RelationshipKind.Uses;
                result[kind].Add(new RelationshipEdge(user, used, kind)
                {
                    Location = new EdgeLocation(AbsolutePath(frontendRoot, use.File!), use.SpanStart),
                    MoreSpans = use.MoreSpanStarts ?? [],
                });
            }
        }

        if (structure.Uses is not null)
        {
            result[RelationshipKind.Uses].AddRange(CallSiteHolders(artifact, structure, ids, frontendRoot));
            result[RelationshipKind.Uses].AddRange(RouteHandlerCalls(artifact, structure, ids, frontendRoot));
        }

        foreach (var edge in structure.Edges!)
        {
            RelationshipKind? kind = edge.Kind switch
            {
                "imports" => RelationshipKind.Imports,
                "reExports" => RelationshipKind.ReExports,
                "renders" => RelationshipKind.Renders,
                "usesHook" => RelationshipKind.UsesHook,
                _ => null,
            };
            if (kind is null || !ids.TryGetValue(edge.From!, out string? sourceId) || !ids.TryGetValue(edge.To!, out string? targetId))
            {
                continue;
            }

            result[kind.Value].Add(new RelationshipEdge(sourceId, targetId, kind.Value)
            {
                Location = new EdgeLocation(AbsolutePath(frontendRoot, edge.File!), edge.SpanStart),
                MoreSpans = edge.MoreSpanStarts ?? [],
            });
        }

        return result.ToDictionary(static e => e.Key, static e => (IReadOnlyList<RelationshipEdge>)e.Value);
    }

    /// <summary>
    /// From the innermost declaration around each HTTP call (or its module) to the call: the step between
    /// "this endpoint is called here" and "this function is what the page runs".
    /// </summary>
    private static IEnumerable<RelationshipEdge> CallSiteHolders(TsArtifact artifact, TsStructure structure, Dictionary<string, string> ids, string frontendRoot)
    {
        var byFile = DeclaredBy(structure).Select(static d => d.Symbol).ToLookup(static s => s.File!, StringComparer.Ordinal);
        var sites = artifact.CallSites!.Zip(BuildNodes(artifact with { Structure = null }, frontendRoot));
        foreach (var (site, node) in sites)
        {
            var holder = byFile[site.File!].Where(s => s.SpanStart <= site.SpanStart && site.SpanEnd <= s.SpanEnd).MinBy(static s => s.SpanEnd - s.SpanStart);
            if (ids.TryGetValue(holder?.Fqn ?? site.File!, out string? holderId))
            {
                yield return new RelationshipEdge(holderId, node.Id, RelationshipKind.Uses) { Location = new EdgeLocation(node.FilePath!, site.SpanStart) };
            }
        }
    }

    /// <summary>
    /// From a call of the frontend's own server to the Next.js route handler that answers it:
    /// <c>fetch('/api/auth/login', { method: 'POST' })</c> runs <c>app/api/auth/login/route.ts#POST</c>.
    /// Without it the way from an endpoint to a page ends at such a handler, which nothing imports.
    /// </summary>
    private static IEnumerable<RelationshipEdge> RouteHandlerCalls(TsArtifact artifact, TsStructure structure, Dictionary<string, string> ids, string frontendRoot)
    {
        var handlers = DeclaredBy(structure)
            .Where(static d => d.Kind == NodeKind.FrontendFunction && RouteHandlerUrl(d.Symbol.File!) is not null)
            .ToLookup(static d => $"{d.Symbol.Name} {RouteHandlerUrl(d.Symbol.File!)}", static d => d.Symbol, StringComparer.Ordinal);
        foreach (var (site, node) in artifact.CallSites!.Zip(BuildNodes(artifact with { Structure = null }, frontendRoot)))
        {
            if (site is not { Verb: { } verb, Template: { } template })
            {
                continue;
            }

            foreach (var handler in handlers[$"{verb} {template.Split('?')[0]}"])
            {
                yield return new RelationshipEdge(node.Id, ids[handler.Fqn!], RelationshipKind.Uses) { Location = new EdgeLocation(node.FilePath!, site.SpanStart) };
            }
        }
    }

    /// <summary>"src/app/(auth)/api/sessions/[id]/route.ts" answers "/api/sessions/{*}"; null for any other file, and for a catch-all.</summary>
    private static string? RouteHandlerUrl(string file)
    {
        string[] parts = file.Split('/');
        int app = Array.IndexOf(parts, "app");
        return app < 0 || app > 1 || Path.GetFileNameWithoutExtension(parts[^1]) != "route" || file.Contains("[...", StringComparison.Ordinal)
            ? null
            : "/" + string.Join('/', parts[(app + 1)..^1].Where(static p => !p.StartsWith('(') && !p.StartsWith('@')).Select(static p => p.StartsWith('[') ? "{*}" : p));
    }

    /// <summary>
    /// Kind-scoped prune-and-replace (investigation §Q1.2): a NEW graph containing
    /// <paramref name="existing"/>'s nodes and edges MINUS any existing
    /// <see cref="NodeKind.FrontendCallSite"/>/<see cref="NodeKind.UnresolvedCallSite"/> nodes,
    /// plus <paramref name="newNodes"/>. Expressed as "build a graph without the stale kinds"
    /// rather than adding a removal API to <see cref="CodeGraph"/> — nothing else in slnmap
    /// needs node removal.
    ///
    /// cross-stack-linker-investigation.md §Q3 prerequisite: this used to carry every existing
    /// edge over unconditionally, correct only while these two kinds carried zero edges. Now
    /// that the cross-stack linker attaches <c>CallsEndpoint</c> edges to
    /// <see cref="NodeKind.FrontendCallSite"/> nodes, an edge sourced from (or targeting) a
    /// pruned node must not survive as a dangling row — nodes are added to <paramref name="merged"/>
    /// FIRST, then edges are kept only when both endpoints are still present, mirroring
    /// <c>SolutionAnalysisEngine.PruneDanglingEdges</c>'s already-shipped, kind-agnostic
    /// existence check for the exact same reason.
    ///
    /// The in-memory reference for this rule. The `analyze-ts` verb applies it to the stored graph
    /// in place (<c>IGraphStore.ReplaceNodesAsync</c> with <see cref="NodeKinds"/>) instead of
    /// loading and rewriting the whole database. It checks only the edges of the nodes it removes;
    /// a graph `analyze` saved has no other dangling edge (PruneDanglingEdges), so the result is the same.
    /// </summary>
    public static CodeGraph MergeIntoGraph(CodeGraph existing, IReadOnlyList<SymbolNode> newNodes)
    {
        var merged = new CodeGraph();
        // The structure kinds are replaced only by an artifact that carries a structure section
        // (its nodes are among newNodes); structural edges are written separately, per kind.
        bool replacesStructure = newNodes.Any(static n => StructureNodeKinds.Contains(n.Kind));
        foreach (var node in existing.Nodes)
        {
            if (NodeKinds.Contains(node.Kind) || (replacesStructure && StructureNodeKinds.Contains(node.Kind)))
            {
                continue;
            }

            merged.AddNode(node);
        }

        foreach (var node in newNodes)
        {
            merged.AddNode(node);
        }

        foreach (var edge in existing.Edges)
        {
            if (merged.ContainsNode(edge.SourceId) && merged.ContainsNode(edge.TargetId))
            {
                merged.AddEdge(edge);
            }
        }

        // Frontend ingestion never produces C# facts; carry every existing one forward.
        merged.CopyFactsFrom(existing);
        return merged;
    }
}
