using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Slnmap.Analysis;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Slnmap.Storage;

var dbOption = new Option<string>("--db", "-d")
{
    Description = "Path to the Slnmap SQLite database.",
    DefaultValueFactory = _ => "slnmap.db",
};
dbOption.Validators.Add(RejectEmptyPath);

var solutionArgument = new Argument<string>("solution")
{
    Description = "Path to the .sln or .csproj to analyze.",
};
solutionArgument.Validators.Add(RejectEmptyPath);

var verboseOption = new Option<bool>("--verbose", "-v")
{
    Description = "Print the full, grouped warning breakdown instead of a single summary line.",
};

var basePathOption = new Option<string>("--base-path")
{
    Description = "Prefix prepended to a frontend call site's own path before matching it against " +
        "endpoints (e.g. \"/api\", matching an axios baseURL that isn't visible in the call site " +
        "literal itself). Pass \"\" to disable — use when call sites already include the full path.",
    DefaultValueFactory = _ => CrossStackLinker.DefaultBasePathPrefix,
};

var proxyOption = new Option<string[]>("--proxy")
{
    Description = "A route the frontend serves itself and hands on to the backend, as \"<its route>=<the backend's>\": with " +
        "\"/bff=/api\" a call of /bff/orders is the endpoint /api/orders. Repeatable. 'slnmap check' uses the ones of the last 'slnmap link' unless given its own.",
};
proxyOption.Validators.Add(static result =>
{
    foreach (string wrong in result.Tokens.Select(static t => t.Value).Where(static v => ProxyRoute.TryParse(v) is null))
    {
        result.AddError($"--proxy needs a pair of routes such as \"/bff=/api\", not '{wrong}'." +
            (wrong.Contains(':', StringComparison.Ordinal) ? " Git Bash makes a file path of a leading slash: leave the slashes out there (\"bff=api\")." : string.Empty));
    }
});

var routePrefixOption = new Option<string?>("--route-prefix")
{
    Description = "A route prefix your app adds to every attribute-routed controller at startup in a way " +
        "static analysis can't see (e.g. an IApplicationModelConvention injecting \"api\"). Applied to " +
        "controller endpoints only and marked as user-supplied in tool output. Omit it to analyze routes as declared.",
};

var analyzeCommand = new Command("analyze", "Analyze a solution and build (or update) its code graph.")
{
    solutionArgument,
    dbOption,
    verboseOption,
    routePrefixOption,
};
analyzeCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string solution = Path.GetFullPath(parseResult.GetRequiredValue(solutionArgument));
    string db = parseResult.GetRequiredValue(dbOption);
    bool verbose = parseResult.GetValue(verboseOption);
    string? routePrefix = AnalysisOptions.NormalizeRoutePrefix(parseResult.GetValue(routePrefixOption));
    var status = new ConsoleStatusLine();

    // Warnings are collected, not printed as they arrive: on real solutions the raw MSBuild
    // diagnostics (NuGet audit advisories, repeated per project) drown out the results.
    var warnings = new WarningReport();
    var analyzer = new RoslynSolutionAnalyzer(warnings.Add, new AnalysisOptions(routePrefix));

    await using var store = new SqliteGraphStore(db);
    string currentVersion = CurrentVersion();

    // Before anything is read: a file written from here on may differ from what this graph describes.
    var readAt = DateTimeOffset.UtcNow;

    // An existing graph enables incremental re-analysis: only changed files and their
    // dependents are re-walked; everything else is carried over. A graph from a different
    // slnmap version is never reused as a baseline — analysis behavior can change release to
    // release (see issue #6), so a version change always forces a full rebuild.
    AnalysisSnapshot? previous = await LoadPreviousAsync(store, currentVersion, routePrefix, status, cancellationToken).ConfigureAwait(false);
    if (previous is not null)
    {
        status.WriteLine($"incremental: reusing {previous.Graph.NodeCount} nodes from {store.DatabasePath}");
    }

    // Meta keys this command does not own (frontend/linker producer state) must survive its own
    // rebuild — analyze rebuilds the graph from Roslyn output alone via a full-replace save, so
    // anything not explicitly carried forward here is silently lost, the same class of bug the
    // cross-stack-linker-investigation.md §Q3 prerequisite found in MergeIntoGraph's edge
    // carry-over. Read before this run's own save overwrites the meta table.
    var existingMeta = File.Exists(store.DatabasePath)
        ? await store.GetMetaAsync(cancellationToken).ConfigureAwait(false)
        : new Dictionary<string, string>(StringComparer.Ordinal);

    var stopwatch = Stopwatch.StartNew();
    AnalysisSnapshot snapshot;
    try
    {
        snapshot = await analyzer.AnalyzeAsync(solution, previous, status, cancellationToken).ConfigureAwait(false);
    }
    catch (SdkNotFoundException e)
    {
        // Expected, actionable failure — show the two-line message, not a stack trace.
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        // A clean, actionable message by default (no stack, no internal paths); the full exception
        // only under --verbose, so a user filing a bug report has something to attach.
        if (e is FileNotFoundException notFound)
        {
            // Wrong/relative path or a directory — the most common first-run mistake.
            Console.Error.WriteLine(Palette.Err.Error($"Solution or project file not found: {notFound.FileName ?? solution}"));
            Console.Error.WriteLine(Palette.Err.Label("Check the path and try again (relative paths resolve against the current directory)."));
        }
        else
        {
            Console.Error.WriteLine(Palette.Err.Error($"Could not analyze '{solution}': {e.Message}"));
            Console.Error.WriteLine(Palette.Err.Label("If the path looks correct, run 'slnmap doctor'; otherwise check the file is a valid .sln/.csproj."));
        }

        if (verbose)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(e.ToString());
        }

        return 1;
    }
    finally
    {
        status.Finish();
    }

    var meta = await BuildMetaAsync(existingMeta, readAt, solution, snapshot.Stats, currentVersion, routePrefix, cancellationToken).ConfigureAwait(false);
    await store.SaveAsync(snapshot.Graph, snapshot.Files, meta, cancellationToken).ConfigureAwait(false);
    await store.SaveProjectsAsync(snapshot.Projects!, cancellationToken).ConfigureAwait(false);
    stopwatch.Stop();

    // Summarize warnings to stderr, before the results block. Under --verbose, first print the
    // grouped, deduplicated breakdown; otherwise a single counts-first line pointing at --verbose.
    if (warnings.HasWarnings)
    {
        if (verbose)
        {
            foreach (var line in warnings.RenderVerbose())
            {
                status.WriteLine(Palette.Err.Warn(line));
            }
        }

        status.WriteLine(Palette.Err.Warn(warnings.SummaryLine(includeVerboseHint: !verbose)));
    }

    // Styling only — identical information to before. Labels dim, counts bright white; the warnings
    // count is green when zero and yellow otherwise; elapsed time is green as a completion cue.
    var pal = Palette.Out;
    var stats = snapshot.Stats;
    var graph = snapshot.Graph;
    string warningsValue = warnings.Count == 0
        ? pal.Success("0")
        : pal.Warn(warnings.Count.ToString(CultureInfo.InvariantCulture));
    string notRestoredNote = stats.ProjectsNotRestored > 0
        ? pal.Label(", ") + pal.Warn(stats.ProjectsNotRestored.ToString(CultureInfo.InvariantCulture)) + pal.Label(" analyzed with missing dependencies (restore needed?) - their results are incomplete; run 'dotnet restore' and re-analyze (see warnings)")
        : string.Empty;
    Console.WriteLine(pal.Label("Projects:  ") + pal.Number(stats.ProjectCount.ToString(CultureInfo.InvariantCulture)) + notRestoredNote);
    string razorFilesNote = stats.RazorFilesDetected > 0
        ? pal.Label(", ") + pal.Warn(stats.RazorFilesDetected.ToString(CultureInfo.InvariantCulture)) + pal.Label(" .razor file(s) detected — Blazor markup is not analyzed (github.com/EMahmoudNabil/slnmap issue #30)")
        : string.Empty;
    Console.WriteLine(pal.Label("Documents: ") + pal.Number(stats.DocumentsAnalyzed.ToString(CultureInfo.InvariantCulture)) + pal.Label(" analyzed, ") + pal.Number(stats.DocumentsSkipped.ToString(CultureInfo.InvariantCulture)) + pal.Label(" skipped") + razorFilesNote);
    Console.WriteLine(pal.Label("Graph:     ") + pal.Number(graph.NodeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" nodes, ") + pal.Number(graph.EdgeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" edges"));
    int endpointCount = graph.Nodes.Count(static n => n.Kind == NodeKind.Endpoint);
    if (endpointCount > 0 || stats.UnresolvedEndpoints > 0 || stats.ConventionalControllers > 0 || stats.RazorPagesNotModeled > 0 || stats.ControllerLikeClassesUnrecognized > 0 || stats.RouteConventionsRegistered > 0 || stats.ControllersRouteAttributesUnresolved > 0)
    {
        string unresolvedValue = stats.UnresolvedEndpoints == 0
            ? pal.Success("0")
            : pal.Warn(stats.UnresolvedEndpoints.ToString(CultureInfo.InvariantCulture));
        string conventionalNote = stats.ConventionalControllers > 0
            ? pal.Label(", ") + pal.Warn(stats.ConventionalControllers.ToString(CultureInfo.InvariantCulture)) + pal.Label(" conventionally-routed controller(s) not modeled")
            : string.Empty;
        string razorPagesNote = stats.RazorPagesNotModeled > 0
            ? pal.Label(", ") + pal.Warn(stats.RazorPagesNotModeled.ToString(CultureInfo.InvariantCulture)) + pal.Label(" Razor Page(s) not modeled")
            : string.Empty;
        string controllerLikeNote = stats.ControllerLikeClassesUnrecognized > 0
            ? pal.Label(", ") + pal.Warn(stats.ControllerLikeClassesUnrecognized.ToString(CultureInfo.InvariantCulture)) + pal.Label(" controller-like class(es) not recognized (see warnings)")
            : string.Empty;
        string unresolvedAttributesNote = stats.ControllersRouteAttributesUnresolved > 0
            ? pal.Label(", ") + pal.Warn(stats.ControllersRouteAttributesUnresolved.ToString(CultureInfo.InvariantCulture)) + pal.Label(" controller(s) with unresolved route attributes (see warnings)")
            : string.Empty;
        string conventionsNote = stats.RouteConventionsRegistered > 0
            ? pal.Label(", ") + pal.Warn(stats.RouteConventionsRegistered.ToString(CultureInfo.InvariantCulture)) + pal.Label(" route convention(s) registered - served routes may differ (see warnings)")
            : string.Empty;
        Console.WriteLine(pal.Label("Endpoints: ") + pal.Number(endpointCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" mapped, ") + unresolvedValue + pal.Label(" unresolved" + (stats.UnresolvedEndpoints > 0 ? " (see warnings; run --verbose for locations)" : "")) + conventionalNote + unresolvedAttributesNote + razorPagesNote + controllerLikeNote + conventionsNote);
        int prefixed = snapshot.Graph.Disclosures.Count(static d => d.Kind == DisclosureKinds.RoutePrefixApplied);
        if (prefixed > 0)
        {
            Console.WriteLine(pal.Label("           ") + pal.Number(prefixed.ToString(CultureInfo.InvariantCulture)) + pal.Label(" controller endpoint(s) include the --route-prefix you supplied"));
        }
    }
    Console.WriteLine(pal.Label("Files:     ") + pal.Number(snapshot.Files.Count.ToString(CultureInfo.InvariantCulture)) + pal.Label(" hashed"));
    Console.WriteLine(pal.Label("Warnings:  ") + warningsValue);
    Console.WriteLine(pal.Label("Elapsed:   ") + pal.Success($"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s"));

    // How much free RAM a full analysis of this solution needs: the process's peak working set.
    var (peakMemory, currentMemory) = ProcessMemory();
    if (CliFormat.PeakMemory(peakMemory, currentMemory) is { } memory)
    {
        Console.WriteLine(pal.Label("Memory:    ") + pal.Number(memory));
    }

    Console.WriteLine(pal.Label("Saved:     ") + pal.Label(store.DatabasePath));
    if (BuildLinkerStalenessNote(existingMeta) is { } linkerNote)
    {
        Console.WriteLine(pal.Label(linkerNote));
    }

    return 0;
});

var frontendRootArgument = new Argument<string>("frontend-root")
{
    Description = "Path to the frontend project's root directory.",
};
frontendRootArgument.Validators.Add(RejectEmptyPath);

