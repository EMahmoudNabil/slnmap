using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Enumeration;
using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>What happened to a file after the graph was built.</summary>
public enum SourceChangeKind
{
    Edited,
    New,
    Deleted,
}

/// <summary>A file that is not what the graph was built from.</summary>
public sealed class ChangedSource
{
    private readonly Lazy<LineMap?> _lines;

    internal ChangedSource(string path, SourceChangeKind kind, Func<LineMap?> lines)
    {
        Path = path;
        Kind = kind;
        _lines = new Lazy<LineMap?>(lines);
    }

    public string Path { get; }

    public SourceChangeKind Kind { get; }

    /// <summary>Where the recorded lines are now; null for a deleted file, and for a graph built before lines were recorded.</summary>
    public LineMap? Lines => _lines.Value;
}

/// <summary>The files that changed after the graph was built, by path.</summary>
/// <param name="Files">Empty when the graph describes the files as they are.</param>
/// <param name="BackendChecked">False when the C# files could not be compared (none recorded, or none of them on this machine).</param>
/// <param name="FrontendChecked">The same for the frontend's files.</param>
public sealed record SourceChanges(IReadOnlyDictionary<string, ChangedSource> Files, bool BackendChecked, bool FrontendChecked)
{
    public static readonly SourceChanges Unknown = new(new Dictionary<string, ChangedSource>(), false, false);
}

