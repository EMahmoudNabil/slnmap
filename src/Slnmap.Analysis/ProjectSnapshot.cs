using System.IO.Compression;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Slnmap.Core.Freshness;

namespace Slnmap.Analysis;

/// <summary>
/// How the projects of a solution are compiled, kept with the graph: their files, references and options, and
/// what source generators wrote. Asking MSBuild takes most of the time of a small update and running the
/// generators most of the rest; with this an update reads and binds only what it needs.
/// </summary>
/// <param name="Format">Changes when a stored snapshot can no longer be read as it is meant.</param>
/// <param name="Projects">In the order the analysis takes them.</param>
/// <param name="Inputs">The files that decide all this (project files, props, restore results), with their hashes.</param>
internal sealed record ProjectSnapshot(int Format, IReadOnlyList<ProjectSnapshot.Entry> Projects, IReadOnlyDictionary<string, string> Inputs)
{
    public const int CurrentFormat = 1;

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <param name="LeftOut">The .cs files under the project's folder that it does not compile. When there are none, a new file belongs to it.</param>
    /// <param name="GlobalUsings">The files with a <c>global using</c>, which reach every other file of the project.</param>
    internal sealed record Entry(
        string Name, string AssemblyName, string Path, IReadOnlyList<string> LeftOut,
        IReadOnlyList<string> Files, IReadOnlyList<string> GlobalUsings, IReadOnlyList<GeneratedFile> Generated,
        IReadOnlyList<LibraryReference> Libraries, IReadOnlyList<ProjectLink> Links,
        int LanguageVersion, int DocumentationMode, IReadOnlyList<string> Symbols, IReadOnlyDictionary<string, string> Features,
        int OutputKind, int Nullable, bool AllowUnsafe, bool CheckOverflow, string? MainTypeName, IReadOnlyList<string> Usings);

    internal sealed record GeneratedFile(string Path, string Text);

    internal sealed record LibraryReference(string Path, IReadOnlyList<string> Aliases, bool EmbedInteropTypes);

    internal sealed record ProjectLink(string Path, IReadOnlyList<string> Aliases, bool EmbedInteropTypes);

    /// <summary>Reads it from an opened solution whose projects have been compiled (the generators have run).</summary>
    public static async Task<ProjectSnapshot> ReadAsync(IReadOnlyList<Project> projects, CancellationToken cancellationToken)
    {
        var paths = projects.Where(static p => p.FilePath is not null).ToDictionary(static p => p.Id, static p => p.FilePath!);
        var entries = new List<Entry>();
        foreach (var project in projects)
        {
            if (project.FilePath is not { } path
                || project.ParseOptions is not CSharpParseOptions parse
                || project.CompilationOptions is not CSharpCompilationOptions options)
            {
                continue;
            }

            var files = project.Documents.Select(static d => d.FilePath).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var globalUsings = new List<string>();
            foreach (var document in project.Documents)
            {
                if (document.FilePath is { } file
                    && await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is CompilationUnitSyntax root
                    && HasGlobalUsing(root))
                {
                    globalUsings.Add(file);
                }
            }

            var generated = new List<GeneratedFile>();
            foreach (var document in await project.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false))
            {
                generated.Add(new GeneratedFile(
                    document.FilePath ?? document.HintName, (await document.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString()));
            }

            var links = new List<ProjectLink>();
            foreach (var reference in project.ProjectReferences)
            {
                // A second target framework of a project is not among them; the kept one stands for it.
                string? target = paths.GetValueOrDefault(reference.ProjectId) ?? project.Solution.GetProject(reference.ProjectId)?.FilePath;
                if (target is not null)
                {
                    links.Add(new ProjectLink(target, reference.Aliases, reference.EmbedInteropTypes));
                }
            }

            entries.Add(new Entry(
                project.Name, project.AssemblyName, path, LeftOutOf(path, files, projects), files, globalUsings, generated,
                [.. project.MetadataReferences.OfType<PortableExecutableReference>().Where(static r => r.FilePath is not null)
                    .Select(static r => new LibraryReference(r.FilePath!, r.Properties.Aliases, r.Properties.EmbedInteropTypes))],
                links,
                (int)parse.SpecifiedLanguageVersion, (int)parse.DocumentationMode, [.. parse.PreprocessorSymbolNames],
                parse.Features.ToDictionary(static f => f.Key, static f => f.Value, StringComparer.Ordinal),
                (int)options.OutputKind, (int)options.NullableContextOptions, options.AllowUnsafe, options.CheckOverflow, options.MainTypeName, options.Usings));
        }

        return new ProjectSnapshot(CurrentFormat, entries, HashInputs(entries, projects.FirstOrDefault()?.Solution.FilePath));
    }