var tsconfigOption = new Option<string?>("--tsconfig")
{
    Description = "Path to the tsconfig.json to use (defaults to <frontend-root>/tsconfig.json).",
};

var excludeOption = new Option<string[]>("--exclude")
{
    Description = "A glob, relative to <frontend-root>, of files to leave out of the walk (e.g. \"**/__tests__/**\" " +
        "or \"e2e\"); their call sites stay out of the graph. Repeatable. Quote it so your shell doesn't expand it.",
};

var excludeTestsOption = new Option<bool>("--exclude-tests")
{
    Description = "Leave common test code out of the walk: " + string.Join(", ", TsArtifactFacts.TestFileGlobs) +
        ". Off by default — test code that calls the API is a real consumer of an endpoint.",
};

var noStructureOption = new Option<bool>("--no-structure")
{
    Description = "Skip the React/TypeScript structure (module imports, hook usage, component renders) and add only HTTP call sites. " +
        "Structure already in the graph is left as it is.",
};

// A limit is there for a process that hangs. How long an extraction takes depends on the machine as much as on the project:
// the same frontend took one minute on an idle machine and more than five on a busy one.
var timeoutOption = new Option<double>("--timeout")
{
    HelpName = "minutes",
    Description = "Minutes the extractor may take before it is stopped. Give a busy or slow machine more.",
    DefaultValueFactory = _ => 15,
    CustomParser = static result =>
    {
        string given = result.Tokens is [var token] ? token.Value : string.Empty;
        if (double.TryParse(given, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes) && minutes is > 0 and <= 1440)
        {
            return minutes;
        }

        result.AddError($"--timeout needs a number of minutes above 0 and up to 1440, not '{given}'.");
        return default;
    },
};