/// <summary>
/// Compares the files on disk with the ones the graph was built from. An agent edits files while it asks
/// about them, and commits later or never, so the commit alone (<see cref="GitHeadCache"/>) says nothing.
/// A call lists the folders, which gives the time and size of every file in them; a file is read again only
/// when those moved, and compared by content, so a checkout that comes back to the same text reports nothing.
/// </summary>
public sealed class SourceChangeReader
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> FoldersWithoutSource = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "build", "out", "coverage",
    };

    private static readonly HashSet<string> FrontendExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".tsx", ".js", ".jsx", ".mts", ".cts", ".mjs", ".cjs",
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Baseline? _baseline;

    /// <summary>The files that differ now. Never throws for what is on disk; the store's own failures escape.</summary>
    public async Task<SourceChanges> ReadAsync(IGraphStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var meta = await store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
            string build = BuildOf(meta);
            if (_baseline?.Build != build)
            {
                _baseline = await Baseline.ReadAsync(store, meta, build, cancellationToken).ConfigureAwait(false);
            }

            return await Task.Run(() => _baseline.Compare(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The graph the last look compared the files with; null before the first.</summary>
    internal string? Build => _baseline?.Build;

    internal static string BuildOf(IReadOnlyDictionary<string, string> meta) =>
        $"{meta.GetValueOrDefault(MetaKeys.LastAnalyzed)}|{meta.GetValueOrDefault(MetaKeys.FrontendLastAnalyzed)}";

    private static bool IsFrontend(string path) => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>A file or folder as its folder lists it.</summary>
    private readonly record struct Entry(string Name, bool IsFolder, bool IsLink, DateTime Written, DateTime Created, long Length)
    {
        public DateTime Newest => Created > Written ? Created : Written;
    }

    /// <summary>A file the graph was built from, and what the last look found.</summary>
    private sealed class KnownFile(string path, string? hash)
    {
        public string Path { get; } = path;

        /// <summary>Null when the graph did not record it (a frontend file in an older graph).</summary>
        public string? Hash { get; } = hash;

        public (DateTime Written, long Length)? Seen { get; set; }

        public ChangedSource? Change { get; set; }
    }

    private sealed class KnownFolder(string path, bool isFrontend)
    {
        public string Path { get; } = path;

        public bool IsFrontend { get; } = isFrontend;

        /// <summary>Whether a new source file in it is part of the solution or the frontend.</summary>
        public bool TakesNewFiles { get; set; }

        public Dictionary<string, KnownFile> Files { get; } = new(PathComparer);

        /// <summary>Files that were here at the first look, are older than the graph and not in it: left out of the project.</summary>
        public HashSet<string>? LeftOut { get; set; }
    }

    /// <summary>The state of the files when the graph was built, and what was already found out about each since.</summary>
    private sealed class Baseline
    {
        private readonly Dictionary<string, KnownFolder> _folders = new(PathComparer);
        private readonly ConcurrentDictionary<string, (DateTime Written, long Length, ChangedSource Change)> _added = new(PathComparer);
        private readonly IGraphStore _store;
        private readonly DateTime _backendBuilt;
        private readonly DateTime _frontendBuilt;

        private Baseline(IGraphStore store, string build, DateTime backendBuilt, DateTime frontendBuilt)
        {
            _store = store;
            Build = build;
            _backendBuilt = backendBuilt;
            _frontendBuilt = frontendBuilt;
        }

        public string Build { get; }

        public static async Task<Baseline> ReadAsync(
            IGraphStore store, IReadOnlyDictionary<string, string> meta, string build, CancellationToken cancellationToken)
        {
            // The files are read when a run starts and the time is written when it ends, so a graph that
            // recorded its start also notices an edit made while it was being built.
            var baseline = new Baseline(
                store,
                build,
                TimeOf(meta, MetaKeys.SourcesReadAt) ?? TimeOf(meta, MetaKeys.LastAnalyzed) ?? DateTime.MaxValue,
                TimeOf(meta, MetaKeys.FrontendSourcesReadAt) ?? TimeOf(meta, MetaKeys.FrontendLastAnalyzed) ?? DateTime.MaxValue);

            var hashes = (await store.GetSourceFilesAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(static f => f.Path, static f => (string?)f.ContentHash, StringComparer.Ordinal);
            var frontendRoots = new HashSet<string>(PathComparer);
            foreach (var module in await store.GetNodesByKindAsync(NodeKind.FrontendModule, cancellationToken).ConfigureAwait(false))
            {
                if (module.FilePath is not { } path)
                {
                    continue;
                }

                hashes.TryAdd(path, null);

                // A module is named by its path from the frontend's root.
                if (path.Replace('\\', '/').EndsWith("/" + module.Fqn, StringComparison.Ordinal))
                {
                    frontendRoots.Add(path[..^(module.Fqn.Length + 1)]);
                }
            }

            // A new C# file belongs to the project whose folder it is in. A solution can also compile files from
            // elsewhere (a linked file, one a package brings), and what appears next to those is nobody's.
            var projects = (await store.GetNodesByKindAsync(NodeKind.Project, cancellationToken).ConfigureAwait(false))
                .Select(static p => p.FilePath).OfType<string>().Select(FolderOf).ToHashSet(PathComparer);
            foreach (var side in hashes.GroupBy(static f => IsFrontend(f.Key)))
            {
                baseline.AddFolders([.. side.Select(static f => new KnownFile(f.Key, f.Value))], side.Key ? frontendRoots : projects, side.Key);
            }

            return baseline;
        }

        public SourceChanges Compare(CancellationToken cancellationToken)
        {
            var changes = new ConcurrentDictionary<string, ChangedSource>(StringComparer.Ordinal);
            int[] missing = [0, 0], total = [0, 0];
            Parallel.ForEach(_folders.Values.ToArray(), new ParallelOptions { CancellationToken = cancellationToken }, folder =>
            {
                int side = folder.IsFrontend ? 1 : 0;
                var entries = List(folder.Path);
                int found = CompareFiles(folder, entries, changes);
                Interlocked.Add(ref total[side], folder.Files.Count);
                Interlocked.Add(ref missing[side], folder.Files.Count - found);
                AddNewFiles(folder, entries, changes);
            });

            // A graph read on another machine, or after its folder moved: nothing here can be compared.
            bool backend = total[0] > 0 && missing[0] * 2 < total[0];
            bool frontend = total[1] > 0 && missing[1] * 2 < total[1];
            return new SourceChanges(
                changes.Where(c => IsFrontend(c.Key) ? frontend : backend).ToDictionary(static c => c.Key, static c => c.Value, StringComparer.Ordinal),
                backend,
                frontend);
        }

        private DateTime BuiltOf(bool frontend) => frontend ? _frontendBuilt : _backendBuilt;

        /// <summary>Compares the files the graph knows in one folder; returns how many of them are there.</summary>
        private int CompareFiles(KnownFolder folder, List<Entry> entries, ConcurrentDictionary<string, ChangedSource> changes)
        {
            if (folder.Files.Count == 0)
            {
                return 0;
            }

            var built = BuiltOf(folder.IsFrontend);
            bool first = folder.LeftOut is null;

            // A file moved in over an old one keeps its own, older time; the folder's time tells, which is
            // asked once. From then on any difference from the last look counts, older or newer.
            bool movedIn = first && WrittenAt(folder.Path) > built;
            var there = new HashSet<string>(PathComparer);
            foreach (var entry in entries)
            {
                if (entry.IsFolder || !folder.Files.TryGetValue(entry.Name, out var file))
                {
                    continue;
                }

                there.Add(entry.Name);
                var seen = (entry.Written, entry.Length);
                if (file.Seen != seen)
                {
                    bool suspect = movedIn || file.Seen is not null || entry.Written > built;
                    bool same = !suspect || (file.Hash is null
                        ? entry.Written <= built
                        : string.Equals(SourceFile.HashOf(file.Path), file.Hash, StringComparison.Ordinal));
                    file.Change = same ? null : new ChangedSource(file.Path, SourceChangeKind.Edited, () => MapOf(file.Path));
                    file.Seen = seen;
                }

                if (file.Change is { } change)
                {
                    changes[file.Path] = change;
                }
            }

            foreach (var (name, file) in folder.Files)
            {
                if (!there.Contains(name))
                {
                    changes[file.Path] = new ChangedSource(file.Path, SourceChangeKind.Deleted, static () => null);
                }
            }

            return there.Count;
        }

        private void AddNewFiles(KnownFolder folder, List<Entry> entries, ConcurrentDictionary<string, ChangedSource> changes)
        {
            var built = BuiltOf(folder.IsFrontend);
            bool first = folder.LeftOut is null;
            folder.LeftOut ??= new HashSet<string>(PathComparer);
            if (!folder.TakesNewFiles)
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (entry.IsFolder)
                {
                    AddNewFolder(Path.Join(folder.Path, entry.Name), entry, folder.IsFrontend, changes);
                }
                else if (IsSource(entry.Name, folder.IsFrontend) && !folder.Files.ContainsKey(entry.Name))
                {
                    if (entry.Newest > built || (!first && !folder.LeftOut.Contains(entry.Name)))
                    {
                        AddNewFile(Path.Join(folder.Path, entry.Name), entry, changes);
                    }
                    else
                    {
                        folder.LeftOut.Add(entry.Name);
                    }
                }
            }
        }

        /// <summary>Walks a folder the graph has no file of, when something was put in it since.</summary>
        private void AddNewFolder(string path, Entry folder, bool frontend, ConcurrentDictionary<string, ChangedSource> changes)
        {
            if (folder.Newest <= BuiltOf(frontend) || folder.IsLink || folder.Name.StartsWith('.')
                || FoldersWithoutSource.Contains(folder.Name) || _folders.ContainsKey(path))
            {
                return;
            }

            foreach (var entry in List(path))
            {
                if (entry.IsFolder)
                {
                    AddNewFolder(Path.Join(path, entry.Name), entry, frontend, changes);
                }
                else if (IsSource(entry.Name, frontend) && entry.Newest > BuiltOf(frontend))
                {
                    AddNewFile(Path.Join(path, entry.Name), entry, changes);
                }
            }
        }

        private void AddNewFile(string path, Entry entry, ConcurrentDictionary<string, ChangedSource> changes)
        {
            if (!_added.TryGetValue(path, out var added) || added.Written != entry.Written || added.Length != entry.Length)
            {
                var change = new ChangedSource(path, SourceChangeKind.New, () => TextOf(path) is { } text ? LineMap.Create([], text) : null);
                _added[path] = added = (entry.Written, entry.Length, change);
            }

            changes[path] = added.Change;
        }

        private LineMap? MapOf(string path)
        {
            // Blocking inside Lazy: a local read of one row, with no context to come back to.
            var recorded = _store.GetFileLinesAsync([path]).GetAwaiter().GetResult();
            return recorded.Count > 0 && recorded[0].Lines is { } lines && TextOf(path) is { } text ? LineMap.Create(lines, text) : null;
        }

        /// <summary>The folders of the files of one side, each up to the root it is under.</summary>
        private void AddFolders(IReadOnlyList<KnownFile> files, HashSet<string> roots, bool frontend)
        {
            foreach (var file in files)
            {
                // What a build writes changes on every build, some of it with the commit in it; nobody edits it.
                string folder = FolderOf(file.Path);
                if (!folder.Split('/', '\\').Any(static part => part.Equals("obj", StringComparison.OrdinalIgnoreCase) || part.Equals("bin", StringComparison.OrdinalIgnoreCase)))
                {
                    FolderAt(folder, frontend).Files[Path.GetFileName(file.Path)] = file;
                }
            }

            foreach (string folder in _folders.Values.Where(f => f.IsFrontend == frontend).Select(static f => f.Path).ToList())
            {
                var way = new List<string>();
                for (string at = folder; at.Length > 0; at = FolderOf(at))
                {
                    way.Add(at);
                    if (roots.Contains(at))
                    {
                        way.ForEach(f => FolderAt(f, frontend).TakesNewFiles = true);
                        break;
                    }
                }
            }
        }

        private KnownFolder FolderAt(string path, bool frontend)
        {
            if (!_folders.TryGetValue(path, out var folder))
            {
                _folders[path] = folder = new KnownFolder(path, frontend);
            }

            return folder;
        }

        private static bool IsSource(string name, bool frontend) =>
            frontend ? FrontendExtensions.Contains(Path.GetExtension(name)) : name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

        private static string FolderOf(string path) => Path.GetDirectoryName(path) ?? string.Empty;

        /// <summary>What is in a folder; nothing when it is gone or cannot be read.</summary>
        private static List<Entry> List(string folder)
        {
            try
            {
                return [.. new FileSystemEnumerable<Entry>(
                    folder,
                    static (ref FileSystemEntry e) => new Entry(
                        e.FileName.ToString(), e.IsDirectory, (e.Attributes & FileAttributes.ReparsePoint) != 0,
                        e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime, e.IsDirectory ? 0 : e.Length),
                    new EnumerationOptions { AttributesToSkip = 0 })];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        private static string? TextOf(string path)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static DateTime WrittenAt(string folder)
        {
            try
            {
                return Directory.GetLastWriteTimeUtc(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return DateTime.MinValue;
            }
        }

        private static DateTime? TimeOf(IReadOnlyDictionary<string, string> meta, string key) =>
            meta.TryGetValue(key, out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? time.UtcDateTime
                : null;
    }
}
