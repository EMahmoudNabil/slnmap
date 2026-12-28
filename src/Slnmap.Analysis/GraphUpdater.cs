using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Slnmap.Core.Analysis;
using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Analysis;

/// <summary>What <see cref="GraphUpdater"/> found.</summary>
/// <param name="NeedsAnalysis">Why only a whole analysis can tell, or null.</param>
/// <param name="Patch">What to write; null when no file changed or <paramref name="NeedsAnalysis"/> is set.</param>
/// <param name="FilesChanged">How many files are new, edited or gone.</param>
/// <param name="FilesRead">How many files were read again: the changed ones and those that depend on them.</param>
/// <param name="EndpointsChanged">Whether an endpoint came or went, so that the frontend's calls have to be linked again.</param>
/// <param name="Stats">The counters of the updated graph; null when there is no patch.</param>
public sealed record GraphUpdate(string? NeedsAnalysis, GraphPatch? Patch, int FilesChanged, int FilesRead, bool EndpointsChanged, AnalysisStats? Stats = null)
{
    /// <summary>A file was saved while it was read, so nothing can be said yet.</summary>
    public bool TryAgain { get; init; }
}

/// <summary>
/// Brings a stored graph up to the files as they are now, reading only the changed files and the ones whose
/// meaning can depend on them. The result has to be the graph a new analysis would store, row for row; where
/// that cannot be told from the kept <see cref="ProjectSnapshot"/> it says so and changes nothing.
/// Unlike `analyze` and `watch` it neither opens MSBuild, runs generators, compiles every project nor loads the graph.
/// </summary>
public sealed class GraphUpdater
{
    private readonly IUpdatableGraphStore _store;
    private readonly AnalysisOptions _options;
    private readonly ConcurrentDictionary<string, List<DocumentResult>> _results = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<SymbolNode>> _stored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Document>> _documents = new(StringComparer.Ordinal);
    private IReadOnlyList<Disclosure>? _parts;
    private IReadOnlyList<Disclosure>? _copies;
    private IReadOnlyList<Disclosure>? _unresolved;
    private readonly ConcurrentDictionary<string, List<TextSpan>> _changedLines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Reach> _reach = new(StringComparer.Ordinal);
    private Dictionary<string, SymbolNode> _projects = [];
    private HashSet<string> _removed = [];

    private GraphUpdater(IUpdatableGraphStore store, AnalysisOptions options)
    {
        _store = store;
        _options = options;
    }

    /// <summary>Computes the difference; <see cref="IUpdatableGraphStore.ApplyAsync"/> writes it.</summary>
    public static Task<GraphUpdate> ComputeAsync(IUpdatableGraphStore store, AnalysisOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        return new GraphUpdater(store, options).ComputeAsync(cancellationToken);
    }

    private static GraphUpdate Needs(string reason) => new(reason, null, 0, 0, false);

    private static string GeneratorReason(string file) => $"a source generator may write something else for {file}";