var analyzeTsCommand = new Command(
    "analyze-ts",
    "Analyze a frontend project (via slnmap-ts) — HTTP call sites, plus the module import, hook and component-render structure — and merge it into the code graph.")
{
    frontendRootArgument,
    tsconfigOption,
    excludeOption,
    excludeTestsOption,
    noStructureOption,
    timeoutOption,
    dbOption,
    verboseOption,
};
analyzeTsCommand.SetAction(async (parseResult, cancellationToken) =>
{
    // Elapsed covers the whole command — the extraction (often most of it) and the storage — as
    // link's does.
    var stopwatch = Stopwatch.StartNew();
    var readAt = DateTimeOffset.UtcNow;
    string frontendRoot = Path.GetFullPath(parseResult.GetRequiredValue(frontendRootArgument));
    string db = parseResult.GetRequiredValue(dbOption);
    bool verbose = parseResult.GetValue(verboseOption);
    string tsconfig = Path.GetFullPath(
        parseResult.GetValue(tsconfigOption) ?? Path.Combine(frontendRoot, "tsconfig.json"));
    bool excludeTests = parseResult.GetValue(excludeTestsOption);
    bool noStructure = parseResult.GetValue(noStructureOption);
    double minutes = parseResult.GetValue(timeoutOption);
    var userExcludeGlobs = TsArtifactFacts.ExcludeGlobs(parseResult.GetValue(excludeOption), excludeTests: false);
    var excludeGlobs = TsArtifactFacts.ExcludeGlobs(userExcludeGlobs, excludeTests);

    // Step 1: validate the root + tsconfig presence — corrective, no stack traces
    // (ts-extractor-investigation.md §Q1.1 step 1; CliErrorHandlingTests.cs conventions).
    if (!Directory.Exists(frontendRoot))
    {
        Console.Error.WriteLine(Palette.Err.Error($"Frontend root not found: {frontendRoot}"));
        Console.Error.WriteLine(Palette.Err.Label("Check the path and try again."));
        return 1;
    }

    if (!File.Exists(tsconfig))
    {
        // Two distinct audiences (field trial, reports/analyze-ts-field-trial.md §4.4): a
        // project whose tsconfig just isn't where expected (the first line), and a genuinely
        // tsconfig-less plain-JavaScript project (a real, not-hypothetical case — the second
        // line), which the first line alone left with no path forward. slnmap-ts itself handles
        // allowJs projects fully once a tsconfig exists (verified against a real plain-JS
        // codebase in the field trial) — the gap was purely this message never saying so.
        Console.Error.WriteLine(Palette.Err.Error($"tsconfig not found: {tsconfig}"));
        Console.Error.WriteLine(Palette.Err.Label("Pass --tsconfig to point at the frontend project's tsconfig.json."));
        Console.Error.WriteLine(Palette.Err.Label("If this is a plain JavaScript project, create a minimal tsconfig.json with \"allowJs\": true to enable analysis."));
        return 1;
    }

    // Step 2: Node presence — a hard failure, not a silent skip, because the user explicitly
    // asked for this verb (§Q1.1 step 2). Exact wording from the investigation.
    if (!await IsNodeAvailableAsync(cancellationToken).ConfigureAwait(false))
    {
        Console.Error.WriteLine(Palette.Err.Error("Node.js not found."));
        Console.Error.WriteLine(Palette.Err.Label(
            "Frontend analysis requires Node 18+ — install it from https://nodejs.org, or run without `analyze-ts` to skip frontend coverage."));
        return 1;
    }

    string tempArtifact = Path.Combine(Path.GetTempPath(), $"slnmap-ts-artifact-{Guid.NewGuid():N}.json");
    try
    {
        // Step 3: extraction. Absolute paths throughout (§7.4's lesson — never rely on a shared
        // CWD between this process and the spawned one).
        var (exitCode, stdout, stderr, stopped) = await RunSlnmapTsExtractAsync(
            frontendRoot, tsconfig, tempArtifact, excludeGlobs, noStructure, TimeSpan.FromMinutes(minutes), cancellationToken).ConfigureAwait(false);
        if (stopped)
        {
            Console.Error.WriteLine(Palette.Err.Error($"slnmap-ts was stopped: no result after {minutes.ToString(CultureInfo.InvariantCulture)} minutes."));
            Console.Error.WriteLine(Palette.Err.Label(
                "On a busy machine it needs more time: pass --timeout <minutes>. --exclude-tests and --no-structure make it shorter. The database is as it was."));
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                Console.Error.WriteLine(Palette.Err.Label("What it had written until then:"));
                Console.Error.WriteLine(stderr);
            }

            return 1;
        }

        if (exitCode != 0)
        {
            Console.Error.WriteLine(Palette.Err.Error("slnmap-ts extraction failed."));
            Console.Error.WriteLine(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            if (excludeGlobs.Count > 0 && $"{stderr}\n{stdout}".Contains("unknown option '--exclude'", StringComparison.Ordinal))
            {
                // Only reachable when the user asked for exclusion: with no globs, no --exclude is
                // ever passed, so an older extractor keeps working unchanged.
                Console.Error.WriteLine(Palette.Err.Label(
                    "This slnmap-ts predates --exclude. Update it — a slnmap-ts on PATH is used first, otherwise npx runs the pinned " +
                    $"slnmap-ts@{PinnedSlnmapTsVersion()} — or run analyze-ts without --exclude/--exclude-tests."));
            }

            if (verbose)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"stdout:\n{stdout}\nstderr:\n{stderr}");
            }

            return 1;
        }

        if (!File.Exists(tempArtifact))
        {
            Console.Error.WriteLine(Palette.Err.Error("slnmap-ts reported success but produced no output artifact."));
            return 1;
        }

        // Step 4: validate the artifact — schemaVersion, producer, shape. A malformed artifact
        // is a clean error; never a partial ingest (TsArtifactFacts.Parse validates every call
        // site before returning).
        string json = await File.ReadAllTextAsync(tempArtifact, cancellationToken).ConfigureAwait(false);
        TsArtifact artifact;
        try
        {
            artifact = TsArtifactFacts.Parse(json);
        }
        catch (TsArtifactException e)
        {
            Console.Error.WriteLine(Palette.Err.Error(e.Message));
            return 1;
        }

        // Step 5: ingest — kind-scoped prune-and-replace (§Q1.2), applied in place: only the
        // frontend nodes, the edges of the ones that disappear, and this verb's meta keys are
        // written, in one transaction. The rest of the graph is neither loaded nor rewritten
        // (TsArtifactFacts.MergeIntoGraph is the in-memory statement of the same rule).
        await using var store = new SqliteGraphStore(db);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var existingMeta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (OlderSchemaMessage(existingMeta, "analyze-ts") is { } olderSchema)
        {
            Console.Error.WriteLine(Palette.Err.Error(olderSchema));
            return 1;
        }

        var newNodes = TsArtifactFacts.BuildNodes(artifact, frontendRoot);
        string? orderingNote = BuildOrderingNote(existingMeta);

        var metaUpdates = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKeys.FrontendSourcesReadAt] = readAt.ToString("O", CultureInfo.InvariantCulture),
            [MetaKeys.FrontendLastAnalyzed] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            [MetaKeys.FrontendUnresolvedCallSites] = (artifact.Stats?.UnresolvedCount ?? 0).ToString(CultureInfo.InvariantCulture),
        };

        // The frontend's own repository state — it may be a different repository than the
        // solution's. Recorded best-effort, exactly like analyze's.
        await GraphProvenance.RecordAsync(metaUpdates, ProvenanceSide.Frontend, new GitCommandReader(), frontendRoot, cancellationToken)
            .ConfigureAwait(false);

        // Each run states its own exclusions: a run without --exclude clears the last run's, so
        // the frontend listings never claim files were left out of a graph that has them all.
        if (excludeGlobs.Count > 0)
        {
            metaUpdates[MetaKeys.FrontendExcludePatterns] = string.Join('\n', excludeGlobs);
            if (artifact.Exclusions is { } reported)
            {
                metaUpdates[MetaKeys.FrontendExcludedFiles] = reported.ExcludedFileCount.ToString(CultureInfo.InvariantCulture);
            }
        }

        // The meta is updated in place, not rebuilt, so a key this verb owns but has no value for
        // this run — no git here, nothing excluded — is removed explicitly: an earlier run's commit
        // or exclusions must not outlive it.
        var metaRemovals = GraphProvenance.KeysOf(ProvenanceSide.Frontend)
            .Append(MetaKeys.FrontendExcludePatterns)
            .Append(MetaKeys.FrontendExcludedFiles)
            .Where(key => !metaUpdates.ContainsKey(key))
            .ToList();

        // An artifact without a structure section (--no-structure, or an older extractor) replaces
        // the call-site kinds only; whatever structure the graph holds stays as it was.
        if (artifact.Structure is not null)
        {
            metaUpdates[MetaKeys.FrontendStructureUnresolved] = artifact.Structure.Unresolved!.Count.ToString(CultureInfo.InvariantCulture);
        }

        await store.ReplaceNodesAsync(TsArtifactFacts.NodeKindsFor(artifact), newNodes, metaUpdates, metaRemovals, cancellationToken).ConfigureAwait(false);
        var structureEdges = TsArtifactFacts.BuildStructureEdges(artifact, frontendRoot);
        if (artifact.Structure is not null)
        {
            foreach (var (edgeKind, edgeList) in structureEdges)
            {
                await store.ReplaceEdgesAsync(edgeKind, edgeList, new Dictionary<string, string>(StringComparer.Ordinal), cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        // What each file was, so that an answer can say which ones changed since. One written while the
        // extractor ran is left out: which of the two texts it read is not known.
        await store.ReplaceFrontendFilesAsync(
            [.. newNodes.Select(static n => n.FilePath).OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(path => File.GetLastWriteTimeUtc(path) <= readAt.UtcDateTime)
                .AsParallel().Select(Slnmap.Core.Freshness.SourceFile.Read).OfType<FileRecord>()],
            cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();

        // Step 6: summary, in the existing style.
        var pal = Palette.Out;
        int resolved = artifact.Stats?.ResolvedCount ?? 0;
        int unresolved = artifact.Stats?.UnresolvedCount ?? 0;
        double coverage = artifact.Stats?.CoveragePercent ?? 0;
        Console.WriteLine(
            pal.Label("Frontend:  ")
            + pal.Number(resolved.ToString(CultureInfo.InvariantCulture))
            + pal.Label(" call sites resolved, ")
            + pal.Number(unresolved.ToString(CultureInfo.InvariantCulture))
            + pal.Label($" unresolved ({coverage.ToString("0.#", CultureInfo.InvariantCulture)}% coverage)"));

        if (verbose && artifact.Stats?.ByCategory is { Count: > 0 } byCategory)
        {
            foreach (var (category, count) in byCategory.OrderByDescending(pair => pair.Value))
            {
                Console.WriteLine(pal.Label($"    {category}: ") + pal.Number(count.ToString(CultureInfo.InvariantCulture)));
            }
        }

        if (artifact.Structure is { } structure)
        {
            int Count(RelationshipKind kind) => structureEdges[kind].Count;
            Console.WriteLine(
                pal.Label("Structure: ")
                + pal.Number(structure.Modules!.Count.ToString(CultureInfo.InvariantCulture))
                + pal.Label(" modules, ")
                + pal.Number(structure.Symbols!.Count(s => s.Kind == "component").ToString(CultureInfo.InvariantCulture))
                + pal.Label(" components, ")
                + pal.Number(structure.Symbols!.Count(s => s.Kind == "hook").ToString(CultureInfo.InvariantCulture))
                + pal.Label(" hooks; ")
                + pal.Number((Count(RelationshipKind.Imports) + Count(RelationshipKind.ReExports)).ToString(CultureInfo.InvariantCulture))
                + pal.Label(" import, ")
                + pal.Number(Count(RelationshipKind.Renders).ToString(CultureInfo.InvariantCulture))
                + pal.Label(" render, ")
                + pal.Number(Count(RelationshipKind.UsesHook).ToString(CultureInfo.InvariantCulture))
                + pal.Label(" hook-use edges, ")
                + pal.Number(structure.Unresolved!.Count.ToString(CultureInfo.InvariantCulture))
                + pal.Label(" unresolved"));
            if (structure.Declarations is { } declarations)
            {
                Console.WriteLine(
                    pal.Label("           ")
                    + string.Join(pal.Label(", "), declarations.GroupBy(d => d.Kind!).OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => pal.Number(g.Count().ToString(CultureInfo.InvariantCulture)) + pal.Label($" {g.Key}s")))
                    + pal.Label("; ")
                    + pal.Number((Count(RelationshipKind.Uses) + Count(RelationshipKind.UsesMember)).ToString(CultureInfo.InvariantCulture))
                    + pal.Label(" use edges"));
            }

            if (verbose)
            {
                foreach (var (category, count) in structure.Unresolved!.GroupBy(u => u.Category!).Select(g => (g.Key, g.Count())).OrderByDescending(p => p.Item2))
                {
                    Console.WriteLine(pal.Label($"    {category}: ") + pal.Number(count.ToString(CultureInfo.InvariantCulture)));
                }
            }
        }

        if (excludeGlobs.Count > 0)
        {
            string source = (excludeTests, userExcludeGlobs.Count) switch
            {
                (true, 0) => "--exclude-tests",
                (true, int n) => $"--exclude-tests + {n} --exclude glob(s)",
                (false, int n) => $"{n} --exclude glob(s)",
            };
            Console.WriteLine(artifact.Exclusions is { } exclusions
                ? pal.Label("Excluded:  ")
                    + pal.Number(exclusions.ExcludedFileCount.ToString(CultureInfo.InvariantCulture))
                    + pal.Label($" file(s) not walked ({source})")
                : pal.Label($"Excluded:  unknown — this slnmap-ts did not report how many files {source} matched"));

            if (verbose)
            {
                foreach (string glob in excludeGlobs)
                {
                    Console.WriteLine(pal.Label($"    {glob}"));
                }
            }

            // A user glob that matched nothing is usually a typo or a path relative to the wrong
            // root; say so. The built-in --exclude-tests globs are not reported — most projects
            // use only one or two of those conventions.
            foreach (string unmatched in artifact.Exclusions?.UnmatchedPatterns ?? [])
            {
                if (userExcludeGlobs.Contains(unmatched, StringComparer.Ordinal))
                {
                    Console.WriteLine(pal.Label($"Note: --exclude '{unmatched}' matched no files under {frontendRoot}."));
                }
            }
        }

        if (orderingNote is not null)
        {
            Console.WriteLine(pal.Label(orderingNote));
        }

        if (BuildLinkerStalenessNote(existingMeta) is { } linkerNote)
        {
            Console.WriteLine(pal.Label(linkerNote));
        }

        Console.WriteLine(pal.Label("Elapsed:   ") + pal.Success($"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s"));
        Console.WriteLine(pal.Label("Saved:     ") + pal.Label(store.DatabasePath));
        return 0;
    }
    finally
    {
        if (File.Exists(tempArtifact))
        {
            try
            {
                File.Delete(tempArtifact);
            }
            catch (IOException)
            {
                // Best-effort cleanup of a temp file.
            }
        }
    }
});

var linkCommand = new Command(
    "link",
    "Compute cross-stack edges between frontend HTTP call sites and their C# endpoints (cross-stack-linker-investigation.md).")
{
    dbOption,
    verboseOption,
    basePathOption,
    proxyOption,
};
linkCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    bool verbose = parseResult.GetValue(verboseOption);
    string basePath = parseResult.GetRequiredValue(basePathOption);
    var proxies = ProxiesOf(parseResult.GetValue(proxyOption));

    await using var store = new SqliteGraphStore(db);
    if (!File.Exists(store.DatabasePath))
    {
        Console.Error.WriteLine(Palette.Err.Error($"No graph at {store.DatabasePath}."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze <solution>' first."));
        return 1;
    }

    // Elapsed covers the whole command — reading the graph and writing the edges included, not
    // just the in-memory linking (which is the smallest part on a large graph).
    var stopwatch = Stopwatch.StartNew();
    await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
    var existingMeta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
    if (OlderSchemaMessage(existingMeta, "link") is { } olderSchema)
    {
        Console.Error.WriteLine(Palette.Err.Error(olderSchema));
        return 1;
    }

    // The linker needs only the Endpoint and FrontendCallSite nodes and two disclosure kinds — the
    // same minimal read the live MCP tools make (ComputeLiveLinkResultsAsync), not the whole graph.
    var endpoints = await store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false);
    if (endpoints.Count == 0)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph has no Endpoint nodes."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze <solution>' first."));
        return 1;
    }

    var callSites = await store.GetNodesByKindAsync(NodeKind.FrontendCallSite, cancellationToken).ConfigureAwait(false);
    if (callSites.Count == 0)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph has no FrontendCallSite nodes."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze-ts <frontend-root>' first."));
        return 1;
    }

    var results = await RelinkAsync(store, endpoints, callSites, basePath, proxies, cancellationToken).ConfigureAwait(false);
    stopwatch.Stop();

    var byOutcome = results.ToLookup(r => r.Outcome);
    int unique = byOutcome[CallSiteLinkOutcome.Unique].Count();
    int precedence = byOutcome[CallSiteLinkOutcome.PrecedenceResolved].Count();
    int setEdge = byOutcome[CallSiteLinkOutcome.SetEdge].Count();
    int noMatch = byOutcome[CallSiteLinkOutcome.NoSkeletonMatch].Count();
    int verbMismatch = byOutcome[CallSiteLinkOutcome.VerbMismatch].Count();
    int unknownVerb = byOutcome[CallSiteLinkOutcome.UnknownVerb].Count();
    int ambiguousHost = byOutcome[CallSiteLinkOutcome.AmbiguousHost].Count();
    int linked = unique + precedence + setEdge;
    int disclosed = noMatch + verbMismatch + unknownVerb + ambiguousHost;
    int prefixAmbiguous = byOutcome[CallSiteLinkOutcome.SetEdge].Count(static r => r.AmbiguityReason is not null);
    // v0.13.0: call sites resolved to an absolute URL (Host set regardless of link outcome — the
    // "carry its host visibly" disclosure, CallSiteLinkResult.Host's own doc comment).
    int withHost = results.Count(static r => r.Host is not null);
    // v0.13.1: linked only via the base-path-stripped fallback candidate — an INFERRED link, never
    // rendered like a literal match (CallSiteLinkResult.ViaPrefixStripped's own doc comment).
    int viaPrefixStripped = results.Count(static r => r.ViaPrefixStripped);
    // v0.14.0: linked only via the token-transformer-tolerant fallback — also inferred.
    int viaTokenTolerance = results.Count(static r => r.ViaTokenTransformerTolerance);
    // v0.15.0: linked by the remainder after an unresolved leading hole — also inferred.
    int viaDynamicBase = results.Count(static r => r.ViaDynamicBase);
    int viaProxy = results.Count(static r => r.ViaProxy is not null && r.Endpoints.Count > 0);

    var pal = Palette.Out;
    string prefixAmbiguousSuffix = prefixAmbiguous > 0
        ? pal.Label(", ") + pal.Warn(prefixAmbiguous.ToString(CultureInfo.InvariantCulture)) + pal.Label(" prefix-ambiguous")
        : string.Empty;
    string viaPrefixStrippedSuffix = viaPrefixStripped > 0
        ? pal.Label(", ") + pal.Warn(viaPrefixStripped.ToString(CultureInfo.InvariantCulture)) + pal.Label(" via prefix-stripped path")
        : string.Empty;
    viaPrefixStrippedSuffix += viaTokenTolerance > 0
        ? pal.Label(", ") + pal.Warn(viaTokenTolerance.ToString(CultureInfo.InvariantCulture)) + pal.Label(" via token-transformer-tolerant match")
        : string.Empty;
    viaPrefixStrippedSuffix += viaDynamicBase > 0
        ? pal.Label(", ") + pal.Warn(viaDynamicBase.ToString(CultureInfo.InvariantCulture)) + pal.Label(" via dynamic-base path")
        : string.Empty;
    viaPrefixStrippedSuffix += viaProxy > 0
        ? pal.Label(", ") + pal.Warn(viaProxy.ToString(CultureInfo.InvariantCulture)) + pal.Label(" via proxy route")
        : string.Empty;
    Console.WriteLine(
        pal.Label("Linked:    ")
        + pal.Number(linked.ToString(CultureInfo.InvariantCulture))
        + pal.Label($"/{results.Count.ToString(CultureInfo.InvariantCulture)} call sites (")
        + pal.Number(unique.ToString(CultureInfo.InvariantCulture)) + pal.Label(" unique, ")
        + pal.Number(precedence.ToString(CultureInfo.InvariantCulture)) + pal.Label(" via precedence, ")
        + pal.Number(setEdge.ToString(CultureInfo.InvariantCulture)) + pal.Label(" set-edge")
        + prefixAmbiguousSuffix + viaPrefixStrippedSuffix + pal.Label(")"));
    string unknownVerbSuffix = unknownVerb > 0
        ? pal.Label(", ") + pal.Number(unknownVerb.ToString(CultureInfo.InvariantCulture)) + pal.Label(" unknown verb")
        : string.Empty;
    string ambiguousHostSuffix = ambiguousHost > 0
        ? pal.Label(", ") + pal.Warn(ambiguousHost.ToString(CultureInfo.InvariantCulture)) + pal.Label(" ambiguous host")
        : string.Empty;
    Console.WriteLine(
        pal.Label("Disclosed: ")
        + (disclosed == 0 ? pal.Success("0") : pal.Warn(disclosed.ToString(CultureInfo.InvariantCulture)))
        + pal.Label(" (")
        + pal.Number(noMatch.ToString(CultureInfo.InvariantCulture)) + pal.Label(" no match, ")
        + pal.Number(verbMismatch.ToString(CultureInfo.InvariantCulture)) + pal.Label(" verb mismatch")
        + unknownVerbSuffix + ambiguousHostSuffix + pal.Label(")"));
    int served = byOutcome[CallSiteLinkOutcome.ServedByFrontend].Count();
    if (served > 0)
    {
        Console.WriteLine(
            pal.Label("Frontend:  ") + pal.Number(served.ToString(CultureInfo.InvariantCulture))
            + pal.Label(" call site(s) answered by the frontend itself (a route.ts or a file in public/)"));
    }

    if (withHost > 0)
    {
        Console.WriteLine(
            pal.Label("Hosts:     ")
            + pal.Number(withHost.ToString(CultureInfo.InvariantCulture))
            + pal.Label(" call site(s) resolved to an absolute URL — matched by path only; run with --verbose or 'list_frontend_callsites' to see each host"));
    }

    if (verbose)
    {
        foreach (var result in results
            .Where(static r => r.Outcome is CallSiteLinkOutcome.NoSkeletonMatch or CallSiteLinkOutcome.VerbMismatch or CallSiteLinkOutcome.UnknownVerb
                || r.AmbiguityReason is not null || r.Host is not null)
            .OrderBy(static r => r.CallSite.Fqn, StringComparer.Ordinal))
        {
            string callSiteVerb = result.CallSite.Fqn[..result.CallSite.Fqn.IndexOf(' ', StringComparison.Ordinal)];
            string conflictNote = result.ConflictingVerbEndpoints.Count > 0
                ? $" — no {callSiteVerb} registered; " + string.Join(", ", result.ConflictingVerbEndpoints.Select(static e => e.Fqn)) + " exists"
                : string.Empty;
            string ambiguityNote = result.AmbiguityReason is { } reason ? $" — {reason}" : string.Empty;
            string hostNote = result.Host is { } host ? $" [host: {host}]" : string.Empty;
            Console.WriteLine(pal.Label($"  {result.CallSite.Fqn} — {result.Outcome}{conflictNote}{ambiguityNote}{result.InferredMarker}{hostNote}"));
        }
    }

    Console.WriteLine(pal.Label("Elapsed:   ") + pal.Success($"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s"));
    Console.WriteLine(pal.Label("Saved:     ") + pal.Label(store.DatabasePath));
    return 0;
});