    public byte[] Pack()
    {
        using var packed = new MemoryStream();
        using (var zip = new BrotliStream(packed, CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(zip, this);
        }

        return packed.ToArray();
    }

    /// <summary>Null when it was written by a version that kept something else.</summary>
    public static ProjectSnapshot? Unpack(byte[] packed)
    {
        try
        {
            using var zip = new BrotliStream(new MemoryStream(packed), CompressionMode.Decompress);
            return JsonSerializer.Deserialize<ProjectSnapshot>(zip) is { Format: CurrentFormat } snapshot ? snapshot : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The first project file, props file or restore result that is not as it was; null when none is.</summary>
    public string? ChangedInput()
    {
        foreach (var (path, hash) in Inputs)
        {
            if ((SourceFile.HashOf(path) ?? string.Empty) != hash)
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// The solution as MSBuild gave it, with <paramref name="filesOf"/> as the files of each project. The texts are
    /// read when they are needed. What the generators wrote is there as ordinary files, so none has to run.
    /// </summary>
    public (AdhocWorkspace Workspace, Solution Solution) Open(Func<Entry, IReadOnlyList<string>> filesOf)
    {
        var ids = Projects.ToDictionary(static p => p.Path, static p => ProjectId.CreateNewId(p.Name), StringComparer.Ordinal);
        var libraries = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var infos = Projects.Select(entry =>
        {
            var id = ids[entry.Path];
            var documents = filesOf(entry).Select(file => DocumentInfo.Create(
                DocumentId.CreateNewId(id), Path.GetFileName(file), loader: MigrationModel.LoaderFor(file), filePath: file));
            var generated = entry.Generated.Select(file => DocumentInfo.Create(
                DocumentId.CreateNewId(id), Path.GetFileName(file.Path),
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(file.Text), VersionStamp.Default)), filePath: file.Path));
            return ProjectInfo.Create(
                id, VersionStamp.Default, entry.Name, entry.AssemblyName, LanguageNames.CSharp, entry.Path,
                compilationOptions: new CSharpCompilationOptions(
                    (OutputKind)entry.OutputKind, mainTypeName: entry.MainTypeName, usings: entry.Usings, checkOverflow: entry.CheckOverflow,
                    allowUnsafe: entry.AllowUnsafe, nullableContextOptions: (NullableContextOptions)entry.Nullable),
                parseOptions: new CSharpParseOptions((LanguageVersion)entry.LanguageVersion, (DocumentationMode)entry.DocumentationMode, SourceCodeKind.Regular, entry.Symbols)
                    .WithFeatures(entry.Features),
                documents: documents.Concat(generated),
                projectReferences: entry.Links.Where(l => ids.ContainsKey(l.Path)).Select(l => new ProjectReference(ids[l.Path], [.. l.Aliases], l.EmbedInteropTypes)),
                metadataReferences: entry.Libraries.Where(static l => File.Exists(l.Path)).Select(l =>
                {
                    string key = $"{l.Path}|{string.Join(',', l.Aliases)}|{l.EmbedInteropTypes}";
                    if (!libraries.TryGetValue(key, out var reference))
                    {
                        reference = MetadataReference.CreateFromFile(l.Path, new MetadataReferenceProperties(aliases: [.. l.Aliases], embedInteropTypes: l.EmbedInteropTypes));
                        libraries.Add(key, reference);
                    }

                    return reference;
                }));
        }).ToList();
        var workspace = new AdhocWorkspace(MefHostServices.DefaultHost);
        return (workspace, workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Default, projects: infos)));
    }

    public static bool HasGlobalUsing(CompilationUnitSyntax root) => root.Usings.Any(static u => u.GlobalKeyword.RawKind != 0);

    /// <summary>The .cs files under a project's folder that are not build output and not another project's.</summary>
    public static IEnumerable<string> FilesUnder(string projectPath, IEnumerable<string> allProjects)
    {
        string folder = FolderOf(projectPath);
        var inner = allProjects.Select(FolderOf).Where(f => f.Length > folder.Length && f.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).ToList();
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out string? next))
        {
            foreach (string child in Directory.EnumerateDirectories(next))
            {
                string name = Path.GetFileName(child);
                if (name is not ("bin" or "obj") && name[0] != '.' && !inner.Contains(child + Path.DirectorySeparatorChar, StringComparer.OrdinalIgnoreCase))
                {
                    pending.Push(child);
                }
            }

            foreach (string file in Directory.EnumerateFiles(next, "*.cs"))
            {
                yield return file;
            }
        }
    }

    private static string FolderOf(string projectPath) => Path.GetDirectoryName(projectPath) + Path.DirectorySeparatorChar;

    private static List<string> LeftOutOf(string path, IReadOnlyList<string> files, IReadOnlyList<Project> projects)
    {
        var known = files.ToHashSet(PathComparer);
        return Directory.Exists(Path.GetDirectoryName(path))
            ? [.. FilesUnder(path, projects.Select(static p => p.FilePath).OfType<string>()).Where(f => !known.Contains(f))]
            : [];
    }

    private static Dictionary<string, string> HashInputs(IReadOnlyList<Entry> entries, string? solutionPath)
    {
        string[] shared = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config", "NuGet.Config"];
        var inputs = new SortedSet<string>(StringComparer.Ordinal);
        string root = Path.GetDirectoryName(solutionPath) ?? "?";
        if (solutionPath is not null)
        {
            inputs.Add(solutionPath);
        }

        foreach (var entry in entries)
        {
            inputs.Add(entry.Path);
            inputs.Add(Path.Combine(Path.GetDirectoryName(entry.Path)!, "obj", "project.assets.json"));
            for (string? folder = Path.GetDirectoryName(entry.Path); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                inputs.UnionWith(shared.Select(name => Path.Combine(folder, name)).Where(p => folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) || File.Exists(p)));
            }
        }

        // One that is not there is kept too: it counts as a change when it appears.
        return inputs.ToDictionary(static p => p, static p => SourceFile.HashOf(p) ?? string.Empty, StringComparer.Ordinal);
    }
}