    private async Task<GraphUpdate> ComputeAsync(CancellationToken cancellationToken)
    {
        string? lastAnalyzed = (await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault(MetaKeys.LastAnalyzed);
        if (await _store.GetProjectsAsync(cancellationToken).ConfigureAwait(false) is not { } packed || ProjectSnapshot.Unpack(packed) is not { } snapshot)
        {
            return Needs("the graph does not say how its projects are built");
        }

        if (snapshot.ChangedInput() is { } input)
        {
            return Needs($"{input} changed");
        }

        if ((await _store.GetDisclosuresAsync(DisclosureKinds.ProjectNotRestored, cancellationToken).ConfigureAwait(false)).FirstOrDefault() is { } incomplete)
        {
            return Needs($"{DisclosureKinds.ProjectNotRestoredName(incomplete.Detail)} was read without its packages");
        }

        // The files now, project by project.
        var filesOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var known = snapshot.Projects.SelectMany(static p => p.Files.Concat(p.LeftOut)).ToHashSet(ProjectSnapshot.PathComparer);
        foreach (var project in snapshot.Projects)
        {
            var added = ProjectSnapshot.FilesUnder(project.Path, snapshot.Projects.Select(static p => p.Path)).Where(f => !known.Contains(f)).ToList();
            if (added.Count > 0 && project.LeftOut.Count > 0)
            {
                return Needs($"{added[0]} is new, and {project.Name} does not take every file in its folder");
            }

            filesOf[project.Path] = [.. project.Files.Where(File.Exists), .. added];
        }

        var hashes = filesOf.Values.SelectMany(static f => f).Distinct(StringComparer.Ordinal).AsParallel().WithCancellation(cancellationToken)
            .Select(static path => (Path: path, Hash: SourceFile.HashOf(path))).Where(static f => f.Hash is not null)
            .ToDictionary(static f => f.Path, static f => f.Hash!, StringComparer.Ordinal);
        var before = await _store.GetFileHashesAsync(cancellationToken).ConfigureAwait(false);
        var changed = hashes.Where(f => before.GetValueOrDefault(f.Key) != f.Value).Select(static f => f.Key).ToHashSet(StringComparer.Ordinal);
        _removed = before.Keys.Where(p => !hashes.ContainsKey(p)).ToHashSet(StringComparer.Ordinal);
        if (changed.Count + _removed.Count == 0)
        {
            return new GraphUpdate(null, null, 0, 0, false);
        }

        if (snapshot.Projects.SelectMany(static p => p.GlobalUsings).FirstOrDefault(f => changed.Contains(f) || _removed.Contains(f)) is { } usings)
        {
            return Needs($"{usings} has global usings and changed");
        }

        var (workspace, solution) = snapshot.Open(p => filesOf[p.Path]);
        using var _ = workspace;
        _projects = solution.Projects.ToDictionary(static p => p.FilePath!, static p => SymbolNode.Create(NodeKind.Project, p.Name, p.Name, p.FilePath), StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            var compiled = filesOf[project.FilePath!].ToHashSet(StringComparer.Ordinal);
            foreach (var document in project.Documents.Where(d => compiled.Contains(d.FilePath!)))
            {
                if (!_documents.TryGetValue(document.FilePath!, out var same))
                {
                    _documents.Add(document.FilePath!, same = []);
                }

                same.Add(document);
            }
        }

        // Before the files are read: that takes most of a minute for the hundreds of a merge, and those often have one of these.
        if (await PartWithoutAnotherAsync([.. changed.Where(before.ContainsKey)], cancellationToken).ConfigureAwait(false) is { } part)
        {
            return Needs(GeneratorReason(part));
        }

        foreach (string file in changed)
        {
            if (await _documents[file][0].GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is CompilationUnitSyntax root && ProjectSnapshot.HasGlobalUsing(root))
            {
                return Needs($"{file} has global usings and changed");
            }
        }

        await CompareLinesAsync([.. changed.Where(before.ContainsKey)], cancellationToken).ConfigureAwait(false);
        if (await ReadByGeneratorAsync(changed, cancellationToken).ConfigureAwait(false) is { } generator)
        {
            return Needs(GeneratorReason(generator));
        }

        await ReadAsync(changed, cancellationToken).ConfigureAwait(false);
        var visible = new HashSet<string>(_removed, StringComparer.Ordinal);
        foreach (string file in changed)
        {
            if (!before.ContainsKey(file) || await OthersCanSeeAsync(file, cancellationToken).ConfigureAwait(false))
            {
                visible.Add(file);
            }
        }

        // A file that was not edited can declare something else too: a type in its signatures is known now, or no longer.
        for (var next = visible; next.Count > 0; visible.UnionWith(next))
        {
            var dependents = await DependentsAsync(next, cancellationToken).ConfigureAwait(false);
            dependents.UnionWith(await PartsLeftByAsync(next, cancellationToken).ConfigureAwait(false));
            await ReadAsync(dependents, cancellationToken).ConfigureAwait(false);
            next = await RedeclaredAsync(dependents.Where(f => !visible.Contains(f) && !next.Contains(f) && _results.ContainsKey(f)), cancellationToken).ConfigureAwait(false);
        }

        var patch = await DifferenceAsync(visible, solution, cancellationToken).ConfigureAwait(false);

        var records = changed.Select(SourceFile.Read).OfType<FileRecord>().ToList();
        if (records.Count != changed.Count || records.Any(r => r.ContentHash != hashes[r.Path]))
        {
            return new GraphUpdate(null, null, 0, 0, false) { TryAgain = true };
        }

        patch = patch with { Records = records, LastAnalyzed = lastAnalyzed };
        bool endpoints = patch.Nodes.Any(static n => n.Kind == NodeKind.Endpoint)
            || _stored.Values.SelectMany(static n => n).Any(n => n.Kind == NodeKind.Endpoint && patch.RemovedNodes.Contains(n.Id));
        return new GraphUpdate(null, patch, changed.Count + _removed.Count, _results.Count, endpoints, await StatsAsync(patch.Facts, hashes.Count, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Reads files that were not read yet, as a whole analysis reads them.</summary>
    private async Task ReadAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var next = files.Where(f => _documents.ContainsKey(f) && !_results.ContainsKey(f)).Distinct(StringComparer.Ordinal).ToList();
        if (next.Count == 0)
        {
            return;
        }

        var documents = next.SelectMany(f => _documents[f]).ToList();
        foreach (var project in documents.Select(static d => d.Project).DistinctBy(static p => p.Id))
        {
            await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (string file in next)
        {
            _results[file] = [];
        }

        await Parallel.ForEachAsync(documents, InParallel(cancellationToken), async (document, ct) =>
        {
            if (await DocumentWalker.AnalyzeAsync(document, _projects[document.Project.FilePath!].Id, _options, ct).ConfigureAwait(false) is { } result)
            {
                var list = _results[document.FilePath!];
                lock (list)
                {
                    list.Add(result);
                }
            }
        }).ConfigureAwait(false);
        await StoredAsync(next, cancellationToken).ConfigureAwait(false);
    }

    private static ParallelOptions InParallel(CancellationToken cancellationToken) =>
        new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = cancellationToken };

    /// <summary>The nodes the graph has of these files.</summary>
    private async Task<List<SymbolNode>> StoredAsync(IReadOnlyCollection<string> files, CancellationToken cancellationToken)
    {
        var missing = files.Where(f => !_stored.ContainsKey(f)).ToList();
        if (missing.Count > 0)
        {
            var nodes = (await _store.GetNodesInFilesAsync(missing, cancellationToken).ConfigureAwait(false)).ToLookup(static n => n.FilePath!, StringComparer.Ordinal);
            foreach (string file in missing)
            {
                _stored[file] = [.. nodes[file]];
            }
        }

        return [.. files.SelectMany(f => _stored[f])];
    }

    /// <summary>How far the changed lines of a file reach, by its text.</summary>
    private enum Reach
    {
        /// <summary>Into what other files can refer to.</summary>
        Outside,

        /// <summary>Into declarations that only the file itself can refer to.</summary>
        File,

        /// <summary>Not out of the bodies of its members.</summary>
        Bodies,
    }

    /// <summary>Finds the changed lines of files that the graph knows, and what they are part of. Nothing is compiled for it.</summary>
    private async Task CompareLinesAsync(IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        files = [.. files.Where(f => !_reach.ContainsKey(f))];
        var recorded = (await _store.GetFileLinesAsync(files, cancellationToken).ConfigureAwait(false)).ToDictionary(static r => r.Path, static r => r.Lines, StringComparer.Ordinal);
        await Parallel.ForEachAsync(files, InParallel(cancellationToken), async (file, ct) =>
        {
            var document = _documents[file][0];
            if (recorded.GetValueOrDefault(file) is not { } lines || await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) is not { } root)
            {
                return;
            }

            var text = await document.GetTextAsync(ct).ConfigureAwait(false);
            var map = LineMap.Create(lines, text.ToString());
            _changedLines[file] = [.. map.Lines().Where(static l => l.IsChanged && !string.IsNullOrWhiteSpace(l.Text)).Select(static l => new TextSpan(l.Start, l.Text.Length))];
            _reach[file] = DeclarationChanges.StayInBodies(map, root, text) ? Reach.Bodies
                : DeclarationChanges.StayInTheFile(map, root, text) ? Reach.File : Reach.Outside;
        }).ConfigureAwait(false);
    }

    /// <summary>Whether another file can refer to something of this one that is not as it was.</summary>
    private async Task<bool> OthersCanSeeAsync(string file, CancellationToken cancellationToken)
    {
        if (_reach.GetValueOrDefault(file, Reach.Outside) == Reach.Outside)
        {
            return true;
        }

        // Lines that were removed cannot be read, but what they declared would be missing now.
        var declared = await DeclaredAsync(file, cancellationToken).ConfigureAwait(false);
        return _stored[file].Any(n => n.Kind != NodeKind.Endpoint && n.Accessibility != "Private" && !declared.ContainsKey(n.Id));
    }

    /// <summary>
    /// A changed file with a partial type of which nobody wrote another part, or null: a source generator did. The
    /// graph knows those types, so only their files are looked at.
    /// </summary>
    private async Task<string?> PartWithoutAnotherAsync(IReadOnlyList<string> changed, CancellationToken cancellationToken)
    {
        var alone = (await PartsAsync(cancellationToken).ConfigureAwait(false)).GroupBy(static p => p.Detail, StringComparer.Ordinal)
            .Where(static p => !p.Skip(1).Any()).Select(static p => p.First().FilePath).ToHashSet(StringComparer.Ordinal);
        await CompareLinesAsync([.. changed.Where(alone.Contains)], cancellationToken).ConfigureAwait(false);
        return changed.Where(f => _reach.GetValueOrDefault(f, Reach.Outside) != Reach.Bodies).Concat(_removed).Where(alone.Contains).Min(StringComparer.Ordinal);
    }

    /// <summary>
    /// A changed file whose declarations a source generator reads, or null. None runs here, so what it wrote is
    /// what it wrote for the last analysis.
    /// </summary>
    private async Task<string?> ReadByGeneratorAsync(HashSet<string> changed, CancellationToken cancellationToken)
    {
        var parts = (await PartsAsync(cancellationToken).ConfigureAwait(false)).ToLookup(static p => p.Detail, static p => p.FilePath, StringComparer.Ordinal);
        foreach (string file in changed.Where(f => _reach.GetValueOrDefault(f, Reach.Outside) != Reach.Bodies).Concat(_removed))
        {
            var before = parts.Where(p => p.Contains(file, StringComparer.Ordinal)).ToList();
            var now = await PartialTypesAsync(file, cancellationToken).ConfigureAwait(false);
            if (now.Any(t => t.Attributes.Any(a => IsNew(file, a.Span))))
            {
                return file;
            }

            var types = before.Select(static p => p.Key).Union(now.Select(static t => t.Id)).ToHashSet(StringComparer.Ordinal);
            if (types.Count == 0)
            {
                continue;
            }

            // Generated code belongs to a type as a whole ([Mapper]) or to a member ([GeneratedRegex]) of one part.
            var others = new List<PartialPart>();
            foreach (string part in before.SelectMany(static p => p).Concat(now.SelectMany(static t => t.Files)).Where(f => f != file).Distinct(StringComparer.Ordinal))
            {
                others.AddRange((await PartialTypesAsync(part, cancellationToken).ConfigureAwait(false)).Where(t => types.Contains(t.Id)));
            }

            if (now.Concat(others).Any(static t => t.IsGenerated)
                && (now.Any(static t => t.Attributes.Count > 0) || others.Any(static t => t.Attributes.Any(a => a.Parent?.Parent is TypeDeclarationSyntax))
                    || (await _store.GetFactsOfFilesAsync([file], cancellationToken).ConfigureAwait(false)).AttributeUsages.Any(static u => CanAskForCode(u.AttributeFqn))))
            {
                return file;
            }
        }

        return null;

        bool IsNew(string file, TextSpan span) => !_changedLines.TryGetValue(file, out var lines) || lines.Any(span.OverlapsWith);
    }

    /// <summary>A partial type written in one file, with the attributes there that a source generator may look for.</summary>
    private sealed record PartialPart(string Id, bool IsGenerated, List<string> Files, List<AttributeSyntax> Attributes);

    private async Task<List<PartialPart>> PartialTypesAsync(string file, CancellationToken cancellationToken)
    {
        var types = new List<PartialPart>();
        foreach (var document in _documents.GetValueOrDefault(file) ?? [])
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var partial = root!.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(static t => t.Modifiers.Any(SyntaxKind.PartialKeyword)).ToList();
            if (partial.Count == 0)
            {
                continue;
            }

            var model = (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
            foreach (var declaration in partial)
            {
                var symbol = model.GetDeclaredSymbol(declaration, cancellationToken)!;
                if (SymbolFacts.TryCreateNode(symbol) is { } node)
                {
                    var paths = symbol.DeclaringSyntaxReferences.Select(static r => r.SyntaxTree.FilePath).ToList();
                    types.Add(new PartialPart(
                        node.Id, paths.Any(SymbolFacts.IsWrittenByGenerator), paths,
                        [.. declaration.DescendantNodes().OfType<AttributeSyntax>().Where(a => CanAskForCode(model.GetTypeInfo(a, cancellationToken).Type?.ToDisplayString() ?? string.Empty))]));
                }
            }
        }

        return types;
    }

    /// <summary>[GeneratedRegex], [LoggerMessage], [ObservableProperty] ...: any attribute but those known to be read at run time or by the compiler.</summary>
    private static bool CanAskForCode(string attribute) =>
        !KnownAttributes.Any(n => attribute.StartsWith(n, StringComparison.Ordinal));

    private static readonly string[] KnownAttributes =
    [
        "Microsoft.EntityFrameworkCore.", "Microsoft.AspNetCore.", "System.ComponentModel.", "System.Diagnostics.", "System.Runtime.CompilerServices.",
        "System.ObsoleteAttribute", "System.FlagsAttribute", "ModelContextProtocol.", "Xunit.", "NUnit.",
    ];

    /// <summary>The files among <paramref name="files"/> whose declarations read differently though their text is the same.</summary>
    private async Task<HashSet<string>> RedeclaredAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var redeclared = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files.ToList())
        {
            var (before, now) = await BasesAsync([file], cancellationToken).ConfigureAwait(false);
            var read = ReadIn([file]).Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
            var missing = _stored[file].Where(n => n.Kind != NodeKind.Endpoint && n.Accessibility != "Private" && !read.Contains(n.Id)).ToList();
            if (!before.SetEquals(now)
                || (missing.Count > 0 && await DeclaredAsync(file, cancellationToken).ConfigureAwait(false) is var declared && missing.Any(n => !declared.ContainsKey(n.Id))))
            {
                redeclared.Add(file);
            }
        }

        return redeclared;
    }