var updateCommand = new Command("update", "Bring the graph up to the C# files as they are now, in seconds: reads the changed files and what depends on them. Exit code 2: only 'slnmap analyze' can.")
{
    dbOption,
};
updateCommand.SetAction(async (parseResult, cancellationToken) =>
{
    await using var store = new SqliteGraphStore(parseResult.GetRequiredValue(dbOption));
    if (!File.Exists(store.DatabasePath))
    {
        Console.Error.WriteLine(Palette.Err.Error($"No graph at {store.DatabasePath}."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze <solution>' first."));
        return 1;
    }

    int NeedsAnalysis(string reason, string? solution)
    {
        Console.Error.WriteLine(Palette.Err.Warn($"Not updated: {reason}."));
        Console.Error.WriteLine(Palette.Err.Label($"Run 'slnmap analyze {solution ?? "<solution>"}'."));
        return 2;
    }

    // Every server of an agent's session can start one for the same edit; one is enough.
    using var turn = OnlyOneAtATime(store.DatabasePath + ".updating");
    if (turn is null)
    {
        Console.WriteLine(Palette.Out.Label("Another update of this graph is running."));
        return 0;
    }

    var stopwatch = Stopwatch.StartNew();
    await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
    for (int attempt = 0; ; attempt++)
    {
        var existing = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        string? solution = existing.GetValueOrDefault(MetaKeys.SolutionPath);
        if (OlderSchemaMessage(existing, "update") is not null || existing.GetValueOrDefault(MetaKeys.ToolVersion) != CurrentVersion() || solution is null)
        {
            return NeedsAnalysis("another version of slnmap built the graph", solution);
        }

        string? routePrefix = existing.GetValueOrDefault(MetaKeys.RoutePrefix);
        var readAt = DateTimeOffset.UtcNow;
        var update = await Slnmap.Analysis.GraphUpdater.ComputeAsync(store, new AnalysisOptions(routePrefix), cancellationToken).ConfigureAwait(false);
        if (update.NeedsAnalysis is { } reason)
        {
            return NeedsAnalysis(reason, solution);
        }

        if (update.Patch is null && !update.TryAgain)
        {
            Console.WriteLine(Palette.Out.Label("No C# file changed since the graph was built."));
            return 0;
        }

        if (!update.TryAgain)
        {
            var meta = (Dictionary<string, string>)await BuildMetaAsync(existing, readAt, solution, update.Stats!, CurrentVersion(), routePrefix, cancellationToken).ConfigureAwait(false);

            // The frontend's calls are linked to the endpoints as they were; without a change there, they still are.
            bool linked = existing.TryGetValue(MetaKeys.LinkerLastRun, out string? linkedAt)
                && string.CompareOrdinal(linkedAt, existing.GetValueOrDefault(MetaKeys.LastAnalyzed)) >= 0;
            if (linked && !update.EndpointsChanged)
            {
                meta[MetaKeys.LinkerLastRun] = meta[MetaKeys.LastAnalyzed];
            }

            if (await store.ApplyAsync(update.Patch! with { Meta = meta }, cancellationToken).ConfigureAwait(false))
            {
                if (linked && update.EndpointsChanged)
                {
                    await RelinkAsync(
                        store,
                        await store.GetNodesByKindAsync(NodeKind.Endpoint, cancellationToken).ConfigureAwait(false),
                        await store.GetNodesByKindAsync(NodeKind.FrontendCallSite, cancellationToken).ConfigureAwait(false),
                        existing.GetValueOrDefault(MetaKeys.LinkerBasePathPrefix) ?? CrossStackLinker.DefaultBasePathPrefix,
                        ProxyRoute.FromStored(existing.GetValueOrDefault(MetaKeys.LinkerProxyRoutes)),
                        cancellationToken).ConfigureAwait(false);
                }

                var pal = Palette.Out;
                string N(int number) => number.ToString(CultureInfo.InvariantCulture);
                Console.WriteLine(pal.Label("Files:     ") + pal.Number(N(update.FilesChanged)) + pal.Label(" changed, ") + pal.Number(N(update.FilesRead)) + pal.Label(" read"));
                Console.WriteLine(pal.Label("Graph:     ")
                    + pal.Number(N(update.Patch.Nodes.Count)) + pal.Label(" nodes and ") + pal.Number(N(update.Patch.Edges.Count)) + pal.Label(" edges written, ")
                    + pal.Number(N(update.Patch.RemovedNodes.Count)) + pal.Label(" and ") + pal.Number(N(update.Patch.RemovedEdges.Count)) + pal.Label(" removed")
                    + (linked && update.EndpointsChanged ? pal.Label("; the frontend's calls were linked again") : string.Empty));
                var memory = ProcessMemory();
                Console.WriteLine(pal.Label("Elapsed:   ") + pal.Success($"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s")
                    + (CliFormat.PeakMemory(memory.Peak, memory.Current) is { } peak ? pal.Label(" (" + peak + ")") : string.Empty));
                return 0;
            }
        }

        if (attempt == 2)
        {
            return NeedsAnalysis("the files or the graph changed three times while they were read", solution);
        }
    }
});

var watchCommand = new Command("watch", "Analyze once, then keep a warm workspace and re-analyze on every file save (near-instant on content changes).")
{
    solutionArgument,
    dbOption,
    verboseOption,
    routePrefixOption,
};
watchCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string solution = Path.GetFullPath(parseResult.GetRequiredValue(solutionArgument));
    string db = parseResult.GetRequiredValue(dbOption);
    bool verbose = parseResult.GetValue(verboseOption);
    string? routePrefix = AnalysisOptions.NormalizeRoutePrefix(parseResult.GetValue(routePrefixOption));
    var status = new ConsoleStatusLine();
    var warnings = new WarningReport();

    await using var store = new SqliteGraphStore(db);
    string currentVersion = CurrentVersion();
    AnalysisSnapshot? previous = await LoadPreviousAsync(store, currentVersion, routePrefix, status, cancellationToken).ConfigureAwait(false);
    if (previous is not null)
    {
        status.WriteLine($"incremental: reusing {previous.Graph.NodeCount} nodes from {store.DatabasePath}");
    }

    IReadOnlyDictionary<string, string> meta = File.Exists(store.DatabasePath)
        ? await store.GetMetaAsync(cancellationToken).ConfigureAwait(false)
        : new Dictionary<string, string>(StringComparer.Ordinal);
    var readAt = DateTimeOffset.UtcNow;

    using var resident = new Slnmap.Analysis.ResidentAnalyzer(warnings.Add, new AnalysisOptions(routePrefix));
    var pal = Palette.Out;
    var stopwatch = Stopwatch.StartNew();
    AnalysisSnapshot snapshot;
    try
    {
        snapshot = await resident.InitializeAsync(solution, previous, status, cancellationToken).ConfigureAwait(false);
    }
    catch (SdkNotFoundException e)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    catch (OperationCanceledException)
    {
        return 0;
    }
    finally
    {
        status.Finish();
    }

    meta = await BuildMetaAsync(meta, readAt, solution, snapshot.Stats, currentVersion, routePrefix, cancellationToken).ConfigureAwait(false);
    await store.SaveAsync(snapshot.Graph, snapshot.Files, meta, cancellationToken).ConfigureAwait(false);
    await store.SaveProjectsAsync(snapshot.Projects!, cancellationToken).ConfigureAwait(false);
    stopwatch.Stop();
    if (warnings.HasWarnings)
    {
        if (verbose)
        {
            foreach (var line in warnings.RenderVerbose())
            {
                status.WriteLine(Palette.Err.Warn(line));
            }
        }

        status.WriteLine(Palette.Err.Warn(warnings.SummaryLine(includeVerboseHint: !verbose)));
    }

    Console.WriteLine(pal.Label("Graph:     ") + pal.Number(snapshot.Graph.NodeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" nodes, ") + pal.Number(snapshot.Graph.EdgeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" edges"));
    Console.WriteLine(pal.Label("Elapsed:   ") + pal.Success($"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s"));
    Console.WriteLine(pal.Label("Saved:     ") + pal.Label(store.DatabasePath));

    string watchRoot = Path.GetDirectoryName(solution)!;
    var realWatchRoot = new Slnmap.Cli.WatchRoot(watchRoot);
    var filter = new Slnmap.Cli.WatchFilter(store.DatabasePath);
    var pendingLock = new object();
    var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var lastEvent = Stopwatch.StartNew();

    void Enqueue(string eventPath)
    {
        string path = realWatchRoot.MapBack(eventPath);
        if (filter.Classify(path) == Slnmap.Cli.WatchVerdict.Ignore)
        {
            return;
        }

        lock (pendingLock)
        {
            pending.Add(path);
            lastEvent.Restart();
        }
    }

    using var watcher = new FileSystemWatcher(realWatchRoot.RealRoot)
    {
        IncludeSubdirectories = true,
        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
    };
    watcher.Changed += (_, e) => Enqueue(e.FullPath);
    watcher.Created += (_, e) => Enqueue(e.FullPath);
    watcher.Deleted += (_, e) => Enqueue(e.FullPath);
    watcher.Renamed += (_, e) => { Enqueue(e.OldFullPath); Enqueue(e.FullPath); };
    watcher.EnableRaisingEvents = true;

    // Printed only once the watcher is live: a save made after this line is never missed. On
    // macOS, FSEvents takes a moment to start, and a save between an earlier readiness line and
    // the stream starting was silently lost (found by the first macOS CI run).
    Console.WriteLine(pal.Label("Watching:  ") + pal.Label(Path.GetDirectoryName(solution)!) + pal.Label("  (Ctrl+C to stop; run 'slnmap serve' beside this — it reads the same file)"));

    var current = snapshot;
    try
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            List<string> batch;
            lock (pendingLock)
            {
                // Debounce: editors save in bursts; wait for 400ms of quiet, then take the batch.
                if (pending.Count == 0 || lastEvent.ElapsedMilliseconds < 400)
                {
                    continue;
                }

                batch = [.. pending];
                pending.Clear();
            }

            var sw = Stopwatch.StartNew();
            readAt = DateTimeOffset.UtcNow;
            try
            {
                bool structural = batch.Any(p => filter.Classify(p) == Slnmap.Cli.WatchVerdict.Structural);
                AnalysisSnapshot updated;
                if (structural)
                {
                    Console.WriteLine(pal.Label($"[{DateTime.Now:HH:mm:ss}] project files changed — reloading the workspace..."));
                    updated = await resident.ReloadAsync(progress: null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var result = await resident.ReanalyzeChangedAsync(batch, cancellationToken).ConfigureAwait(false);
                    if (result.RequiresReload)
                    {
                        Console.WriteLine(pal.Label($"[{DateTime.Now:HH:mm:ss}] files added/removed — reloading the workspace..."));
                        updated = await resident.ReloadAsync(progress: null, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        updated = result.Snapshot!;
                    }
                }

                sw.Stop();
                if (GraphsEqual(current.Graph, updated.Graph))
                {
                    current = updated;
                    Console.WriteLine(pal.Label($"[{DateTime.Now:HH:mm:ss}] re-analyzed {batch.Count} file(s) in {sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)}s — graph unchanged, save skipped"));
                    continue;
                }

                var saveWatch = Stopwatch.StartNew();

                // Read again: analyze-ts or link can have written its own rows since the last save.
                meta = await BuildMetaAsync(
                    await store.GetMetaAsync(cancellationToken).ConfigureAwait(false),
                    readAt, solution, updated.Stats, currentVersion, routePrefix, cancellationToken).ConfigureAwait(false);
                await store.SaveAsync(updated.Graph, updated.Files, meta, cancellationToken).ConfigureAwait(false);
                await store.SaveProjectsAsync(updated.Projects!, cancellationToken).ConfigureAwait(false);
                saveWatch.Stop();
                current = updated;
                Console.WriteLine(pal.Label($"[{DateTime.Now:HH:mm:ss}] re-analyzed {batch.Count} file(s) in {sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)}s — graph ") + pal.Number(updated.Graph.NodeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" nodes / ") + pal.Number(updated.Graph.EdgeCount.ToString(CultureInfo.InvariantCulture)) + pal.Label($" edges, saved in {saveWatch.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)}s"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // One bad batch must not kill the session — report and keep watching.
                Console.Error.WriteLine(Palette.Err.Warn($"[{DateTime.Now:HH:mm:ss}] re-analysis failed: {e.Message} — still watching."));
            }
        }
    }
    catch (OperationCanceledException)
    {
        // Ctrl+C — clean exit.
    }

    Console.WriteLine(pal.Label("watch stopped."));
    return 0;
});

var fullOutputOption = new Option<bool>("--full")
{
    Description = "Print absolute paths and fully qualified parameter types on every row (for scripts that read the answers). " +
        "By default both are shortened, which costs an agent about a quarter fewer tokens.",
};

var toolsOption = new Option<string>("--tools")
{
    Description = "Which tools to offer: 'core' (the seven for daily work; an agent pays for every tool definition on every request) or 'all'. " +
        "Default: 'core', and 'all' with --full.",
};
toolsOption.AcceptOnlyFromAmong("core", "all");

var autoUpdateOption = new Option<bool>("--auto-update")
{
    Description = "Run 'slnmap update' in the background when C# files changed, so that the graph follows the code by itself.",
};

var serveCommand = new Command("serve", "Serve the code graph to MCP clients over stdio.")
{
    dbOption,
    fullOutputOption,
    toolsOption,
    autoUpdateOption,
};
serveCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    await using var store = new SqliteGraphStore(db);

    // Read-only staleness is the user's call to make, not ours — never refuse to serve. But they
    // must see it: a graph built by a different slnmap version may reflect analysis behavior
    // (e.g. issue #6) that no longer matches what this version would produce.
    if (File.Exists(store.DatabasePath))
    {
        try
        {
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A corrupt/non-Slnmap file used to crash the whole server with a raw stack trace at
            // startup — the same clean two-line message `viz` and `status` already use.
            Console.Error.WriteLine(Palette.Err.Error("The graph file is corrupted or not a Slnmap database."));
            Console.Error.WriteLine(Palette.Err.Label($"Delete {store.DatabasePath} and re-run 'slnmap analyze'."));
            return 1;
        }

        var meta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        meta.TryGetValue(MetaKeys.ToolVersion, out var storedVersion);
        string currentVersion = CurrentVersion();
        if (storedVersion != currentVersion)
        {
            Console.Error.WriteLine(Palette.Err.Warn(
                $"warning: this database was built with slnmap {storedVersion ?? "an earlier version (predates version tracking)"}, " +
                $"but this is {currentVersion} — analysis behavior may differ. Run 'slnmap analyze' to refresh it."));
        }
    }

    // Scripts read --full and call any tool; an agent pays for the definitions of the ones it never calls.
    bool fullOutput = parseResult.GetValue(fullOutputOption);
    bool allTools = parseResult.GetValue(toolsOption) is { } tools ? tools == "all" : fullOutput;
    await McpServerHost.RunAsync(
        store, fullOutput, allTools,
        parseResult.GetValue(autoUpdateOption) ? store.DatabasePath : null, cancellationToken).ConfigureAwait(false);
    return 0;
});

