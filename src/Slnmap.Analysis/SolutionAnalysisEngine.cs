using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Analysis;

/// <summary>
/// The per-solution analysis engine, shared verbatim by the cold path
/// (<see cref="RoslynSolutionAnalyzer"/> — open a workspace, analyze once, exit) and the resident
/// path (<see cref="ResidentAnalyzer"/> — keep the workspace warm and re-analyze on change).
/// One implementation, two entry points: the incremental plan is hash-driven, so it neither knows
/// nor cares whether the <see cref="Solution"/> snapshot came from a fresh load or from
/// <c>WithDocumentText</c> on a warm one.
/// </summary>
internal static class SolutionAnalysisEngine
{
    /// <summary>Opens a solution or project and surfaces actionable workspace diagnostics.</summary>
    public static async Task<Solution> OpenAsync(
        MSBuildWorkspace workspace,
        string path,
        Action<string>? warningSink,
        IProgress<AnalysisProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new AnalysisProgress("Loading", 0, 0));
        var loadProgress = progress is null ? null : new LoadProgressAdapter(progress);

        Solution solution;
        try
        {
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var project = await workspace.OpenProjectAsync(path, loadProgress, cancellationToken).ConfigureAwait(false);
                solution = project.Solution;
            }
            else
            {
                solution = await workspace.OpenSolutionAsync(path, loadProgress, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException && SdkResolutionDiagnostics.IsSdkResolutionFailure(e))
        {
            // The out-of-process build host can't resolve the SDK the solution requires (usually a
            // global.json pinning an uninstalled SDK). Surface an actionable message, not a stack trace.
            var installed = await DotnetSdks.ListAsync(cancellationToken).ConfigureAwait(false);
            var requirement = GlobalJson.FindSdkRequirement(path);
            throw new SdkNotFoundException(SdkResolutionDiagnostics.BuildMessage(path, requirement, installed.Versions), e);
        }

        foreach (var diagnostic in workspace.Diagnostics)
        {
            // A non-language project (e.g. a .dcproj) has no C# to analyze; dropping its diagnostic
            // rather than surfacing it keeps the warning list to things the user can act on.
            if (WarningReport.IsNonLanguageProjectDiagnostic(diagnostic.Message))
            {
                continue;
            }

            warningSink?.Invoke(diagnostic.Message);
        }

        return MigrationModel.Shorten(solution);
    }

    /// <summary>
    /// Analyzes a solution snapshot: hash → plan (full or incremental against
    /// <paramref name="previous"/>) → parallel walk of the planned documents → merge → prunes.
    /// </summary>
    public static async Task<AnalysisSnapshot> AnalyzeAsync(
        Solution solution,
        AnalysisSnapshot? previous,
        Action<string>? warningSink,
        IProgress<AnalysisProgress>? progress,
        CancellationToken cancellationToken,
        AnalysisOptions? options = null)
    {
        options ??= AnalysisOptions.Default;

        // One entry per csproj: multi-targeted projects appear once per TFM, and one TFM
        // is enough to shape the graph.
        var projects = solution.Projects
            .Where(static p => p.Language == LanguageNames.CSharp)
            .GroupBy(static p => p.FilePath, StringComparer.Ordinal)
            .Select(static g => g.First())
            .ToList();

        // Hash every document up front: input to the incremental planner, output for the next run.
        var documentPaths = projects
            .SelectMany(static p => p.Documents)
            .Select(static d => d.FilePath)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal);
        var currentFiles = FileHasher.ReadFiles(documentPaths, cancellationToken);
        var currentHashes = currentFiles.ToDictionary(static f => f.Key, static f => f.Value.ContentHash, StringComparer.Ordinal);

        // Restore state is checked on every project every run (cheap: the reference count plus
        // an assets-file read). A project analyzed without its dependencies is disclosed, never
        // silent. When the state differs from the previous run's (typically: the user ran
        // `dotnet restore` after a first analysis), no document changed, so an incremental run
        // would keep every stale result — the whole graph is rebuilt instead.
        var notRestored = DiagnoseRestore(projects);
        if (previous is not null && !SameRestoreState(previous.Graph, notRestored))
        {
            warningSink?.Invoke("Project restore state changed since the last analysis: performing full re-analysis.");
            previous = null;
        }

        var incomplete = notRestored.Select(static d => d.FilePath).ToHashSet(StringComparer.Ordinal);
        var plan = previous is null
            ? AnalysisPlan.Full(currentHashes.Keys)
            : IncrementalPlanner.Plan(previous, currentHashes);