    /// <summary>The base types and interfaces of the types in some files: as stored, and as read now.</summary>
    private async Task<(HashSet<(string Type, string Base)> Before, HashSet<(string Type, string Base)> Now)> BasesAsync(
        IReadOnlyCollection<string> files, CancellationToken cancellationToken)
    {
        var results = files.Where(_results.ContainsKey).SelectMany(f => _results[f]).ToList();
        var now = results.SelectMany(static r => r.Edges).Where(static e => e.Kind is RelationshipKind.Inherits or RelationshipKind.Implements)
            .Select(static e => (e.SourceId, e.TargetId)).Concat(results.SelectMany(static r => r.ExternalBases).Select(static b => (b.TypeId, b.ConstructedFqn ?? b.BaseFqn))).ToHashSet();
        var types = (await StoredWithPartsAsync(files, cancellationToken).ConfigureAwait(false)).Where(static n => IsType(n.Kind)).Select(static n => n.Id).ToList();
        var before = (await _store.GetFactsOfFilesAsync(files, cancellationToken).ConfigureAwait(false)).ExternalBases.Select(static b => (b.TypeId, b.ConstructedFqn ?? b.BaseFqn)).ToHashSet();
        foreach (var kind in new[] { RelationshipKind.Inherits, RelationshipKind.Implements })
        {
            before.UnionWith((await _store.GetEdgesAsync(types, EdgeDirection.Outgoing, kind, cancellationToken).ConfigureAwait(false)).Select(static e => (e.SourceId, e.TargetId)));
        }

        return (before, now);
    }