var statusCommand = new Command("status", "Show what is in the code graph database.")
{
    dbOption,
};
statusCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    await using var store = new SqliteGraphStore(db);

    if (!File.Exists(store.DatabasePath))
    {
        Console.Error.WriteLine($"No graph at {store.DatabasePath}. Run 'slnmap analyze <solution>' first.");
        return 1;
    }

    await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
    var stats = await store.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
    var meta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);

    var pal = Palette.Out;
    Console.WriteLine(pal.Label("Database:      ") + store.DatabasePath);
    if (meta.TryGetValue(MetaKeys.SolutionPath, out var solutionPath))
    {
        Console.WriteLine(pal.Label("Solution:      ") + solutionPath);
    }

    if (meta.TryGetValue(MetaKeys.LastAnalyzed, out var lastAnalyzed))
    {
        Console.WriteLine(pal.Label("Last analyzed: ") + CliFormat.FriendlyTimestamp(lastAnalyzed));
    }

    // Which commit each producer ran on, flagged when the repository has moved since.
    var git = new GitCommandReader();
    if (await DescribeProvenanceAsync(GraphProvenance.Read(meta, ProvenanceSide.Backend), git, "analyze", pal, cancellationToken).ConfigureAwait(false) is { } backendCommit)
    {
        Console.WriteLine(pal.Label("Backend commit: ") + backendCommit);
    }

    if (await DescribeProvenanceAsync(GraphProvenance.Read(meta, ProvenanceSide.Frontend), git, "analyze-ts", pal, cancellationToken).ConfigureAwait(false) is { } frontendCommit)
    {
        Console.WriteLine(pal.Label("Frontend commit: ") + frontendCommit);
    }

    if (meta.TryGetValue(MetaKeys.RoutePrefix, out var routePrefix))
    {
        Console.WriteLine(pal.Label("Route prefix:  ") + routePrefix + pal.Label(" (user-supplied via --route-prefix; applied to controller endpoints)"));
    }

    if (meta.TryGetValue(MetaKeys.ProjectsNotRestored, out var notRestoredRaw)
        && int.TryParse(notRestoredRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int notRestored)
        && notRestored > 0)
    {
        Console.WriteLine(pal.Label("Not restored:  ") + pal.Warn(notRestored.ToString(CultureInfo.InvariantCulture)) + pal.Label(" project(s) analyzed with missing dependencies - results incomplete; run 'dotnet restore' and re-analyze"));
    }

    if (stats.NodeCount == 0)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph is empty. Run 'slnmap analyze <solution>' first."));
        return 1;
    }

    int width = CliFormat.TerminalWidth();
    Console.WriteLine(pal.Label("Projects:      ") + pal.Number(stats.Projects.Count.ToString(CultureInfo.InvariantCulture)));
    foreach (var projectLine in CliFormat.WrapList(stats.Projects, 2, width))
    {
        Console.WriteLine(projectLine);
    }

    Console.WriteLine(pal.Label("Nodes:         ") + pal.Number(stats.NodeCount.ToString(CultureInfo.InvariantCulture)));
    foreach (var (kind, count) in stats.NodesByKind.OrderByDescending(kv => kv.Value))
    {
        Console.WriteLine("  " + pal.Type(kind.ToString().PadRight(12)) + " " + pal.Number(count.ToString(CultureInfo.InvariantCulture)));
    }

    Console.WriteLine(); // blank line between the Nodes and Edges blocks

    Console.WriteLine(pal.Label("Edges:         ") + pal.Number(stats.EdgeCount.ToString(CultureInfo.InvariantCulture)));
    foreach (var (kind, count) in stats.EdgesByKind.OrderByDescending(kv => kv.Value))
    {
        Console.WriteLine("  " + pal.Type(kind.ToString().PadRight(12)) + " " + pal.Number(count.ToString(CultureInfo.InvariantCulture)));
    }

    return 0;
});

var outputOption = new Option<string>("--output", "-o")
{
    Description = "Path of the HTML file to write.",
    DefaultValueFactory = _ => "graph.html",
};
outputOption.Validators.Add(RejectEmptyPath);

var projectOption = new Option<string?>("--project")
{
    Description = "Export only this project's subtree; other projects appear as collapsed stubs.",
};

var vizCommand = new Command("viz", "Export the code graph as a self-contained interactive HTML file.")
{
    dbOption,
    outputOption,
    projectOption,
};
vizCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    string output = Path.GetFullPath(parseResult.GetRequiredValue(outputOption));
    string? project = parseResult.GetValue(projectOption);
    await using var store = new SqliteGraphStore(db);

    if (!File.Exists(store.DatabasePath))
    {
        Console.Error.WriteLine($"No graph at {store.DatabasePath}. Run 'slnmap analyze <solution>' first.");
        return 1;
    }

    CodeGraph graph;
    try
    {
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        graph = await store.LoadGraphAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        // A stale/torn/corrupt db throws a raw SqliteException with internal file paths;
        // show the same clean two-line message 'analyze' uses for its failure paths instead.
        Console.Error.WriteLine(Palette.Err.Error("The graph file is corrupted or not a Slnmap database."));
        Console.Error.WriteLine(Palette.Err.Label("Delete slnmap.db and re-run 'slnmap analyze'."));
        return 1;
    }

    if (graph.NodeCount == 0)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph is empty. Run 'slnmap analyze <solution>' first."));
        return 1;
    }

    var vizMeta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
    var stopwatch = Stopwatch.StartNew();
    VizExporter.VizStats stats;
    try
    {
        stats = VizExporter.WriteHtml(graph, vizMeta, output, project);
    }
    catch (ArgumentException e)
    {
        // Unknown --project — the message already lists the valid names.
        Console.Error.WriteLine(Palette.Err.Error(e.Message));
        return 1;
    }

    stopwatch.Stop();

    if (project is null && stats.NodeCount > 30_000)
    {
        Console.Error.WriteLine(Palette.Err.Warn(
            $"Large graph ({stats.NodeCount} nodes): the HTML will open, but consider --project <name> for a lighter file."));
    }

    var vizPal = Palette.Out;
    Console.WriteLine(vizPal.Label("Nodes:     ") + vizPal.Number(stats.NodeCount.ToString(CultureInfo.InvariantCulture)) + vizPal.Label(" (drill-down starts at the project level)"));
    Console.WriteLine(vizPal.Label("Edges:     ") + vizPal.Number(stats.DependencyEdgeCount.ToString(CultureInfo.InvariantCulture)) + vizPal.Label(" dependency edges (Contains is the hierarchy)"));
    if (stats.OrphansAttachedToProjects + stats.OrphansUnattributed > 0)
    {
        Console.WriteLine(vizPal.Label("Reattached:") + " " + vizPal.Number(stats.OrphansAttachedToProjects.ToString(CultureInfo.InvariantCulture)) + vizPal.Label(" orphaned nodes to projects by path, ") + vizPal.Number(stats.OrphansUnattributed.ToString(CultureInfo.InvariantCulture)) + vizPal.Label(" unattributed"));
    }

    Console.WriteLine(vizPal.Label("Size:      ") + vizPal.Number((stats.OutputBytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture)) + vizPal.Label(" KB"));
    Console.WriteLine(vizPal.Label("Elapsed:   ") + vizPal.Success($"{stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms"));
    Console.WriteLine(vizPal.Label("Saved:     ") + vizPal.Label(output));
    return 0;
});

var doctorPathArgument = new Argument<string>("path")
{
    Description = "Directory or solution to check for a governing global.json (defaults to the current directory).",
    DefaultValueFactory = _ => Directory.GetCurrentDirectory(),
};

var doctorCommand = new Command("doctor", "Check that the environment can run Slnmap (SDK, global.json, MSBuild, graph directory).")
{
    doctorPathArgument,
    dbOption,
};
doctorCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    string path = parseResult.GetValue(doctorPathArgument) ?? Directory.GetCurrentDirectory();
    var checks = await EnvironmentDoctor.RunAsync(db, path, cancellationToken).ConfigureAwait(false);
    foreach (var check in checks)
    {
        Console.WriteLine($"[{(check.Ok ? "ok" : "FAIL")}] {check.Name}: {check.Detail}");
        if (!check.Ok && check.Fix is { } fix)
        {
            Console.WriteLine($"       fix: {fix}");
        }
    }

    bool allOk = checks.All(c => c.Ok);
    Console.WriteLine(allOk ? "\nAll checks passed." : "\nSome checks failed — see fixes above.");
    return allOk ? 0 : 1;
});

var baselineOption = new Option<string>("--baseline")
{
    Description = "Path of the baseline file. Findings listed in it are known and do not fail the check.",
    DefaultValueFactory = _ => Slnmap.Cli.CheckGate.DefaultBaselineFile,
};
baselineOption.Validators.Add(RejectEmptyPath);