        var work = projects
            .Select(p => (Project: p,
                Documents: p.Documents.Where(d => d.FilePath is not null && plan.FilesToAnalyze.Contains(d.FilePath)).ToList()))
            .ToList();
        int totalDocuments = work.Sum(static w => w.Documents.Count);
        int candidateDocuments = work.Sum(static w => w.Project.Documents.Count(static d => d.FilePath is not null));

        var results = new ConcurrentBag<DocumentResult>();
        var projectNodes = new List<SymbolNode>();
        int analyzedCount = 0;
        int compiledCount = 0;

        foreach (var (project, documents) in work)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new AnalysisProgress("Compiling", ++compiledCount, work.Count));

            // Warms the solution snapshot's compilation cache sequentially (in dependency
            // order), so the parallel semantic-model work below never rebuilds one.
            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                warningSink?.Invoke($"Skipping project '{project.Name}': no compilation available.");
                continue;
            }

            var projectNode = SymbolNode.Create(NodeKind.Project, project.Name, project.Name, project.FilePath);
            projectNodes.Add(projectNode);
            if (documents.Count == 0)
            {
                continue;
            }

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = cancellationToken,
            };
            await Parallel.ForEachAsync(documents, parallelOptions, async (document, ct) =>
            {
                try
                {
                    var result = await DocumentWalker.AnalyzeAsync(document, projectNode.Id, options, ct).ConfigureAwait(false);
                    if (result is not null)
                    {
                        // Without its packages nearly every name of a project binds to nothing.
                        results.Add(incomplete.Contains(project.FilePath!)
                            ? result with { Disclosures = [.. result.Disclosures.Where(static d => d.Kind != DisclosureKinds.UnresolvedName)] }
                            : result);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    warningSink?.Invoke($"Failed to analyze '{document.FilePath}': {e.Message}");
                }

                int done = Interlocked.Increment(ref analyzedCount);
                progress?.Report(new AnalysisProgress("Analyzing", done, totalDocuments));
            }).ConfigureAwait(false);
        }

        var graph = plan.BaselineGraph;
        var projectOfFile = ProjectOfFile(projectNodes);
        foreach (var projectNode in projectNodes)
        {
            graph.AddNode(projectNode);
        }

        foreach (var result in results)
        {
            Merge(graph, result, projectOfFile);
            foreach (var warning in result.Warnings)
            {
                warningSink?.Invoke(warning);
            }
        }

        // Owned by the project file, which no document walk ever evicts: replace them wholesale
        // with this run's diagnosis.
        graph.RemoveDisclosures(DisclosureKinds.ProjectNotRestored);
        foreach (var disclosure in notRestored)
        {
            graph.AddDisclosure(disclosure);
            warningSink?.Invoke(
                $"Project '{DisclosureKinds.ProjectNotRestoredName(disclosure.Detail)}' was analyzed with missing dependencies "
                + $"({DisclosureKinds.ProjectNotRestoredReason(disclosure.Detail)}). Its endpoints, DI registrations, "
                + "attribute usages, external calls and references are incomplete. Run 'dotnet restore' and re-analyze.");
        }

        int razorFilesDetected = CountRazorFiles(projects.Select(static p => p.FilePath).OfType<string>());

        // Order matters: dangling edges must go first, so orphan-namespace detection never
        // miscounts a namespace as "still has children" via an edge to a node that no longer
        // exists in the merged graph.
        graph = PruneDanglingEdges(graph);
        graph = PruneOrphanNamespaces(graph);

        var files = currentFiles.Values.ToList();

        // Disclosure counters are derived from the MERGED graph — the re-walked documents' fresh
        // disclosures plus every carried-over file's — never summed over this run's walk alone.
        // Summing per run is what reset every counter to zero on incremental runs before v0.14.0.
        // Class-scoped kinds count distinct classes (a partial class split across files is one).
        var stats = new AnalysisStats(
            projects.Count, analyzedCount, candidateDocuments - totalDocuments,
            UnresolvedEndpoints: CountDisclosures(graph, DisclosureKinds.UnresolvedEndpoint, distinctDetail: false),
            ConventionalControllers: CountDisclosures(graph, DisclosureKinds.ConventionalController, distinctDetail: true),
            RazorPagesNotModeled: CountDisclosures(graph, DisclosureKinds.RazorPageNotModeled, distinctDetail: true),
            RazorFilesDetected: razorFilesDetected,
            ControllerLikeClassesUnrecognized: CountDisclosures(graph, DisclosureKinds.ControllerLikeUnrecognized, distinctDetail: true),
            RouteConventionsRegistered: CountDisclosures(graph, DisclosureKinds.RouteConvention, distinctDetail: false),
            ProjectsNotRestored: CountDisclosures(graph, DisclosureKinds.ProjectNotRestored, distinctDetail: true),
            ControllersRouteAttributesUnresolved: CountDisclosures(graph, DisclosureKinds.RouteAttributesUnresolved, distinctDetail: true));
        var built = await ProjectSnapshot.ReadAsync(projects, cancellationToken).ConfigureAwait(false);
        return new AnalysisSnapshot(graph, files, stats) { Projects = built.Pack() };
    }

    /// <summary>Adds what was read from one document. The outcome does not depend on the order of the documents.</summary>
    internal static void Merge(CodeGraph graph, DocumentResult result, Func<string, string?> projectOfFile)
    {
        foreach (var pair in result.MappingPairs)
        {
            graph.AddMappingPair(pair);
        }

        foreach (var node in result.Nodes)
        {
            AddNode(graph, node, projectOfFile);
        }

        foreach (var edge in result.Edges)
        {
            graph.AddEdge(edge);
        }

        foreach (var call in result.ExternalCalls)
        {
            graph.AddExternalCall(call);
        }

        foreach (var registration in result.DiRegistrations)
        {
            graph.AddDiRegistration(registration);
        }

        foreach (var usage in result.AttributeUsages)
        {
            graph.AddAttributeUsage(usage);
        }

        foreach (var externalBase in result.ExternalBases)
        {
            graph.AddExternalBase(externalBase);
        }

        foreach (var disclosure in result.Disclosures)
        {
            graph.AddDisclosure(disclosure);
        }
    }

    /// <summary>
    /// Adds a node, or notes that two projects each declare it. Source generators write the same types
    /// into every project they run in; those share an FQN, hence a node, and its file can name only one
    /// of them. Which one is settled by path, not by which document finished first, so two runs over
    /// the same code store the same graph; the disclosure tells the project-level tools to leave it out.
    /// </summary>
    internal static void AddNode(CodeGraph graph, SymbolNode node, Func<string, string?> projectOfFile)
    {
        if (graph.AddNode(node)
            || node.FilePath is not { } file
            || !graph.TryGetNode(node.Id, out var existing)
            || existing.FilePath is not { } existingFile
            || string.Equals(file, existingFile, StringComparison.Ordinal))
        {
            return;
        }

        bool earlier = string.CompareOrdinal(file, existingFile) < 0;
        if (earlier)
        {
            graph.ReplaceNode(node);
        }

        // One project with the same route registered in two files: one node, nothing to tell the project-level tools.
        if (string.Equals(projectOfFile(file), projectOfFile(existingFile), StringComparison.Ordinal))
        {
            return;
        }

        // Owned by the losing file: it is that second declaration which makes the node shared.
        graph.AddDisclosure(new Disclosure(
            DisclosureKinds.DeclaredInSeveralProjects, node.Id, earlier ? existingFile : file, SpanStart: 0));
    }

    /// <summary>The project whose directory a file is in (the deepest one), memoized.</summary>
    internal static Func<string, string?> ProjectOfFile(IEnumerable<SymbolNode> projectNodes)
    {
        var directories = projectNodes
            .Where(static p => p.FilePath is not null)
            .Select(static p => (Directory: Path.GetDirectoryName(p.FilePath!) + Path.DirectorySeparatorChar, p.Fqn))
            .OrderByDescending(static p => p.Directory.Length)
            .ToList();
        var cache = new Dictionary<string, string?>(StringComparer.Ordinal);
        return file =>
        {
            if (!cache.TryGetValue(file, out string? project))
            {
                project = directories.FirstOrDefault(p => file.StartsWith(p.Directory, StringComparison.OrdinalIgnoreCase)).Fqn;
                cache.Add(file, project);
            }

            return project;
        };
    }

    private static List<Disclosure> DiagnoseRestore(IReadOnlyList<Project> projects)
    {
        var disclosures = new List<Disclosure>();
        foreach (var project in projects)
        {
            if (project.FilePath is { } path && ProjectRestoreCheck.Diagnose(project) is { } reason)
            {
                disclosures.Add(new Disclosure(
                    DisclosureKinds.ProjectNotRestored,
                    DisclosureKinds.ProjectNotRestoredDetail(project.Name, reason),
                    path,
                    SpanStart: 0));
            }
        }

        return disclosures;
    }

    private static bool SameRestoreState(CodeGraph previous, IReadOnlyCollection<Disclosure> current)
    {
        var before = previous.Disclosures.Where(static d => d.Kind == DisclosureKinds.ProjectNotRestored).ToHashSet();
        return before.SetEquals(current);
    }

    private static int CountDisclosures(CodeGraph graph, string kind, bool distinctDetail)
    {
        var matching = graph.Disclosures.Where(d => d.Kind == kind);
        return distinctDetail
            ? matching.Select(static d => d.Detail).Distinct(StringComparer.Ordinal).Count()
            : matching.Count();
    }

    /// <summary>
    /// Counts <c>.razor</c> files on disk under each analyzed project's directory (v0.12.2,
    /// foreign-patterns-trial finding #1). A file-system scan, not a Roslyn document query: the
    /// whole point is that these files are NOT walked as analyzer documents — MSBuildWorkspace's
    /// design-time build often fails to materialize the Razor source generator's output at all
    /// (confirmed on two independent Blazor codebases during the trial, one losing every `.razor`
    /// file, the other losing roughly half), so `project.Documents` cannot be trusted to reveal
    /// their existence. Excludes `bin`/`obj` (build output, not source).
    /// </summary>
    internal static int CountRazorFiles(IEnumerable<string> projects)
    {
        int count = 0;
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in projects)
        {
            if (Path.GetDirectoryName(path) is not { } directory)
            {
                continue;
            }

            if (!seenDirectories.Add(directory) || !Directory.Exists(directory))
            {
                continue;
            }

            count += Directory.EnumerateFiles(directory, "*.razor", SearchOption.AllDirectories)
                .Count(static file => !IsUnderBuildOutput(file));
        }

        return count;
    }

    private static bool IsUnderBuildOutput(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(static segment => segment is "bin" or "obj");

    /// <summary>
    /// Drops any edge whose source or target node id is absent from the merged graph. The
    /// incremental planner's baseline eviction (<see cref="IncrementalPlanner"/>) keeps an edge
    /// whenever its SOURCE file survives, regardless of whether its target's file is being
    /// re-walked — that's safe when the target symbol still exists (same content-hash id, just
    /// regenerated), but if the target symbol was genuinely deleted (not just moved or
    /// unchanged), the kept edge now points at a node id that no longer exists anywhere in this
    /// graph. This is the safety net for that case: run after merging, before
    /// <see cref="PruneOrphanNamespaces"/>.
    /// </summary>
    private static CodeGraph PruneDanglingEdges(CodeGraph graph)
    {
        var pruned = new CodeGraph();
        foreach (var node in graph.Nodes)
        {
            pruned.AddNode(node);
        }

        foreach (var edge in graph.Edges)
        {
            if (graph.ContainsNode(edge.SourceId) && graph.ContainsNode(edge.TargetId))
            {
                pruned.AddEdge(edge);
            }
        }

        pruned.CopyFactsFrom(graph);
        return pruned;
    }

    /// <summary>Namespaces that no longer contain anything (after incremental eviction) are dropped.</summary>
    private static CodeGraph PruneOrphanNamespaces(CodeGraph graph)
    {
        var dead = new HashSet<string>(StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var node in graph.Nodes)
            {
                if (node.Kind != NodeKind.Namespace || dead.Contains(node.Id))
                {
                    continue;
                }

                if (!graph.OutgoingEdges(node.Id, RelationshipKind.Contains).Any(e => !dead.Contains(e.TargetId)))
                {
                    dead.Add(node.Id);
                    changed = true;
                }
            }
        }

        if (dead.Count == 0)
        {
            return graph;
        }

        var pruned = new CodeGraph();
        foreach (var node in graph.Nodes)
        {
            if (!dead.Contains(node.Id))
            {
                pruned.AddNode(node);
            }
        }

        foreach (var edge in graph.Edges)
        {
            if (!dead.Contains(edge.SourceId) && !dead.Contains(edge.TargetId))
            {
                pruned.AddEdge(edge);
            }
        }

        pruned.CopyFactsFrom(graph);
        return pruned;
    }

    /// <summary>Translates MSBuild project-load progress into analysis progress (total unknown).</summary>
    private sealed class LoadProgressAdapter : IProgress<ProjectLoadProgress>
    {
        private readonly IProgress<AnalysisProgress> _inner;
        private int _loaded;

        public LoadProgressAdapter(IProgress<AnalysisProgress> inner) => _inner = inner;

        public void Report(ProjectLoadProgress value)
        {
            if (value.Operation == ProjectLoadOperation.Resolve)
            {
                _inner.Report(new AnalysisProgress("Loading", Interlocked.Increment(ref _loaded), 0));
            }
        }
    }
}