    /// <summary>Everything a file declares, also what no walk of it creates: the properties of a record, an empty constructor.</summary>
    private async Task<Dictionary<string, SymbolNode>> DeclaredAsync(string file, CancellationToken cancellationToken)
    {
        var declared = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
        foreach (var document in _documents[file])
        {
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            foreach (var declaration in root!.DescendantNodes().Where(static n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
            {
                if (model!.GetDeclaredSymbol(declaration, cancellationToken) is INamedTypeSymbol type)
                {
                    foreach (var symbol in type.GetMembers().Prepend(type))
                    {
                        if (SymbolFacts.TryCreateNode(symbol) is { } node)
                        {
                            declared.TryAdd(node.Id, node);
                        }
                    }
                }
            }
        }

        return declared;
    }

    private IEnumerable<SymbolNode> ReadIn(IEnumerable<string> files) =>
        files.Where(_results.ContainsKey).SelectMany(f => _results[f].SelectMany(r => r.Nodes.Where(n => string.Equals(n.FilePath, f, StringComparison.Ordinal)
            || r.Disclosures.Any(d => d.Kind == DisclosureKinds.PartialType && d.Detail == n.Id))));

    /// <summary>The files that can mean something else now that the declarations of <paramref name="visible"/> changed.</summary>
    private async Task<HashSet<string>> DependentsAsync(HashSet<string> visible, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (visible.Count == 0)
        {
            return files;
        }

        var old = (await StoredWithPartsAsync(visible, cancellationToken).ConfigureAwait(false)).ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var now = ReadIn(visible).DistinctBy(static n => n.Id).ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var ids = old.Keys.Union(now.Keys).ToHashSet(StringComparer.Ordinal);
        files.UnionWith((await _store.GetReferencesToAsync(ids, cancellationToken).ConfigureAwait(false)).Select(static r => r.File));

        // A name that meant nothing: written before what it uses. Also when something of that name goes: a call that
        // fits none of several methods has the type they all return, and none when they differ.
        files.UnionWith(await FilesWithUnresolvedAsync(old.Values.Concat(now.Values), cancellationToken).ConfigureAwait(false));

        // What derives from a changed type can inherit something else, override it or implement it.
        var types = old.Values.Concat(now.Values).Where(static n => IsType(n.Kind)).Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
        var derived = await HierarchyAsync(types, EdgeDirection.Incoming, cancellationToken).ConfigureAwait(false);
        var derivedNodes = await _store.GetNodesByIdsAsync(derived, cancellationToken).ConfigureAwait(false);
        files.UnionWith(derivedNodes.Select(static n => n.FilePath).OfType<string>());

        var (basesBefore, basesNow) = await BasesAsync(visible, cancellationToken).ConfigureAwait(false);
        if (!basesNow.SetEquals(basesBefore))
        {
            // Then so can the users of those types; and whether a type has none derived from it decides some routes.
            var members = await StoredAsync([.. derivedNodes.Select(static n => n.FilePath).OfType<string>().Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
            files.UnionWith((await _store.GetReferencesToAsync([.. members.Select(static n => n.Id)], cancellationToken).ConfigureAwait(false)).Select(static r => r.File));
            var targets = basesNow.Concat(basesBefore).Select(static b => b.Item2).ToHashSet(StringComparer.Ordinal);
            targets.UnionWith(await HierarchyAsync(targets, EdgeDirection.Outgoing, cancellationToken).ConfigureAwait(false));
            files.UnionWith((await _store.GetNodesByIdsAsync(targets, cancellationToken).ConfigureAwait(false)).Select(static n => n.FilePath).OfType<string>());
        }

        var added = await DeclaredAnewAsync(visible, old, now, cancellationToken).ConfigureAwait(false);
        files.UnionWith(await ReboundByAsync(added, types, basesNow, ids, cancellationToken).ConfigureAwait(false));
        files.UnionWith(await RebindingCallsAsync([.. added.Where(static n => n.Kind == NodeKind.Method)], visible, files, cancellationToken).ConfigureAwait(false));
        files.UnionWith(await UsersOfSplitTypesAsync(visible, old, now, cancellationToken).ConfigureAwait(false));
        return files;
    }

    /// <summary>
    /// The files that name a member of a type which one project more, or one less, declares now. A part of a partial
    /// type in another project is a type of its own, without the members of the other parts, and hides them there.
    /// </summary>
    private async Task<HashSet<string>> UsersOfSplitTypesAsync(
        HashSet<string> visible, Dictionary<string, SymbolNode> old, Dictionary<string, SymbolNode> now, CancellationToken cancellationToken)
    {
        var users = new HashSet<string>(StringComparer.Ordinal);
        var projectOf = SolutionAnalysisEngine.ProjectOfFile(_projects.Values);
        var parts = await PartsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var type in old.Values.Where(static n => IsType(n.Kind) && n.FilePath is not null))
        {
            var before = parts.Concat(_copies ?? []).Where(p => p.Detail == type.Id).Select(static p => p.FilePath).Append(type.FilePath!).ToHashSet(StringComparer.Ordinal);
            var after = before.Where(f => !_removed.Contains(f) && !visible.Contains(f)).Concat(visible.Where(f => ReadIn([f]).Any(n => n.Id == type.Id))).ToList();
            if (after.Count == 0 || before.Select(projectOf).ToHashSet().SetEquals(after.Select(projectOf)))
            {
                continue;
            }

            string prefix = type.Fqn + ".";
            var members = (await StoredAsync(before, cancellationToken).ConfigureAwait(false)).Concat(now.Values)
                .Where(n => n.Fqn.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            users.UnionWith((await _store.GetReferencesToAsync([.. members.Select(static n => n.Id)], cancellationToken).ConfigureAwait(false)).Select(static r => r.File));
            users.UnionWith(await FilesWithUnresolvedAsync(members, cancellationToken).ConfigureAwait(false));
        }

        return users;
    }

    /// <summary>
    /// What others could not refer to before: symbols that are new, that became visible (or the type around them
    /// did), and those whose declaration reads differently though their identity is the same ("this", a default value).
    /// </summary>
    private async Task<List<SymbolNode>> DeclaredAnewAsync(
        HashSet<string> visible, Dictionary<string, SymbolNode> old, Dictionary<string, SymbolNode> now, CancellationToken cancellationToken)
    {
        var anew = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in visible.Where(f => _documents.ContainsKey(f) && _changedLines.ContainsKey(f)))
        {
            foreach (var document in _documents[file])
            {
                var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                foreach (var method in root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    var header = TextSpan.FromBounds(method.SpanStart, method.ParameterList.Span.End);
                    if (_changedLines[file].Any(header.OverlapsWith) && model!.GetDeclaredSymbol(method, cancellationToken) is { } symbol && SymbolFacts.TryCreateNode(symbol) is { } node)
                    {
                        anew.Add(node.Id);
                    }
                }
            }
        }

        // A file moved to another project declares the same symbols, but for others.
        var projectOf = SolutionAnalysisEngine.ProjectOfFile(_projects.Values);
        bool IsAnew(SymbolNode n) => anew.Contains(n.Id) || !old.TryGetValue(n.Id, out var before) || before.Accessibility != n.Accessibility
            || (before.FilePath is { } from && n.FilePath is { } to && from != to && projectOf(from) != projectOf(to));
        var shown = now.Values.Where(n => IsType(n.Kind) && old.ContainsKey(n.Id) && IsAnew(n)).Select(static n => n.Fqn + ".").ToList();
        return [.. now.Values.Where(n => n.Accessibility != "Private" && (IsAnew(n) || shown.Any(type => n.Fqn.StartsWith(type, StringComparison.Ordinal))))];
    }

    /// <summary>
    /// The files where a call that went to a library, or to any method when the new one is an extension method,
    /// goes to one of the <paramref name="added"/> methods now. Nothing stored tells which, so those calls are bound again.
    /// </summary>
    private async Task<HashSet<string>> RebindingCallsAsync(
        List<SymbolNode> added, HashSet<string> visible, HashSet<string> alreadyFound, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (added.Count == 0)
        {
            return files;
        }

        var names = added.Select(static n => n.Name).ToHashSet(StringComparer.Ordinal);
        var candidates = (await _store.GetFilesCallingLibraryMethodsAsync(names, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var extensions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in visible.Where(_documents.ContainsKey))
        {
            var root = await _documents[file][0].GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            extensions.UnionWith(root!.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(static m => m.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true).Select(static m => m.Identifier.ValueText));
        }

        extensions.IntersectWith(names);
        var sameName = await _store.GetNodesNamedAsync(extensions, cancellationToken).ConfigureAwait(false);
        candidates.UnionWith((await _store.GetReferencesToAsync([.. sameName.Where(static n => n.Kind == NodeKind.Method).Select(static n => n.Id)], cancellationToken).ConfigureAwait(false)).Select(static r => r.File));

        var ids = added.Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
        var rebound = new ConcurrentBag<string>();
        var toBind = candidates.Where(f => _documents.ContainsKey(f) && !_results.ContainsKey(f) && !alreadyFound.Contains(f)).ToList();
        await Parallel.ForEachAsync(toBind, InParallel(cancellationToken), async (file, ct) =>
        {
            foreach (var document in _documents[file])
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                bool rebinds = root!.DescendantNodes().OfType<SimpleNameSyntax>().Where(n => names.Contains(n.Identifier.ValueText)).Any(n =>
                {
                    var info = model!.GetSymbolInfo(n, ct);
                    return (info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols.AsEnumerable())
                        .Any(s => SymbolFacts.TryCreateNode(((s as IMethodSymbol)?.ReducedFrom ?? s).OriginalDefinition) is { } node && ids.Contains(node.Id));
                });
                if (rebinds)
                {
                    rebound.Add(file);
                    break;
                }
            }
        }).ConfigureAwait(false);

        files.UnionWith(rebound);
        return files;
    }

    /// <summary>The files where a name can mean one of the <paramref name="added"/> symbols from now on.</summary>
    private async Task<HashSet<string>> ReboundByAsync(
        List<SymbolNode> added, HashSet<string> types, HashSet<(string Type, string Base)> bases, HashSet<string> ids, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (added.Count == 0)
        {
            return files;
        }

        // A name that meant something else: a type of that name elsewhere, a member of a base or derived type, an extension method.
        var related = types.Union(bases.Select(static b => b.Base)).ToHashSet(StringComparer.Ordinal);
        related.UnionWith(await HierarchyAsync(related, EdgeDirection.Outgoing, cancellationToken).ConfigureAwait(false));
        related.UnionWith(await HierarchyAsync(types, EdgeDirection.Incoming, cancellationToken).ConfigureAwait(false));
        var relatedTypes = (await _store.GetNodesByIdsAsync(related, cancellationToken).ConfigureAwait(false)).Select(static n => n.Fqn).ToHashSet(StringComparer.Ordinal);
        var addedByName = added.ToLookup(static n => n.Name, StringComparer.Ordinal);
        var names = added.Select(static n => n.Name).ToHashSet(StringComparer.Ordinal);
        var others = (await _store.GetNodesNamedAsync(names, cancellationToken).ConfigureAwait(false)).Where(n => !ids.Contains(n.Id) && addedByName[n.Name].Any(a =>
            IsType(a.Kind) ? IsType(n.Kind)
            : !IsType(n.Kind) && (relatedTypes.Contains(OwnerOf(n)) || (FirstParameterOf(a) is { } first && (first == FirstParameterOf(n) || first == OwnerOf(n)))
                || (FirstParameterOf(n) is { } receiver && relatedTypes.Contains(receiver)))));
        files.UnionWith((await _store.GetReferencesToAsync([.. others.Select(static n => n.Id)], cancellationToken).ConfigureAwait(false)).Select(static r => r.File));
        return files;
    }

    /// <summary>The files where a name of one of these symbols could not be bound.</summary>
    private async Task<IEnumerable<string>> FilesWithUnresolvedAsync(IEnumerable<SymbolNode> symbols, CancellationToken cancellationToken)
    {
        var names = symbols.Select(static n => n.Name).ToHashSet(StringComparer.Ordinal);
        names.UnionWith([.. names.Where(static n => n.EndsWith("Attribute", StringComparison.Ordinal)).Select(static n => n[..^"Attribute".Length])]);
        _unresolved ??= await _store.GetDisclosuresAsync(DisclosureKinds.UnresolvedName, cancellationToken).ConfigureAwait(false);
        return _unresolved.Where(d => names.Contains(d.Detail)).Select(static d => d.FilePath);
    }

    private static string OwnerOf(SymbolNode member)
    {
        string path = member.Fqn.Split('(')[0];
        int dot = path.LastIndexOf('.');
        return dot < 0 ? string.Empty : path[..dot];
    }

    private static string? FirstParameterOf(SymbolNode method)
    {
        int open = method.Fqn.IndexOf('(', StringComparison.Ordinal);
        return open < 0 || method.Fqn[open + 1] == ')' ? null : method.Fqn[(open + 1)..].Split(',', ')')[0];
    }

    private async Task<HashSet<string>> HierarchyAsync(IEnumerable<string> types, EdgeDirection direction, CancellationToken cancellationToken)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        var next = types.ToList();
        while (next.Count > 0)
        {
            var found = new List<string>();
            foreach (var kind in new[] { RelationshipKind.Inherits, RelationshipKind.Implements })
            {
                foreach (var edge in await _store.GetEdgesAsync(next, direction, kind, cancellationToken).ConfigureAwait(false))
                {
                    string other = direction == EdgeDirection.Incoming ? edge.SourceId : edge.TargetId;
                    if (all.Add(other))
                    {
                        found.Add(other);
                    }
                }
            }

            next = found;
        }

        return all;
    }

    private static bool IsType(NodeKind kind) =>
        kind is NodeKind.Class or NodeKind.Struct or NodeKind.Interface or NodeKind.Record or NodeKind.Enum or NodeKind.Delegate;

    /// <summary>The other files of partial types that had a part in one of <paramref name="files"/>: that part may be the one that is gone.</summary>
    private async Task<HashSet<string>> PartsLeftByAsync(HashSet<string> files, CancellationToken cancellationToken)
    {
        var parts = await PartsAsync(cancellationToken).ConfigureAwait(false);
        var types = parts.Where(p => files.Contains(p.FilePath)).Select(static p => p.Detail).ToHashSet(StringComparer.Ordinal);
        return parts.Where(p => types.Contains(p.Detail) && !files.Contains(p.FilePath)).Select(static p => p.FilePath).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Which files had a part of which partial type.</summary>
    private async Task<IReadOnlyList<Disclosure>> PartsAsync(CancellationToken cancellationToken) =>
        _parts ??= await _store.GetDisclosuresAsync(DisclosureKinds.PartialType, cancellationToken).ConfigureAwait(false);

    /// <summary>What these files declared, also where the graph's node names another file that declares it too: a partial type, a copy in a second project.</summary>
    private async Task<List<SymbolNode>> StoredWithPartsAsync(IReadOnlyCollection<string> files, CancellationToken cancellationToken)
    {
        var nodes = await StoredAsync(files, cancellationToken).ConfigureAwait(false);
        _copies ??= await _store.GetDisclosuresAsync(DisclosureKinds.DeclaredInSeveralProjects, cancellationToken).ConfigureAwait(false);
        var elsewhere = (await PartsAsync(cancellationToken).ConfigureAwait(false)).Concat(_copies).Where(p => files.Contains(p.FilePath)).Select(static p => p.Detail);
        return [.. nodes.Concat(await _store.GetNodesByIdsAsync(elsewhere.ToHashSet(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false)).DistinctBy(static n => n.Id)];
    }

    /// <summary>
    /// The files whose reading writes the same rows as the ones read so far: the parts of a partial type, a second
    /// declaration of the same symbol, the registrations of the same route. All of them have to be read for one of
    /// them to be merged right.
    /// </summary>
    private async Task<HashSet<string>> SharingRowsAsync(CancellationToken cancellationToken)
    {
        var read = _results.Keys.Concat(_removed).ToHashSet(StringComparer.Ordinal);
        var files = _results.Values.SelectMany(static r => r).SelectMany(static r => r.OtherParts).ToHashSet(StringComparer.Ordinal);
        var now = ReadIn(_results.Keys).Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
        files.UnionWith((await _store.GetNodesByIdsAsync(now, cancellationToken).ConfigureAwait(false)).Select(static n => n.FilePath).OfType<string>());

        var stored = await StoredAsync(read, cancellationToken).ConfigureAwait(false);
        var ids = stored.Select(static n => n.Id).Concat(now).ToHashSet(StringComparer.Ordinal);
        files.UnionWith((await _store.GetDisclosuresAsync(DisclosureKinds.DeclaredInSeveralProjects, cancellationToken).ConfigureAwait(false))
            .Where(d => ids.Contains(d.Detail)).Select(static d => d.FilePath));

        var endpoints = stored.Where(static n => n.Kind == NodeKind.Endpoint).Select(static n => n.Id).ToList();
        var registrars = await _store.GetEdgesAsync(endpoints, EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
        files.UnionWith((await _store.GetNodesByIdsAsync(registrars.Select(static e => e.SourceId), cancellationToken).ConfigureAwait(false)).Select(static n => n.FilePath).OfType<string>());

        files.ExceptWith(read);
        files.RemoveWhere(f => !_documents.ContainsKey(f));
        return files;
    }

    private async Task<GraphPatch> DifferenceAsync(HashSet<string> visible, Solution solution, CancellationToken cancellationToken)
    {
        while (true)
        {
            while (await SharingRowsAsync(cancellationToken).ConfigureAwait(false) is { Count: > 0 } more)
            {
                await ReadAsync(more, cancellationToken).ConfigureAwait(false);
            }

            var read = _results.Keys.Concat(_removed).ToHashSet(StringComparer.Ordinal);
            var now = Merge();
            var oldNodes = await StoredAsync(read, cancellationToken).ConfigureAwait(false);
            var oldEdges = (await _store.GetEdgesOfFilesAsync(read, cancellationToken).ConfigureAwait(false)).DistinctBy(static e => (e.SourceId, e.TargetId, e.Kind)).ToList();
            var nowEdges = now.Edges.ToDictionary(static e => (e.SourceId, e.TargetId, e.Kind));

            // A symbol that reading its file did not create is there because another file refers to it.
            var missing = oldNodes.Where(n => !now.ContainsNode(n.Id)).ToList();
            var referred = (await _store.GetReferencesToAsync([.. missing.Select(static n => n.Id)], cancellationToken).ConfigureAwait(false))
                .Where(r => !read.Contains(r.File)).Select(static r => r.NodeId).ToHashSet(StringComparer.Ordinal);
            var kept = new Dictionary<string, SymbolNode>(StringComparer.Ordinal);
            foreach (var group in missing.Where(n => referred.Contains(n.Id) && !visible.Contains(n.FilePath!)).GroupBy(static n => n.FilePath!, StringComparer.Ordinal))
            {
                var declared = await DeclaredAsync(group.Key, cancellationToken).ConfigureAwait(false);
                foreach (var node in group)
                {
                    if (declared.TryGetValue(node.Id, out var current))
                    {
                        kept.Add(node.Id, current);
                    }
                }
            }

            var removedNodes = missing.Where(n => !kept.ContainsKey(n.Id)).Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
            var removedEdges = oldEdges.Where(e => !nowEdges.ContainsKey((e.SourceId, e.TargetId, e.Kind))
                && !(e.Kind == RelationshipKind.Contains && kept.ContainsKey(e.TargetId))).ToList();

            // The other way round: a symbol of a file that was not read may have lost the only reference that made it a node.
            var lost = removedEdges.Where(static e => e.Kind != RelationshipKind.Contains).Select(static e => e.TargetId)
                .Where(id => !now.ContainsNode(id) && !removedNodes.Contains(id) && !kept.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
            var stillReferred = (await _store.GetReferencesToAsync(lost, cancellationToken).ConfigureAwait(false)).Where(r => !read.Contains(r.File)).Select(static r => r.NodeId);
            lost.ExceptWith(stillReferred);
            var lostNodes = await _store.GetNodesByIdsAsync(lost, cancellationToken).ConfigureAwait(false);
            var toRead = lostNodes.Select(static n => n.FilePath).OfType<string>().Where(f => _documents.ContainsKey(f) && !read.Contains(f)).ToHashSet(StringComparer.Ordinal);
            if (toRead.Count > 0)
            {
                await ReadAsync(toRead, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // What a generator wrote is never read, so nothing but a reference makes it a node.
            removedNodes.UnionWith(lostNodes.Where(n => n.FilePath is null || !_documents.ContainsKey(n.FilePath)).Select(static n => n.Id));
            removedEdges.AddRange(await EmptiedProjectsAsync(solution, removedNodes, cancellationToken).ConfigureAwait(false));

            var storedNodes = (await _store.GetNodesByIdsAsync(now.Nodes.Select(static n => n.Id).Concat(kept.Keys), cancellationToken).ConfigureAwait(false)).ToDictionary(static n => n.Id, StringComparer.Ordinal);
            var nodes = now.Nodes.Concat(kept.Values).Where(n => !storedNodes.TryGetValue(n.Id, out var old)
                || (old != n && (old.FilePath is null || read.Contains(old.FilePath) || !_documents.ContainsKey(old.FilePath)))).ToList();
            var oldByKey = oldEdges.ToDictionary(static e => (e.SourceId, e.TargetId, e.Kind));
            foreach (var edge in await _store.GetEdgesAsync(
                [.. now.Nodes.Where(static n => n.Kind == NodeKind.Namespace).Select(static n => n.Id)], EdgeDirection.Incoming, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false))
            {
                oldByKey.TryAdd((edge.SourceId, edge.TargetId, edge.Kind), edge);
            }

            var edges = nowEdges.Values.Where(e => oldByKey.TryGetValue((e.SourceId, e.TargetId, e.Kind), out var old)
                ? old.Location != e.Location || old.IsImplicit != e.IsImplicit
                : e.Kind != RelationshipKind.Contains || !storedNodes.TryGetValue(e.TargetId, out var target) || target.FilePath is null || read.Contains(target.FilePath)).ToList();
            var facts = new CodeGraph();
            facts.CopyFactsFrom(now);
            return new GraphPatch
            {
                LastAnalyzed = null,
                Files = _results.Keys.ToList(),
                RemovedFiles = _removed,
                Records = [],
                Nodes = nodes,
                RemovedNodes = removedNodes,
                Edges = edges,
                RemovedEdges = removedEdges,
                Facts = facts,
                Meta = new Dictionary<string, string>(StringComparer.Ordinal),
            };
        }
    }

    /// <summary>The counters a whole analysis would have ended with.</summary>
    private async Task<AnalysisStats> StatsAsync(CodeGraph read, int files, CancellationToken cancellationToken)
    {
        async Task<int> CountAsync(string kind, bool distinct)
        {
            var details = (await _store.GetDisclosuresAsync(kind, cancellationToken).ConfigureAwait(false))
                .Where(d => !_results.ContainsKey(d.FilePath) && !_removed.Contains(d.FilePath)).Concat(read.Disclosures.Where(d => d.Kind == kind)).Select(static d => d.Detail);
            return distinct ? details.Distinct(StringComparer.Ordinal).Count() : details.Count();
        }

        return new AnalysisStats(
            _projects.Count, _results.Count, files - _results.Count,
            UnresolvedEndpoints: await CountAsync(DisclosureKinds.UnresolvedEndpoint, false).ConfigureAwait(false),
            ConventionalControllers: await CountAsync(DisclosureKinds.ConventionalController, true).ConfigureAwait(false),
            RazorPagesNotModeled: await CountAsync(DisclosureKinds.RazorPageNotModeled, true).ConfigureAwait(false),
            RazorFilesDetected: SolutionAnalysisEngine.CountRazorFiles(_projects.Keys),
            ControllerLikeClassesUnrecognized: await CountAsync(DisclosureKinds.ControllerLikeUnrecognized, true).ConfigureAwait(false),
            RouteConventionsRegistered: await CountAsync(DisclosureKinds.RouteConvention, false).ConfigureAwait(false),
            ProjectsNotRestored: 0,
            ControllersRouteAttributesUnresolved: await CountAsync(DisclosureKinds.RouteAttributesUnresolved, true).ConfigureAwait(false));
    }

    /// <summary>The rows of the files that were read, merged as a whole analysis merges them.</summary>
    private CodeGraph Merge()
    {
        var graph = new CodeGraph();
        var projectOfFile = SolutionAnalysisEngine.ProjectOfFile(_projects.Values);
        foreach (var project in _projects.Values)
        {
            graph.AddNode(project);
        }

        foreach (var result in _results.OrderBy(static r => r.Key, StringComparer.Ordinal).SelectMany(static r => r.Value))
        {
            SolutionAnalysisEngine.Merge(graph, result, projectOfFile);
        }

        return graph;
    }

    /// <summary>The namespaces a project no longer has a type in, though another one does.</summary>
    private async Task<List<RelationshipEdge>> EmptiedProjectsAsync(Solution solution, HashSet<string> removedNodes, CancellationToken cancellationToken)
    {
        var edges = new List<RelationshipEdge>();
        if (removedNodes.Count == 0 && _removed.Count == 0)
        {
            return edges;
        }

        foreach (var project in solution.Projects)
        {
            string id = _projects[project.FilePath!].Id;
            var contained = await _store.GetEdgesAsync(id, EdgeDirection.Outgoing, RelationshipKind.Contains, cancellationToken).ConfigureAwait(false);
            if (contained.Count == 0 || !_results.Keys.Concat(_removed).Any(f => f.StartsWith(Path.GetDirectoryName(project.FilePath!) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            var present = compilation!.Assembly.GlobalNamespace.GetNamespaceMembers().Where(HasType).Select(SymbolFacts.TryCreateNode).OfType<SymbolNode>().Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
            var namespaces = (await _store.GetNodesByIdsAsync(contained.Select(static e => e.TargetId), cancellationToken).ConfigureAwait(false)).Where(static n => n.Kind == NodeKind.Namespace);
            edges.AddRange(namespaces.Where(n => !present.Contains(n.Id)).Select(n => new RelationshipEdge(id, n.Id, RelationshipKind.Contains)));
        }

        return edges;

        static bool HasType(INamespaceSymbol ns) => ns.GetTypeMembers().Length > 0 || ns.GetNamespaceMembers().Any(HasType);
    }
}