var updateBaselineOption = new Option<bool>("--update-baseline")
{
    Description = "Write the current findings to the baseline file, accepting them as known, and exit 0.",
};

var failOnOption = new Option<string>("--fail-on")
{
    Description = "Comma-separated categories that fail the check: orphans, cycles, unrestored. Others are still reported.",
    DefaultValueFactory = _ => string.Join(",", Slnmap.Cli.CheckGate.AllCategories),
};

var checkBasePathOption = new Option<string?>("--base-path")
{
    Description = "Prefix prepended to a frontend call site's own path before matching (see 'slnmap link --base-path'). " +
        "Defaults to the prefix the last 'slnmap link' used, or \"/api\".",
};

var checkCommand = new Command(
    "check",
    "CI gate: fail on NEW orphan frontend calls, project dependency cycles, or unrestored projects, compared against a baseline. " +
    "Exit 0 = pass, 1 = new findings, 2 = the graph could not be checked.")
{
    dbOption,
    baselineOption,
    updateBaselineOption,
    failOnOption,
    checkBasePathOption,
    proxyOption,
};
checkCommand.SetAction(async (parseResult, cancellationToken) =>
{
    string db = parseResult.GetRequiredValue(dbOption);
    string baselinePath = Path.GetFullPath(parseResult.GetRequiredValue(baselineOption));
    bool updateBaseline = parseResult.GetValue(updateBaselineOption);
    string? basePath = parseResult.GetValue(checkBasePathOption);
    var proxies = ProxiesOf(parseResult.GetValue(proxyOption));
    var failOn = Slnmap.Cli.CheckGate.ParseFailOn(parseResult.GetRequiredValue(failOnOption), out string? failOnError);
    if (failOn is null)
    {
        Console.Error.WriteLine(Palette.Err.Error(failOnError!));
        return 2;
    }

    // Exit 2 for every "could not check" path: a CI job must be able to tell "the code has a new
    // problem" (1) from "the gate itself did not run" (2).
    await using var store = new SqliteGraphStore(db);
    if (!File.Exists(store.DatabasePath))
    {
        Console.Error.WriteLine(Palette.Err.Error($"No graph at {store.DatabasePath}."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze <solution>' (and 'slnmap analyze-ts <frontend-root>' for frontend calls) first."));
        return 2;
    }

    IReadOnlyDictionary<string, string> meta;
    CodeGraph graph;
    try
    {
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        meta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (OlderSchemaMessage(meta, "check") is { } olderSchema)
        {
            Console.Error.WriteLine(Palette.Err.Error(olderSchema));
            return 2;
        }

        graph = await store.LoadGraphAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph file is corrupted or not a Slnmap database."));
        Console.Error.WriteLine(Palette.Err.Label($"Delete {store.DatabasePath} and re-run 'slnmap analyze'."));
        return 2;
    }

    if (graph.NodeCount == 0)
    {
        Console.Error.WriteLine(Palette.Err.Error("The graph is empty. Run 'slnmap analyze <solution>' first."));
        return 2;
    }

    var findings = Slnmap.Cli.CheckGate.Compute(graph, meta, basePath, proxies.Count > 0 ? proxies : null);
    var pal = Palette.Out;
    int orphanCount = findings.Orphans?.Count ?? 0;

    if (updateBaseline)
    {
        // The existing file's ignore list survives the rewrite; the orphans it covers are not written.
        Slnmap.Cli.CheckGate.Baseline? existing;
        try
        {
            existing = Slnmap.Cli.CheckGate.Load(baselinePath);
        }
        catch (Slnmap.Cli.CheckGate.BaselineException e)
        {
            Console.Error.WriteLine(Palette.Err.Error(e.Message));
            return 2;
        }

        int ignoredCount = Slnmap.Cli.CheckGate.Compare(findings, existing).IgnoredOrphans;
        Slnmap.Cli.CheckGate.Save(baselinePath, findings, existing?.IgnorePatterns);
        string ignoredNote = ignoredCount > 0 ? $", {ignoredCount.ToString(CultureInfo.InvariantCulture)} left out by the ignore list" : string.Empty;
        Console.WriteLine(
            pal.Label("Baseline:      ") + pal.Label($"written to {baselinePath} — ")
            + pal.Number((orphanCount - ignoredCount).ToString(CultureInfo.InvariantCulture)) + pal.Label(" orphan call(s), ")
            + pal.Number(findings.Cycles.Count.ToString(CultureInfo.InvariantCulture)) + pal.Label(" project cycle(s) accepted as known" + ignoredNote));
        if (findings.Orphans is null)
        {
            Console.WriteLine(pal.Label("               the graph has no frontend data; run 'slnmap analyze-ts <frontend-root>' before the baseline can cover orphan calls"));
        }

        return 0;
    }

    Slnmap.Cli.CheckGate.Baseline? baseline;
    try
    {
        baseline = Slnmap.Cli.CheckGate.Load(baselinePath);
    }
    catch (Slnmap.Cli.CheckGate.BaselineException e)
    {
        Console.Error.WriteLine(Palette.Err.Error(e.Message));
        return 2;
    }

    var comparison = Slnmap.Cli.CheckGate.Compare(findings, baseline);
    bool fails = Slnmap.Cli.CheckGate.Fails(findings, comparison, failOn);

    string NewCount(int count, string category)
    {
        if (count == 0)
        {
            return pal.Success("0 new");
        }

        return failOn.Contains(category)
            ? pal.Error($"{count.ToString(CultureInfo.InvariantCulture)} new")
            : pal.Warn($"{count.ToString(CultureInfo.InvariantCulture)} new") + pal.Label(" (not enforced by --fail-on)");
    }

    if (findings.Orphans is null)
    {
        Console.WriteLine(pal.Label("Orphan calls:  ") + pal.Label("skipped — the graph has no frontend data; run 'slnmap analyze-ts <frontend-root>' to include it"));
    }
    else
    {
        string ignoredPart = comparison.IgnoredOrphans > 0
            ? pal.Number(comparison.IgnoredOrphans.ToString(CultureInfo.InvariantCulture)) + pal.Label(" ignored, ")
            : string.Empty;
        Console.WriteLine(
            pal.Label("Orphan calls:  ") + pal.Number(orphanCount.ToString(CultureInfo.InvariantCulture)) + pal.Label(" found, ")
            + ignoredPart
            + pal.Number((orphanCount - comparison.IgnoredOrphans - comparison.NewOrphans.Count).ToString(CultureInfo.InvariantCulture)) + pal.Label(" in baseline, ")
            + NewCount(comparison.NewOrphans.Count, Slnmap.Cli.CheckGate.OrphansCategory));
        foreach (var orphan in comparison.NewOrphans)
        {
            string line = orphan.Line > 0 ? $":{orphan.Line.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
            string detail = orphan.Detail.Length > 0 ? $"; {orphan.Detail}" : string.Empty;
            Console.WriteLine("  " + pal.Error("NEW") + pal.Label($"  {orphan.Verb} {orphan.File}{line} ({orphan.Template}) — {orphan.Category}{detail}"));
        }

        if (orphanCount > 0
            && meta.TryGetValue(MetaKeys.UnresolvedEndpoints, out var notReadRaw)
            && int.TryParse(notReadRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int notRead)
            && notRead > 0)
        {
            Console.WriteLine(pal.Label("Endpoints:     ") + pal.Warn(notRead.ToString(CultureInfo.InvariantCulture)) + pal.Label(" registration(s) could not be resolved statically: a call to one of them counts as an orphan (see 'slnmap analyze --verbose')"));
        }
    }

    Console.WriteLine(
        pal.Label("Cycles:        ") + pal.Number(findings.Cycles.Count.ToString(CultureInfo.InvariantCulture)) + pal.Label(" project-level, ")
        + pal.Number((findings.Cycles.Count - comparison.NewCycles.Count).ToString(CultureInfo.InvariantCulture)) + pal.Label(" in baseline, ")
        + NewCount(comparison.NewCycles.Count, Slnmap.Cli.CheckGate.CyclesCategory));
    foreach (string cycle in comparison.NewCycles)
    {
        Console.WriteLine("  " + pal.Error("NEW") + pal.Label($"  {cycle}"));
    }

    string notRestoredValue = findings.ProjectsNotRestored == 0
        ? pal.Success("0")
        : (failOn.Contains(Slnmap.Cli.CheckGate.UnrestoredCategory) ? pal.Error(findings.ProjectsNotRestored.ToString(CultureInfo.InvariantCulture)) : pal.Warn(findings.ProjectsNotRestored.ToString(CultureInfo.InvariantCulture)));
    string notRestoredNote = findings.ProjectsNotRestored > 0
        ? " — analyzed with missing dependencies, so every result above is incomplete; run 'dotnet restore' and re-analyze"
        : string.Empty;
    Console.WriteLine(pal.Label("Not restored:  ") + notRestoredValue + pal.Label(" project(s)" + notRestoredNote));

    if (meta.TryGetValue(MetaKeys.FrontendUnresolvedCallSites, out var unresolvedRaw)
        && int.TryParse(unresolvedRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int unresolved)
        && unresolved > 0)
    {
        Console.WriteLine(pal.Label("Unresolved:    ") + pal.Number(unresolved.ToString(CultureInfo.InvariantCulture)) + pal.Label(" frontend call site(s) could not be resolved statically and are not checked (see 'slnmap analyze-ts --verbose')"));
    }

    if (baseline is null)
    {
        Console.WriteLine(pal.Label("Baseline:      ") + pal.Label($"none at {baselinePath} — every finding counts as new; run 'slnmap check --update-baseline' to accept the current state"));
    }
    else
    {
        int resolved = comparison.ResolvedOrphans + comparison.ResolvedCycles;
        string resolvedNote = resolved > 0
            ? $"; {resolved.ToString(CultureInfo.InvariantCulture)} entr{(resolved == 1 ? "y" : "ies")} no longer found — --update-baseline prunes them"
            : string.Empty;
        string ignoreNote = baseline.IgnorePatterns.Count > 0
            ? $", {baseline.IgnorePatterns.Count.ToString(CultureInfo.InvariantCulture)} ignore pattern(s)"
            : string.Empty;
        Console.WriteLine(pal.Label("Baseline:      ") + pal.Label($"{baselinePath} ({baseline.Orphans.Count.ToString(CultureInfo.InvariantCulture)} orphan call(s), {baseline.Cycles.Count.ToString(CultureInfo.InvariantCulture)} cycle(s){ignoreNote}){resolvedNote}"));
    }

    if (fails)
    {
        var reasons = new List<string>();
        if (failOn.Contains(Slnmap.Cli.CheckGate.OrphansCategory) && comparison.NewOrphans.Count > 0)
        {
            reasons.Add($"{comparison.NewOrphans.Count.ToString(CultureInfo.InvariantCulture)} new orphan call(s)");
        }

        if (failOn.Contains(Slnmap.Cli.CheckGate.CyclesCategory) && comparison.NewCycles.Count > 0)
        {
            reasons.Add($"{comparison.NewCycles.Count.ToString(CultureInfo.InvariantCulture)} new cycle(s)");
        }

        if (failOn.Contains(Slnmap.Cli.CheckGate.UnrestoredCategory) && findings.ProjectsNotRestored > 0)
        {
            reasons.Add($"{findings.ProjectsNotRestored.ToString(CultureInfo.InvariantCulture)} unrestored project(s)");
        }

        Console.WriteLine(pal.Label("Result:        ") + pal.Error("FAIL") + pal.Label(" — " + string.Join(", ", reasons)));
    }
    else
    {
        Console.WriteLine(pal.Label("Result:        ") + pal.Success("PASS"));
    }

    // Annotations only where they are understood; anywhere else they would be noise.
    if (string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
    {
        foreach (string annotation in Slnmap.Cli.CheckGate.GitHubAnnotations(comparison, findings, failOn))
        {
            Console.WriteLine(annotation);
        }
    }

    return fails ? 1 : 0;
});

var changesBaseOption = new Option<string?>("--base")
{
    Description = "Branch, tag or commit to compare with: everything since HEAD left it, uncommitted changes included. Default: the uncommitted changes.",
};
var changesJsonOption = new Option<bool>("--json")
{
    Description = "Print everything as JSON, for a script: every list in full, paths absolute.",
};
var changesCommand = new Command(
    "changes",
    "What the changes of the work tree reach: the changed symbols, and from them the endpoints, route pages and test files. " +
    "Exit 0 = answered, 2 = it could not be told.")
{
    dbOption,
    changesBaseOption,
    changesJsonOption,
};
changesCommand.SetAction(async (parseResult, cancellationToken) =>
{
    await using var graphStore = new SqliteGraphStore(parseResult.GetRequiredValue(dbOption));
    if (!File.Exists(graphStore.DatabasePath))
    {
        Console.Error.WriteLine(Palette.Err.Error($"No graph at {graphStore.DatabasePath}."));
        Console.Error.WriteLine(Palette.Err.Label("Run 'slnmap analyze <solution>' (and 'slnmap analyze-ts <frontend-root>' for the frontend) first."));
        return 2;
    }

    string? baseRef = parseResult.GetValue(changesBaseOption);
    ChangeImpact? impact;
    string? problem;
    try
    {
        await graphStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (OlderSchemaMessage(await graphStore.GetMetaAsync(cancellationToken).ConfigureAwait(false), "changes") is { } olderSchema)
        {
            Console.Error.WriteLine(Palette.Err.Error(olderSchema));
            return 2;
        }

        // The places of the graph are moved to where they are in the files now: the lines git names are those.
        await using var store = new LiveGraphStore(graphStore);
        using var reads = store.KeepOpen();
        await store.RefreshAsync(cancellationToken).ConfigureAwait(false);
        (impact, problem) = await new SlnmapQueries(store).ReadChangeImpactAsync(new GitCommandReader(), baseRef, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        Console.Error.WriteLine(Palette.Err.Error($"The graph could not be read: {e.Message}"));
        return 2;
    }

    if (impact is null)
    {
        Console.Error.WriteLine(Palette.Err.Error(problem!));
        return 2;
    }

    if (parseResult.GetValue(changesJsonOption))
    {
        Console.WriteLine(impact.ToJson());
        return 0;
    }

    if (impact.Note is { } note)
    {
        Console.WriteLine(note);
        Console.WriteLine();
    }

    Console.WriteLine(impact.Describe(baseRef));
    return 0;
});

var rootCommand = new RootCommand("Slnmap — maps a .NET solution into a queryable code graph.")
{
    analyzeCommand,
    updateCommand,
    analyzeTsCommand,
    linkCommand,
    checkCommand,
    changesCommand,
    watchCommand,
    serveCommand,
    statusCommand,
    vizCommand,
    doctorCommand,
};

return await rootCommand.Parse(args).InvokeAsync().ConfigureAwait(false);

/// <summary>
/// Loads the stored graph as an incremental baseline, or null when there is no prior graph
/// (fresh database, empty, or written by a different slnmap version). Stats are irrelevant to
/// the analyzer and left at zero.
/// </summary>
static async Task<AnalysisSnapshot?> LoadPreviousAsync(
    SqliteGraphStore store, string currentVersion, string? routePrefix, ConsoleStatusLine status, CancellationToken cancellationToken)
{
    if (!File.Exists(store.DatabasePath))
    {
        return null;
    }

    await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
    var graph = await store.LoadGraphAsync(cancellationToken).ConfigureAwait(false);
    if (graph.NodeCount == 0)
    {
        return null;
    }

    var meta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
    meta.TryGetValue(MetaKeys.ToolVersion, out var storedVersion);
    if (storedVersion != currentVersion)
    {
        // Any difference forces a full rebuild, not just major/minor: analysis behavior can
        // change in a patch release (issue #6's fix is exactly that), and a spurious full
        // rebuild costs seconds while silently reusing a stale graph costs correctness.
        status.WriteLine(
            $"slnmap version changed ({storedVersion ?? "unknown"} -> {currentVersion}): performing full re-analysis");
        return null;
    }

    // Independent of the tool version: a graph whose schema predates this binary's (a v1 file
    // has no accessibility column and no fact tables) is missing data no incremental run could
    // fill in for unchanged files.
    string currentSchema = SqliteGraphStore.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture);
    meta.TryGetValue(MetaKeys.SchemaVersion, out var storedSchema);
    if (storedSchema != currentSchema)
    {
        status.WriteLine(
            $"graph schema changed ({storedSchema ?? "unknown"} -> {currentSchema}): performing full re-analysis");
        return null;
    }

    // A different --route-prefix changes every controller endpoint's template; carried-over
    // endpoints from unchanged files would keep the old one.
    meta.TryGetValue(MetaKeys.RoutePrefix, out var storedPrefix);
    if (storedPrefix != routePrefix)
    {
        status.WriteLine(
            $"--route-prefix changed ({storedPrefix ?? "none"} -> {routePrefix ?? "none"}): performing full re-analysis");
        return null;
    }

    var hashes = await store.GetFileHashesAsync(cancellationToken).ConfigureAwait(false);
    var files = hashes.Select(pair => new FileRecord(pair.Key, pair.Value)).ToList();
    return new AnalysisSnapshot(graph, files, new AnalysisStats(0, 0, 0));
}

/// <summary>Holds the file until disposed (the system lets go of it when the process dies); null when another process has it.</summary>
static FileStream? OnlyOneAtATime(string path)
{
    try
    {
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        return null;
    }
}

/// <summary>
/// Full recompute (investigation §Q3/§Q6): every existing CallsEndpoint edge — however it got
/// there — is replaced by the set computed from the current node sets. Cheap at real scale (a
/// few hundred thousand in-memory string comparisons), so there is no reason to attempt
/// incremental edge maintenance and inherit its staleness bug surface. The store applies it in
/// place in one transaction; the rest of the graph is neither read nor rewritten. All of
/// link's meta keys have a value on every run, so it never removes one.
/// </summary>
static async Task<IReadOnlyList<CallSiteLinkResult>> RelinkAsync(
    SqliteGraphStore store, IReadOnlyList<SymbolNode> endpoints, IReadOnlyList<SymbolNode> callSites, string basePath, IReadOnlyList<ProxyRoute> proxies, CancellationToken cancellationToken)
{
    var linkInput = new CodeGraph();
    foreach (var node in endpoints.Concat(callSites))
    {
        linkInput.AddNode(node);
    }

    // v0.14.0 (B4): token tolerance is on only when a RouteTokenTransformerConvention is registered.
    var tokenTolerance = CrossStackLinker.BuildTokenTolerance(
        await store.GetDisclosuresAsync(DisclosureKinds.RouteConvention, cancellationToken).ConfigureAwait(false),
        await store.GetDisclosuresAsync(DisclosureKinds.TokenSegments, cancellationToken).ConfigureAwait(false));
    var handlers = new List<SymbolNode>();
    foreach (string name in FrontendServed.HandlerNames)
    {
        handlers.AddRange(await store.GetNodesByNameAsync(name, cancellationToken).ConfigureAwait(false));
    }

    var results = CrossStackLinker.Link(linkInput, basePath, tokenTolerance, proxies, FrontendServed.Of(handlers));
    var meta = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [MetaKeys.LinkerLastRun] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        [MetaKeys.LinkerBasePathPrefix] = basePath,
        [MetaKeys.LinkerProxyRoutes] = ProxyRoute.ToStored(proxies),
    };
    await store.ReplaceEdgesAsync(RelationshipKind.CallsEndpoint, CrossStackLinker.ToEdges(results), meta, cancellationToken: cancellationToken)
        .ConfigureAwait(false);
    return results;
}

/// <summary>
/// The meta rows every graph save writes — one builder shared by analyze and watch. The rows of
/// <paramref name="existing"/> this producer does not own (the frontend's, the linker's) are carried over.
/// </summary>
static async Task<IReadOnlyDictionary<string, string>> BuildMetaAsync(
    IReadOnlyDictionary<string, string> existing,
    DateTimeOffset readAt,
    string solution,
    AnalysisStats stats,
    string currentVersion,
    string? routePrefix,
    CancellationToken cancellationToken)
{
    var meta = new Dictionary<string, string>(existing, StringComparer.Ordinal)
    {
        [MetaKeys.SolutionPath] = solution,
        [MetaKeys.SourcesReadAt] = readAt.ToString("O", CultureInfo.InvariantCulture),
        [MetaKeys.LastAnalyzed] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        [MetaKeys.ToolVersion] = currentVersion,
        [MetaKeys.UnresolvedEndpoints] = stats.UnresolvedEndpoints.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.ConventionalControllers] = stats.ConventionalControllers.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.RazorPagesNotModeled] = stats.RazorPagesNotModeled.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.RazorFilesDetected] = stats.RazorFilesDetected.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.ControllerLikeClassesUnrecognized] = stats.ControllerLikeClassesUnrecognized.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.RouteConventionsRegistered] = stats.RouteConventionsRegistered.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.ProjectsNotRestored] = stats.ProjectsNotRestored.ToString(CultureInfo.InvariantCulture),
        [MetaKeys.ControllersRouteAttributesUnresolved] = stats.ControllersRouteAttributesUnresolved.ToString(CultureInfo.InvariantCulture),
    };
    SetRoutePrefixMeta(meta, routePrefix);

    // The commit, branch and dirty state this graph was built from, so a stale graph
    // can say so. No git, no repository or a failing git records nothing (and drops what an
    // earlier run recorded) — never a failed analysis.
    await GraphProvenance.RecordAsync(meta, ProvenanceSide.Backend, new GitCommandReader(), Path.GetDirectoryName(solution) ?? solution, cancellationToken)
        .ConfigureAwait(false);
    return meta;
}

