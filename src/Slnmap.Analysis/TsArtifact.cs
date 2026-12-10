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
    [property: JsonPropertyName("spanEnd")] int SpanEnd);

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

public sealed record TsArtifact(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("producer")] string? Producer,
    [property: JsonPropertyName("producerVersion")] string? ProducerVersion,
    [property: JsonPropertyName("stats")] TsArtifactStats? Stats,
    [property: JsonPropertyName("callSites")] IReadOnlyList<TsArtifactCallSite>? CallSites,
    [property: JsonPropertyName("exclusions")] TsArtifactExclusions? Exclusions = null);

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
        return artifact;
    }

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
    /// </summary>
    public static IReadOnlyList<SymbolNode> BuildNodes(TsArtifact artifact, string frontendRoot)
    {
        var nodes = new List<SymbolNode>(artifact.CallSites!.Count);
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
                    fqn: $"{site.Verb} {location}",
                    filePath: absoluteFile,
                    span: span)
                : SymbolNode.Create(
                    NodeKind.UnresolvedCallSite,
                    name: $"{site.Category}: {site.Reason}",
                    fqn: $"{site.Verb} {site.Category} {location}",
                    filePath: absoluteFile,
                    span: span);

            nodes.Add(node);
        }

        return nodes;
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
        foreach (var node in existing.Nodes)
        {
            if (NodeKinds.Contains(node.Kind))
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
