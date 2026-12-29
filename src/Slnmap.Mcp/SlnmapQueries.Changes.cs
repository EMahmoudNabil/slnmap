using System.Globalization;
using Slnmap.Core.Graph;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>What a diff reaches: from the lines git says are different to the endpoints, the pages and the tests.</summary>
public sealed partial class SlnmapQueries
{
    private const string NotSource = "not source code";
    private const string NotInGraph = "not in the graph: new since it was built, or left out of it";
    private const string DeletedBefore = "deleted, and the graph does not have it any more";
    private const string OutsideSymbols = "changed only outside every symbol (imports, comments, top-level code)";
    private const string NoLines = "changed since the graph was built, which did not record its lines";

    private static readonly StringComparer FileComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>What changed since HEAD left <paramref name="baseRef"/>, or since the last commit, as text for an agent.</summary>
    public async Task<string> ChangesAsync(GitCommandReader git, string? baseRef = null, CancellationToken cancellationToken = default)
    {
        var (impact, problem) = await ReadChangeImpactAsync(git, baseRef, cancellationToken).ConfigureAwait(false);
        return impact is null ? problem! : impact.Describe(baseRef);
    }

    /// <summary>
    /// The same as data. The repositories are the solution's and the frontend's, which can be one. The reason
    /// instead when there is no graph, or git can compare neither of them.
    /// </summary>
    public async Task<(ChangeImpact? Impact, string? Problem)> ReadChangeImpactAsync(
        GitCommandReader git, string? baseRef = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (await NotAnalyzedAsync(cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return (null, notReady);
        }

        var repositories = new List<GitChanges>();
        var problems = new List<string>();
        foreach (string directory in await SourceDirectoriesAsync(cancellationToken).ConfigureAwait(false))
        {
            var (changes, problem) = await git.ReadChangesAsync(directory, baseRef, cancellationToken).ConfigureAwait(false);
            if (changes is null)
            {
                problems.Add(problem!);
            }
            else if (!repositories.Any(r => FileComparer.Equals(r.Root, changes.Root)))
            {
                repositories.Add(changes);
            }
        }

        return repositories.Count == 0
            ? (null, "Cannot tell what changed: " + (problems.Count > 0 ? string.Join("; ", problems.Distinct(StringComparer.Ordinal).Select(static p => p.TrimEnd('.'))) + "." : "the graph does not say where the solution is."))
            : (await ImpactOfAsync(repositories, [.. problems.Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>Where the solution and the frontend are.</summary>
    private async Task<IReadOnlyList<string>> SourceDirectoriesAsync(CancellationToken cancellationToken)
    {
        var directories = new List<string>();
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (meta.TryGetValue(MetaKeys.SolutionPath, out var solution) && Path.GetDirectoryName(solution) is { Length: > 0 } backend)
        {
            directories.Add(backend);
        }

        // A module is named by its path from the frontend's root.
        foreach (var module in await _store.GetNodesByKindAsync(NodeKind.FrontendModule, cancellationToken).ConfigureAwait(false))
        {
            if (module.FilePath is { } path && path.Replace('\\', '/').EndsWith("/" + module.Fqn, StringComparison.Ordinal))
            {
                directories.Add(path[..^(module.Fqn.Length + 1)]);
                break;
            }
        }

        return directories;
    }

    /// <summary>What these files reach. Kept apart from git, so that a diff of the past can be asked about too.</summary>
    internal async Task<ChangeImpact> ImpactOfAsync(
        IReadOnlyList<GitChanges> repositories, IReadOnlyList<string> notCompared, CancellationToken cancellationToken = default)
    {
        var found = await ChangedSymbolsAsync(repositories, cancellationToken).ConfigureAwait(false);
        var isTest = await TestCodeFilterAsync(cancellationToken).ConfigureAwait(false);
        var testMethods = await TestMethodIdsAsync(cancellationToken).ConfigureAwait(false);

        // Tests and what they share are followed apart: a changed test says nothing about the code it calls,
        // and has to stand out when nothing leads from it to the code that changed.
        var production = found.Symbols.Where(s => !isTest(s)).ToList();
        var inTests = found.Symbols.Where(isTest).ToList();
        var reached = new Dictionary<string, ReachableNode>(StringComparer.Ordinal);
        bool complete = true;
        foreach (var side in production.GroupBy(static s => IsFrontendKind(s.Kind)))
        {
            List<SymbolNode> targets = [.. side];
            var walk = await WalkImpactAsync(targets, side.Key ? FrontendImpactDepth : ImpactDepth, WalkLimits.OfADiff, cancellationToken).ConfigureAwait(false);
            complete &= !walk.Capped && walk.Impacted.Count <= WalkLimits.OfADiff.Indirect;
            var nodes = walk.Impacted.Values.Concat(targets.Select(static t => new ReachableNode(t, 0))).ToList();
            var throughBase = side.Key ? [] : await TestsThroughBaseAsync(walk.Seeds.Values, [.. walk.Impacted.Values], testMethods, cancellationToken).ConfigureAwait(false);
            AddNearest(reached, nodes.Concat(throughBase.Values.Select(static t => t.Test)));
        }

        var fromTests = new Dictionary<string, ReachableNode>(StringComparer.Ordinal);
        foreach (string[] some in inTests.Select(static t => t.Id).Chunk(TraversalStarts))
        {
            AddNearest(fromTests, await _store.TraverseAsync(some, EdgeDirection.Incoming, TestsMaxHops, WalkLimits.OfADiff.Traversal, cancellationToken).ConfigureAwait(false));
        }

        var source = new LineResolver();
        var tests = await TestFilesAsync(reached, fromTests, found.Files, isTest, testMethods, cancellationToken).ConfigureAwait(false);
        var listed = tests.Where(static t => t.Changed).Select(static t => t.File.Replace('\\', '/')).ToHashSet(FileComparer);
        return new ChangeImpact
        {
            ComparedWith = [.. repositories.Select(static r => new ComparedRepository(r.Root, r.Commit, r.Files.Count))],
            NotCompared = notCompared,
            Symbols = [.. found.Symbols
                .Select(s => found.Removed.Contains(s.Id)
                    ? new ChangedSymbol(ShortName(s), s.Kind.ToString(), s.FilePath!, null, Removed: true)
                    : new ChangedSymbol(ShortName(s), s.Kind.ToString(), s.FilePath!, NumberOf(s, source), Removed: false))
                .OrderBy(static s => s.File, StringComparer.Ordinal).ThenBy(static s => s.Line ?? int.MaxValue).ThenBy(static s => s.Name, StringComparer.Ordinal)],
            Endpoints = NearestFirst(static n => n.Kind == NodeKind.Endpoint ? n.Fqn : null),
            FrontendCalls = NearestFirst(n => n.Kind == NodeKind.FrontendCallSite && !isTest(n) ? n.Fqn : null),
            Pages = NearestFirst(RoutePageOf),
            Tests = tests,
            NotFollowed = [.. found.NotFollowed.Where(f => !(f.Reason == OutsideSymbols && listed.Contains(f.File)))], // a changed test is in the answer as itself
            Complete = complete,
            Note = _store is LiveGraphStore live ? ChangeNote.For(live.Changes, arguments: null, string.Empty) : null,
        };

        IReadOnlyList<string> NearestFirst(Func<SymbolNode, string?> nameOf) =>
            [.. reached.Values.Select(r => (Name: nameOf(r.Node), r.Depth)).Where(static r => r.Name is not null)
                .GroupBy(static r => r.Name!, static r => r.Depth, StringComparer.Ordinal)
                .OrderBy(static g => g.Min()).ThenBy(static g => g.Key, StringComparer.Ordinal).Select(static g => g.Key)];
    }

    private static int NumberOf(SymbolNode node, LineResolver source) =>
        int.TryParse(source.LineOf(node.FilePath!, node.Span?.Start ?? 0), NumberStyles.None, CultureInfo.InvariantCulture, out int line) ? line : 0;

    private static void AddNearest(Dictionary<string, ReachableNode> all, IEnumerable<ReachableNode> more)
    {
        foreach (var reached in more)
        {
            if (!all.TryGetValue(reached.Node.Id, out var known) || reached.Depth < known.Depth)
            {
                all[reached.Node.Id] = reached;
            }
        }
    }

    /// <summary>
    /// The test files among what was reached, up to <see cref="TestsMaxHops"/> away, then the ones that changed
    /// themselves or use a changed helper. C# tests are known by their attribute, or by their project when the
    /// graph has no test attribute; frontend tests by their file.
    /// </summary>
    private async Task<IReadOnlyList<ReachedTestFile>> TestFilesAsync(
        Dictionary<string, ReachableNode> reached, Dictionary<string, ReachableNode> fromTests, IReadOnlyCollection<string> changedFiles,
        Func<SymbolNode, bool> isTest, HashSet<string> testMethods, CancellationToken cancellationToken)
    {
        bool IsTestItself(SymbolNode node) =>
            node.FilePath is not null && isTest(node) && (IsFrontendKind(node.Kind) || testMethods.Count == 0 || testMethods.Contains(node.Id));

        var files = new Dictionary<string, (int? Hops, SortedSet<string> Tests)>(FileComparer);
        void Add(SymbolNode test, int? hops)
        {
            if (!files.TryGetValue(test.FilePath!, out var file))
            {
                files[test.FilePath!] = file = (hops, new SortedSet<string>(StringComparer.Ordinal));
            }

            if (test.Kind == NodeKind.Method)
            {
                file.Tests.Add(ShortName(test));
            }
        }

        foreach (var (test, hops) in reached.Values.Where(r => r.Depth <= TestsMaxHops && IsTestItself(r.Node)).OrderBy(static r => r.Depth))
        {
            Add(test, hops);
        }

        // By a changed helper of the tests: one step further than what changed itself, but no way to the code.
        foreach (var (test, hops) in fromTests.Values.Where(r => IsTestItself(r.Node) && !files.ContainsKey(r.Node.FilePath!)).OrderBy(static r => r.Depth).ToList())
        {
            Add(test, hops);
        }

        var changed = changedFiles.ToHashSet(FileComparer);
        foreach (var test in (await _store.GetNodesInFilesAsync(changedFiles, cancellationToken).ConfigureAwait(false)).Where(IsTestItself))
        {
            if (!files.ContainsKey(test.FilePath!) || files[test.FilePath!].Hops is null)
            {
                Add(test, null);
            }
        }

        // What tests share lies next to them, and is run by none.
        var shared = files.Keys.Where(static f => !HasTestName(f) && !f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToHashSet(FileComparer);
        if (shared.Count > 0)
        {
            var modules = (await _store.GetNodesInFilesAsync(shared, cancellationToken).ConfigureAwait(false)).Where(static n => n.Kind == NodeKind.FrontendModule).ToDictionary(static n => n.Id, static n => n.FilePath!, StringComparer.Ordinal);
            foreach (var import in await _store.GetEdgesAsync([.. modules.Keys], EdgeDirection.Incoming, RelationshipKind.Imports, cancellationToken).ConfigureAwait(false))
            {
                files.Remove(modules[import.TargetId]);
            }
        }

        return [.. files
            .Select(f => new ReachedTestFile(f.Key, f.Value.Hops, changed.Contains(f.Key), [.. f.Value.Tests]))
            .OrderBy(static t => t.Hops ?? int.MaxValue).ThenByDescending(static t => t.Tests.Count).ThenBy(static t => t.File, StringComparer.Ordinal)];
    }

    private static bool HasTestName(string file) =>
        file.Contains(".test.", StringComparison.OrdinalIgnoreCase) || file.Contains(".spec.", StringComparison.OrdinalIgnoreCase);
}