/// <summary>
/// This process's peak and current working set in bytes. A figure the OS does not report (or a
/// read that fails) is 0 — <see cref="CliFormat.PeakMemory"/> then falls back or leaves the line out.
/// </summary>
static (long Peak, long Current) ProcessMemory()
{
    using var self = Process.GetCurrentProcess();
    return (Read(() => self.PeakWorkingSet64), Read(() => self.WorkingSet64));

    static long Read(Func<long> value)
    {
        try
        {
            return value();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) // PlatformNotSupportedException included
        {
            return 0;
        }
    }
}

/// <summary>
/// link and analyze-ts re-save the graph they load, and every save writes the CURRENT schema
/// version — so running them on a graph an older slnmap built would stamp it current while it
/// still lacks the newer data (accessibility, facts), and the newer tools would then answer
/// "0 found" instead of asking for a rebuild (v0.14.0 QA finding 1). Refuse instead.
/// </summary>
static string? OlderSchemaMessage(IReadOnlyDictionary<string, string> meta, string command)
{
    string current = SqliteGraphStore.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture);
    return meta.TryGetValue(MetaKeys.SchemaVersion, out var stored) && stored != current
        ? $"This graph was built by an older slnmap (schema {stored}, this version writes {current}). "
            + $"Run 'slnmap analyze <solution>' first to rebuild it, then re-run '{command}'."
        : null;
}

/// <summary>Records the user-supplied route prefix, or removes a stale one when none was given this run.</summary>
static void SetRoutePrefixMeta(Dictionary<string, string> meta, string? routePrefix)
{
    if (routePrefix is null)
    {
        meta.Remove(MetaKeys.RoutePrefix);
    }
    else
    {
        meta[MetaKeys.RoutePrefix] = routePrefix;
    }
}

/// <summary>
/// Set equality over nodes, edges and facts — a whitespace-only touch produces an identical graph,
/// and watch skips the save. Facts must be compared too: adding a framework attribute or an
/// external call changes no node or edge at all. Edge locations too (schema v3): edge equality is
/// the (source, target, kind) triple alone.
/// </summary>
static bool GraphsEqual(CodeGraph a, CodeGraph b) =>
    a.NodeCount == b.NodeCount
    && a.EdgeCount == b.EdgeCount
    && a.FactCount == b.FactCount
    && a.Nodes.ToHashSet().SetEquals(b.Nodes)
    && a.EdgesEqual(b)
    && a.FactsEqual(b);

/// <summary>
/// The running slnmap assembly's version (e.g. <c>"0.5.0"</c>) — the CLI project's
/// <c>&lt;Version&gt;</c>, not <see cref="AssemblyInformationalVersionAttribute"/>, which the SDK
/// suffixes with a <c>+&lt;git-sha&gt;</c> build-metadata tag that changes on every commit and
/// would force a full rebuild far more often than an actual release.
/// </summary>
static string CurrentVersion() =>
    Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "unknown";

/// <summary>
/// The `slnmap-ts` npm version <c>analyze-ts</c> pins for its `npx` fallback path — must track
/// <c>src/slnmap-ts/package.json</c>'s <c>version</c>. There is no automated check binding the
/// two today (they live in different toolchains); a version bump on one side without the other
/// is a real drift risk worth a manual note in the release checklist.
/// </summary>
static string PinnedSlnmapTsVersion() => "0.10.0";

/// <summary>What --proxy was given, in reading order; its validator has refused what is no pair.</summary>
static IReadOnlyList<ProxyRoute> ProxiesOf(string[]? given) => [.. (given ?? []).Select(ProxyRoute.TryParse).OfType<ProxyRoute>()];

/// <summary>An empty path is usually a script variable that was never set: say so, instead of failing inside Path.</summary>
static void RejectEmptyPath(System.CommandLine.Parsing.SymbolResult result)
{
    if (result.Tokens.Any(static token => string.IsNullOrWhiteSpace(token.Value)))
    {
        string name = result switch
        {
            System.CommandLine.Parsing.ArgumentResult argument => $"<{argument.Argument.Name}>",
            System.CommandLine.Parsing.OptionResult option => option.Option.Name,
            _ => "path",
        };
        result.AddError($"{name} is empty. Give a path.");
    }
}

/// <summary>Whether `node` is reachable at all — a simple `node --version` probe, 5s ceiling.</summary>
static async Task<bool> IsNodeAvailableAsync(CancellationToken cancellationToken)
{
    string? nodePath = ResolveOnPath("node");
    if (nodePath is null)
    {
        return false;
    }

    var result = await RunProcessAsync(nodePath, ["--version"], TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    return result.ExitCode == 0;
}

/// <summary>
/// Runs `slnmap-ts extract` and returns its exit code + captured output. Two paths, in order:
/// (1) a directly PATH-resolvable `slnmap-ts` binary (a local/global `npm install` or `npm
/// link` — zero network); (2) `npx --yes --package=slnmap-ts@&lt;pinned&gt;`, exactly as
/// designed (ts-extractor-investigation.md §Q1.1) — `npx` resolves a local copy first before
/// reaching the network. Path (1) is not in the investigation's original wording; it exists
/// because `npx --package=name@version` was verified to force registry resolution regardless of
/// a local/linked install (a bare `npx name` does prefer local resolution, but that syntax can't
/// express the version pin the design calls for) — see reports/analyze-ts-verb-report.md for the
/// empirical trace. This is also what makes the package testable end-to-end before it is ever
/// published to the npm registry. Both candidates are resolved via <see cref="ResolveOnPath"/>
/// BEFORE either is spawned, rather than by catching a "not found" exception from
/// <see cref="Process.Start(ProcessStartInfo)"/> — see that method's own remarks for why.
/// </summary>
static async Task<(int ExitCode, string Stdout, string Stderr, bool Stopped)> RunSlnmapTsExtractAsync(
    string frontendRoot, string tsconfig, string outPath, IReadOnlyList<string> excludeGlobs, bool noStructure, TimeSpan timeout, CancellationToken cancellationToken)
{
    // One `--exclude <glob>` pair per glob, and none at all when nothing is excluded — an
    // extractor that predates the option rejects it as unknown, so it is never sent unasked.
    // Likewise `--no-structure`: an extractor that predates the structure section does not take it
    // (and emits no structure anyway).
    string[] extractArgs =
    [
        "extract", frontendRoot, "--tsconfig", tsconfig, "--out", outPath,
        .. excludeGlobs.SelectMany(static glob => new[] { "--exclude", glob }),
        .. noStructure ? new[] { "--no-structure" } : [],
    ];

    if (ResolveOnPath("slnmap-ts") is { } directPath)
    {
        return await RunProcessAsync(directPath, extractArgs, timeout, cancellationToken).ConfigureAwait(false);
    }

    if (ResolveOnPath("npx") is not { } npxPath)
    {
        return (1, string.Empty, "Neither 'slnmap-ts' nor 'npx' could be found on PATH.", false);
    }

    string[] npxArgs = ["--yes", $"--package=slnmap-ts@{PinnedSlnmapTsVersion()}", "slnmap-ts", .. extractArgs];
    return await RunProcessAsync(npxPath, npxArgs, timeout, cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// Manual PATH (+ PATHEXT on Windows) resolution, returning the fully-resolved file path or
/// <see langword="null"/>. Necessary — and sufficient — because of two things verified
/// empirically on this machine (reports/analyze-ts-verb-report.md Part 2): npm-installed command
/// shims (`npx`, and any locally/globally installed bin script such as `slnmap-ts` itself) are
/// `.cmd` files on Windows, and <see cref="Process.Start(ProcessStartInfo)"/> with
/// <c>UseShellExecute = false</c> does NOT search PATH/PATHEXT for a bare name the way a shell
/// does — it throws <see cref="Win32Exception"/> even when the shim is genuinely on PATH. The
/// first fix attempted (route every spawn through <c>cmd.exe /c</c>) traded that exception for a
/// worse bug: <c>cmd.exe</c> itself always exists, so <c>Process.Start</c> always succeeds, and a
/// missing target shows up as `cmd.exe`'s own non-zero exit with a LOCALIZED "is not recognized"
/// message — indistinguishable from a genuine extraction failure, which silently broke the
/// slnmap-ts→npx fallback (a missing `slnmap-ts` was reported as a failed run instead of falling
/// through to `npx`). Resolving the FULL path ourselves sidesteps both problems: a resolved
/// `...\npx.CMD` starts directly with no shell involved at all (verified — Windows' CreateProcess
/// launches a `.cmd` file fine once given its complete path; only bare-name PATHEXT SEARCHING is
/// unsupported), and an unresolved name gives a clean, locale-independent "not found" the caller
/// can act on before spawning anything.
/// </summary>
static string? ResolveOnPath(string name)
{
    string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    string[] extensions = OperatingSystem.IsWindows()
        ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';')
        : [string.Empty];

    foreach (string directory in pathEnv.Split(Path.PathSeparator))
    {
        if (directory.Length == 0)
        {
            continue;
        }

        foreach (string extension in extensions)
        {
            string candidate = Path.Combine(directory, name + extension);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    return null;
}

/// <summary>Starts an already-resolved executable and returns its exit code + captured output,
/// killing it if it runs past <paramref name="timeout"/>: Stopped is true then, and the output is what it had written.</summary>
static async Task<(int ExitCode, string Stdout, string Stderr, bool Stopped)> RunProcessAsync(
    string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
{
    var psi = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var arg in args)
    {
        psi.ArgumentList.Add(arg);
    }

    using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
    using var group = Slnmap.Cli.ProcessGroup.Of(process);

    var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
    var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
    using var timeoutCts = new CancellationTokenSource(timeout);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
    try
    {
        await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
    {
        process.Kill(entireProcessTree: true);
        group.Dispose();
        // The pipes close with the processes; a child that got away would keep them open, and is not waited for.
        var output = Task.WhenAll(stdoutTask, stderrTask);
        bool closed = await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false) == output;
        return closed && output.IsCompletedSuccessfully ? (1, output.Result[0], output.Result[1], true) : (1, string.Empty, string.Empty, true);
    }

    string stdout = await stdoutTask.ConfigureAwait(false);
    string stderr = await stderrTask.ConfigureAwait(false);
    return (process.ExitCode, stdout, stderr, false);
}

/// <summary>
/// The run-analyze-ts-after-analyze ordering note (ts-extractor-investigation.md §Q1.2 caveat):
/// `analyze` rebuilds the graph from Roslyn output alone and silently drops frontend-producer
/// node kinds on its next full run. When the stored <see cref="MetaKeys.LastAnalyzed"/> is newer
/// than the stored <see cref="MetaKeys.FrontendLastAnalyzed"/> (or frontend data has never been
/// ingested at all while a C# analysis exists), this run is restoring exactly what that rebuild
/// would have dropped — informational, one line, not a warning.
/// </summary>
static string? BuildOrderingNote(IReadOnlyDictionary<string, string> existingMeta)
{
    if (!existingMeta.TryGetValue(MetaKeys.LastAnalyzed, out var csharpRaw)
        || !DateTimeOffset.TryParse(csharpRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var csharpTimestamp))
    {
        return null;
    }

    if (!existingMeta.TryGetValue(MetaKeys.FrontendLastAnalyzed, out var frontendRaw)
        || !DateTimeOffset.TryParse(frontendRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var frontendTimestamp))
    {
        return "Note: this db has C# analysis but no prior frontend data — nothing was restored, this is the first analyze-ts run.";
    }

    return csharpTimestamp > frontendTimestamp
        ? "Note: the C# side was re-analyzed more recently than the frontend — this run restores frontend call sites `analyze` would otherwise have dropped."
        : null;
}

/// <summary>
/// cross-stack-linker-investigation.md §Q3: neither `analyze` nor `analyze-ts` can write
/// CallsEndpoint edges themselves, so any change either one makes to the graph leaves the last
/// `slnmap link` run's edges reflecting an older state. `existingMeta` is read BEFORE this run's
/// own save, so the presence of <see cref="MetaKeys.LinkerLastRun"/> here means links exist and
/// are now, by definition, at least as stale as whatever this run just changed — informational,
/// one line, not a warning (matches <see cref="BuildOrderingNote"/>'s tone).
/// </summary>
static string? BuildLinkerStalenessNote(IReadOnlyDictionary<string, string> existingMeta) =>
    existingMeta.ContainsKey(MetaKeys.LinkerLastRun)
        ? "Note: cross-stack links were computed before this analysis — run 'slnmap link' to refresh them."
        : null;

/// <summary>
/// The `status` value for one producer's recorded git provenance —
/// "&lt;sha12&gt; on &lt;branch&gt; (dirty)" — with a warning appended when the repository's HEAD
/// is on another commit now. Null when nothing was recorded; when HEAD can't be read now, the
/// recorded value is shown alone.
/// </summary>
static async Task<string?> DescribeProvenanceAsync(GitProvenance? recorded, IGitReader git, string producer, Palette pal, CancellationToken cancellationToken)
{
    if (recorded is null)
    {
        return null;
    }

    var head = await git.ReadAsync(recorded.RepoRoot, includeDirty: false, cancellationToken).ConfigureAwait(false);
    return head is null || head.SameCommitAs(recorded)
        ? recorded.Describe()
        : recorded.Describe() + pal.Warn($" — HEAD is now {head.Describe()}; results may be stale, re-run 'slnmap {producer}'");
}

/// <summary>
/// Progress display on stderr that warnings can safely interleave with. Interactive terminals get
/// a single overwriting line (carriage-return rewrite); redirected/piped output (logs, CI,
/// Tee-Object) gets milestone lines only — stage changes and every 10% — because "\r" does not
/// overwrite in a capture, so per-update writes flooded captured output with thousands of
/// progress lines (issue #16, found by the first external install audit).
/// </summary>
internal sealed class ConsoleStatusLine : IProgress<AnalysisProgress>
{
    private const int Width = 70;
    private readonly object _gate = new();
    private readonly bool _redirected;
    private string? _lastStage;
    private int _lastBucket = -1;

    public ConsoleStatusLine()
        : this(Console.IsErrorRedirected)
    {
    }

    /// <summary>Test seam: the redirection decision is injected because a test runner's stderr is always redirected.</summary>
    internal ConsoleStatusLine(bool redirected) => _redirected = redirected;

    public void Report(AnalysisProgress value)
    {
        lock (_gate)
        {
            if (_redirected)
            {
                // Milestones only: the first report of each stage, then every 10% when the total
                // is known. Stages with unknown totals (Loading) print only their first report.
                int bucket = value.Total > 0 ? value.Completed * 10 / value.Total : -1;
                bool stageChanged = value.Stage != _lastStage;
                if (!stageChanged && bucket == _lastBucket)
                {
                    return;
                }

                _lastStage = value.Stage;
                _lastBucket = bucket;
                if (stageChanged || bucket > 0)
                {
                    Console.Error.WriteLine(Render(value));
                }

                return;
            }

            Console.Error.Write(('\r' + Render(value)).PadRight(Width));
        }
    }

    public void WriteLine(string message)
    {
        lock (_gate)
        {
            if (!_redirected)
            {
                Console.Error.Write('\r' + new string(' ', Width) + '\r');
            }

            Console.Error.WriteLine(message);
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            if (!_redirected)
            {
                Console.Error.WriteLine();
            }
        }
    }

    private static string Render(AnalysisProgress value)
    {
        string total = value.Total > 0 ? $"/{value.Total}" : string.Empty;
        return $"{value.Stage} {value.Completed}{total}";
    }
}
