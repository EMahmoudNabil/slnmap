using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// What <c>explain</c> adds around one member: the code of the helpers it calls, every endpoint of a
/// feature with its checks, how an entity is stored, and the way from an HTTP call to the page.
/// </summary>
public sealed class ExplainSliceTests : IDisposable
{
    private const string Files = """
        namespace App;
        public class FileEndpoints
        {
            public void Map(WebApplication app)
            {
                var group = app.MapGroup("/api/files")
                    .RequireAuthorization(); // everyone signs in
                group.MapGet("/{id}", Get);
                group.MapDelete("/{id}", Delete);
            }
            public Task<int> Get(ISender sender, GetFile query) => sender.Send(query);
            public Task<int> Delete(ISender sender, DeleteFile command) => sender.Send(command);
        }
        public record GetFile(int Id) : IRequest<int>;
        public class GetFileHandler : IRequestHandler<GetFile, int>
        {
            public async Task<int> Handle(GetFile request)
            {
                var file = await _db.Files.FirstOrDefaultAsync(f =>
                    f.Id == request.Id &&
                    f.Tenant == _user.Tenant);
                return file.Id;
            }
        }
        [Authorize("files.delete")]
        public record DeleteFile(int Id) : IRequest<int>;
        public class DeleteFileHandler : IRequestHandler<DeleteFile, int>
        {
            public async Task<int> Handle(DeleteFile request)
            {
                FileGuards.EnsureOpen(request.Id);
                await Long.RunAsync();
                return await _db.SaveAsync();
            }
        }
        public static class FileGuards
        {
            public const string ClosedKey = "files.closed";
            public static void EnsureOpen(int id)
            {
                if (IsClosed(id)) throw new InvalidOperationException(ClosedKey);
            }
            private static bool IsClosed(int id) => id == 0;
        }
        public interface IDb
        {
            Task<int> SaveAsync();
            DbSet<StoredFile> Files { get; }
            DbSet<FileNote> Notes { get; }
        }
        public class FileNote
        {
            public int StoredFileId { get; set; }
            public StoredFile File { get; set; }
        }
        public class FileNoteDto
        {
            public int StoredFileId { get; set; } // sent, not stored
        }
        public class StoredFile
        {
            public int Id { get; set; }
        }
        public class StoredFileConfiguration : IEntityTypeConfiguration<StoredFile>
        {
            public void Configure(EntityTypeBuilder<StoredFile> builder) => builder.HasQueryFilter(f => !f.IsDeleted);
        }
        public class AuditStep<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
        {
            public async Task<TResponse> Handle(TRequest message)
            {
                var attribute = typeof(TRequest).GetCustomAttribute<AuthorizeAttribute>();
                if (!_user.HasPermission(attribute.Permission))
                {
                    throw new ForbiddenAccessException();
                }
                return await next(message);
            }
        }
        """;

    private string _files = Files.ReplaceLineEndings("\n");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-explain-slices", Guid.NewGuid().ToString("N"));

    private string AppFile => Path.Combine(_directory, "App", "Files.cs").Replace('\\', '/');

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task ShortHelpers_ComeWithTheirCodeAndConstants_LongOnesWithTheirLength()
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        string result = await test.Queries.ExplainAsync("DELETE /api/files/{id}");

        Assert.Contains($"Calls FileGuards.EnsureOpen — {AppFile}:39", result, StringComparison.Ordinal);
        Assert.Contains("if (IsClosed(id)) throw new InvalidOperationException(ClosedKey);", result, StringComparison.Ordinal);
        Assert.Contains($"EnsureOpen calls FileGuards.IsClosed — {AppFile}:43", result, StringComparison.Ordinal);
        Assert.Contains("private static bool IsClosed(int id) => id == 0;", result, StringComparison.Ordinal);
        Assert.Contains("FileGuards.ClosedKey", result, StringComparison.Ordinal);
        Assert.Contains("\"files.closed\"", result, StringComparison.Ordinal);
        Assert.Contains("Also calls (2):", result, StringComparison.Ordinal);
        Assert.Contains("  Long.RunAsync — ", result, StringComparison.Ordinal);
        Assert.Contains("(43 lines)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("step 20", result, StringComparison.Ordinal);

        // Nothing runs behind a declaration without a body, so it is named and not shown.
        Assert.Contains("  IDb.SaveAsync — ", result, StringComparison.Ordinal);
        Assert.Contains("Around every request: AuditStep", result.Split('\n').Select(static l => l.TrimEnd('\r')));
    }

    [Theory]
    [InlineData("/api/files/*")]
    [InlineData("/api/files")]
    [InlineData("FileEndpoints")]
    public async Task Feature_ShowsEveryEndpointWithItsAttributesAndChecks(string target)
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        string result = await test.Queries.ExplainAsync(target);

        Assert.StartsWith("2 endpoints under ", result, StringComparison.Ordinal);
        Assert.Contains($"Group — {AppFile}:6 | var group = app.MapGroup(\"/api/files\").RequireAuthorization();", result, StringComparison.Ordinal);
        Assert.Contains($"  GetFile — {AppFile}:14 | no attribute", result, StringComparison.Ordinal);
        Assert.Contains($"  DeleteFile — {AppFile}:26 | [Authorize(\"files.delete\")]", result, StringComparison.Ordinal);
        Assert.Contains("    31 | FileGuards.EnsureOpen(request.Id)", result, StringComparison.Ordinal);

        // The rule behind the call, once for all endpoints, and the value it names.
        Assert.Contains($"Check FileGuards.EnsureOpen — {AppFile}:39", result, StringComparison.Ordinal);
        Assert.Contains($"EnsureOpen calls FileGuards.IsClosed — {AppFile}:43", result, StringComparison.Ordinal);
        Assert.Contains("  FileGuards.ClosedKey — ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Long.RunAsync", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Feature_ShowsAConditionOverSeveralLinesWhole()
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        string result = await test.Queries.ExplainAsync("/api/files/*");

        // Without its last line the tenant check would look like it is missing.
        Assert.Contains("    19 | var file = await _db.Files.FirstOrDefaultAsync(f => f.Id == request.Id && f.Tenant == _user.Tenant)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("return file.Id;", result, StringComparison.Ordinal);
        Assert.Contains("before calling a check missing", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entity_ShowsHowItIsStored()
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        string result = await test.Queries.ExplainAsync("StoredFile");

        Assert.Contains("public int Id { get; set; }", result, StringComparison.Ordinal);
        Assert.Contains($"Stored by StoredFileConfiguration — {AppFile}:", result, StringComparison.Ordinal);
        Assert.Contains("builder.HasQueryFilter(f => !f.IsDeleted)", result, StringComparison.Ordinal);
        Assert.Contains($"Read and written through IDb.Files — {AppFile}:", result, StringComparison.Ordinal);

        // The entity that points to it, and not the DTO with the same key.
        Assert.Contains("Entities that point to it (1):", result, StringComparison.Ordinal);
        Assert.Contains($"  FileNote: StoredFileId, File — {AppFile}:", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entity_SaysWhatADeleteDoesToTheOnesThatPointToIt()
    {
        AddNoteConfiguration();
        await using var test = await TestGraph.CreateAsync(FileGraph(noteConfiguration: true));

        string result = await test.Queries.ExplainAsync("StoredFile");

        Assert.Contains("Rules of the database: every query is filtered by !f.IsDeleted", result, StringComparison.Ordinal);
        Assert.Matches(@"  FileNote: StoredFileId, File — \S+ -> Restrict\r?\n", result);
        Assert.Contains("On delete: Restrict = its delete fails while one is there.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entity_TakesItsKeysFromTheLastMigration()
    {
        AddNoteConfiguration();
        var graph = FileGraph(noteConfiguration: true);
        AddSnapshot(graph, """
            modelBuilder.Entity("App.StoredFile", b => { b.HasIndex("Path").IsUnique(); });
            modelBuilder.Entity("App.FileNote", b =>
                {
                    b.HasOne("App.StoredFile", "File").WithMany().HasForeignKey("StoredFileId").OnDelete(DeleteBehavior.Cascade);
                });
            modelBuilder.Entity("App.FileShare", b => { b.HasOne("App.StoredFile", null).WithMany().HasForeignKey("SharedId"); });
            """);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("StoredFile");

        Assert.Contains("Rules of the database: unique (Path); every query is filtered by !f.IsDeleted", result, StringComparison.Ordinal);
        Assert.Contains("Entities that point to it (2):", result, StringComparison.Ordinal);
        Assert.Matches(@"  FileNote: StoredFileId, File — \S+ -> Cascade in the last migration, Restrict written\r?\n", result);

        // A key without a property in the code: only the migration knows it.
        Assert.Matches(@"  FileShare: SharedId -> ClientSetNull\r?\n", result);
        Assert.Contains("from the last migration (AppSnapshot — ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entity_DoesNotTakeANameForAKey()
    {
        var graph = FileGraph();
        AddSnapshot(graph, """
            modelBuilder.Entity("App.StoredFile", b => { });
            modelBuilder.Entity("App.FileNote", b => { b.HasOne("App.OtherFile", "File").WithMany().HasForeignKey("StoredFileId"); });
            """);
        await using var test = await TestGraph.CreateAsync(graph);

        Assert.DoesNotContain("Entities that point to it", await test.Queries.ExplainAsync("StoredFile"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DELETE /api/files/{id}")]
    [InlineData("/api/files/*")]
    public async Task AWrite_ComesWithTheRulesOfItsEntityAndTheStatusOfWhatItThrows(string target)
    {
        var graph = FileGraph(writes: true);
        AddExceptionHandler(graph);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync(target);

        Assert.Contains("Rules of the entities it writes (1); explain of an entity adds what its delete does to others:", result, StringComparison.Ordinal);
        Assert.Contains($"  StoredFile — {AppFile}:", result, StringComparison.Ordinal);
        Assert.Contains(": every query is filtered by !f.IsDeleted", result, StringComparison.Ordinal);

        // Thrown by the helper and by the step around every request; the base of an exception counts for it.
        Assert.Matches(@"HTTP status of what is thrown, from Errors — \S+: ForbiddenAccessException 403; no case for InvalidOperationException\r?\n", result);
    }

    [Fact]
    public async Task AWrittenEntityWithoutRules_IsNamedAsSuch()
    {
        _files = _files.Replace("=> builder.HasQueryFilter(f => !f.IsDeleted);", "=> builder.HasKey(f => f.Id);", StringComparison.Ordinal);
        await using var test = await TestGraph.CreateAsync(FileGraph(writes: true));

        Assert.Contains(
            "Rules of the entities it writes: no unique index, row version, check or filter found for StoredFile.",
            await test.Queries.ExplainAsync("DELETE /api/files/{id}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMethodTooLongToShow_ComesWithWhatItRefuses()
    {
        var graph = FileGraph(longCode: "    if (file.IsLocked)\n    {\n        throw new ConflictException(\"locked\");\n    }");
        AddExceptionHandler(graph);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("DELETE /api/files/{id}");

        Assert.Contains("(47 lines)" + Environment.NewLine + "    43 | if (file.IsLocked) throw new ConflictException(\"locked\")", result, StringComparison.Ordinal);
        Assert.DoesNotContain("step 20", result, StringComparison.Ordinal);

        Assert.Contains(": ConflictException 409, ForbiddenAccessException 403; no case for InvalidOperationException", result, StringComparison.Ordinal);

        // A method that is no request: what it throws counts, the step around every request does not.
        string method = await test.Queries.ExplainAsync("Long.RunAsync");
        Assert.Matches(@"HTTP status of what is thrown, from Errors — \S+: ConflictException 409\r?\n", method);
    }

    [Fact]
    public async Task AMethodThatUsesTheSameThings_IsNamed_AndOneThatOnlySharesTheCommonOnesIsNot()
    {
        var graph = FileGraph();
        SymbolNode Method(string fqn, NodeKind kind = NodeKind.Method)
        {
            var node = SymbolNode.Create(kind, fqn.Split('(')[0].Split('.')[^1], fqn, AppFile, new SourceSpan(0, 1));
            graph.AddNode(node);
            return node;
        }

        var approve = Method("App.Closing.Approve()");
        var reject = Method("App.Closing.Reject()");
        var part = Method("App.Closing.Part()");
        var other = Method("App.Billing.Pay()");
        var used = Enumerable.Range(0, 12).Select(i => Method($"App.Rules.Rule{i}()")).ToList();
        Build.Edge(graph, approve, part, RelationshipKind.Calls);
        foreach (var rule in used)
        {
            Build.Edge(graph, approve, rule, RelationshipKind.Calls);
            Build.Edge(graph, part, rule, RelationshipKind.Calls);
        }

        foreach (var rule in used.Take(10))
        {
            Build.Edge(graph, reject, rule, RelationshipKind.Calls);
        }

        foreach (int i in Enumerable.Range(0, 60))
        {
            Build.Edge(graph, other, i < 8 ? used[i] : Method($"App.Billing.Step{i}()"), RelationshipKind.Calls);
        }

        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("Closing.Approve");

        Assert.Contains("Does much the same as Closing.Approve, so a fix or a new rule may be due there too: Closing.Reject — ", result, StringComparison.Ordinal);
        Assert.Contains("(shares 10 of the 10 things it uses)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Billing.Pay", result, StringComparison.Ordinal);

        // What it calls is a part of it, named as such.
        Assert.DoesNotContain("Closing.Part — " + AppFile + ":1 (shares", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhoSendsARequest_IsNotNamedAsSimilarToItsHandler()
    {
        // The endpoint passes every value of the request, and the handler reads every one: they use the same things.
        var graph = FileGraph();
        foreach (int i in Enumerable.Range(0, 12))
        {
            var value = SymbolNode.Create(NodeKind.Property, $"Value{i}", $"App.DeleteFile.Value{i}", AppFile, new SourceSpan(0, 1));
            graph.AddNode(value);
            foreach (string user in (string[])["App.FileEndpoints.Delete(App.DeleteFile)", "App.DeleteFileHandler.Handle(App.DeleteFile)"])
            {
                Build.Edge(graph, graph.Nodes.Single(n => n.Fqn == user), value, RelationshipKind.References);
            }
        }

        await using var test = await TestGraph.CreateAsync(graph);

        Assert.DoesNotContain("Does much the same", await test.Queries.ExplainAsync("DELETE /api/files/{id}"), StringComparison.Ordinal);
        Assert.DoesNotContain("Does much the same", await test.Queries.ExplainAsync("DeleteFileHandler.Handle"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoClassesThatDecideIt_AreBothNamed()
    {
        var graph = FileGraph();
        AddExceptionHandler(graph);
        AddClassWithBase(
            graph, "OtherErrors", "Microsoft.AspNetCore.Diagnostics.IExceptionHandler", ExternalBaseKinds.Interface,
            "int StatusOf(Exception e) => e switch { ForbiddenAccessException => 404, _ => 500 };");
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("DELETE /api/files/{id}");

        Assert.Matches(@"HTTP status of what is thrown, from Errors — \S+, OtherErrors — \S+: ForbiddenAccessException 403 or 404; no case", result);
    }

    [Fact]
    public async Task WithoutAClassThatDecidesIt_NoStatusIsGuessed()
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        Assert.DoesNotContain("HTTP status", await test.Queries.ExplainAsync("DELETE /api/files/{id}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FrontendCall_LeadsToItsCallersAndPages()
    {
        var graph = FileGraph();
        AddFrontend(graph);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("DELETE /api/files/{id}");

        Assert.Contains(
            "    called by src/useFiles.ts:3 | return () => fileService.remove(1)  (in useFiles; used by src/app/files/page.tsx#Page; pages: src/app/files/page.tsx)",
            result, StringComparison.Ordinal);

        // Another object's "remove" in a file that imports the service, and the import itself, are not callers.
        Assert.DoesNotContain("other.remove", result, StringComparison.Ordinal);
        Assert.DoesNotContain(" | import ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FrontendCall_ThatNobodyMakes_SaysSo()
    {
        var graph = FileGraph();
        AddFrontend(graph, hook: "import { fileService } from './fileService'\nexport function useFiles() {\n  return () => other.remove(2)\n}\n");
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ExplainAsync("DELETE /api/files/{id}");

        Assert.Contains("    no call of remove found in the files that import this one.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("called by", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Feature_SaysWhenAHandlerHasNoCheck_AndWhereItGoesOn()
    {
        _files = _files.Replace("FileGuards.EnsureOpen(request.Id);", "FileGuards.Opened(request.Id);", StringComparison.Ordinal);
        await using var test = await TestGraph.CreateAsync(FileGraph(guardCall: "Opened(request"));

        string result = await test.Queries.ExplainAsync("/api/files/*");

        Assert.Contains("    no check found in the handler; it goes on to FileGuards.EnsureOpen — ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Feature_ShowsWhatTheStepAroundEveryRequestDoesWithAnAttribute()
    {
        await using var test = await TestGraph.CreateAsync(FileGraph());

        string result = await test.Queries.ExplainAsync("/api/files/*");

        Assert.Contains("  AuditStep reads [Authorize]:", result, StringComparison.Ordinal);
        Assert.Contains(" | if (!_user.HasPermission(attribute.Permission)) throw new ForbiddenAccessException()", result, StringComparison.Ordinal);
    }

    private void AddNoteConfiguration() => _files += """

        public class FileNoteConfiguration : IEntityTypeConfiguration<FileNote>
        {
            public void Configure(EntityTypeBuilder<FileNote> builder)
            {
                builder.HasOne(n => n.File).WithMany().HasForeignKey(n => n.StoredFileId).OnDelete(DeleteBehavior.Restrict);
            }
        }
        // end
        """.ReplaceLineEndings("\n");

    private void AddSnapshot(CodeGraph graph, string body) => AddClassWithBase(
        graph, "AppSnapshot", "Microsoft.EntityFrameworkCore.Infrastructure.ModelSnapshot", ExternalBaseKinds.BaseClass, body);

    private void AddExceptionHandler(CodeGraph graph) => AddClassWithBase(
        graph, "Errors", "Microsoft.AspNetCore.Diagnostics.IExceptionHandler", ExternalBaseKinds.Interface,
        "int StatusOf(Exception e) => e switch { ForbiddenAccessException => 403, ConflictException => 409, _ => 500 };");

    private void AddClassWithBase(CodeGraph graph, string name, string definition, string kind, string body)
    {
        string path = Path.Combine(_directory, "App", name + ".cs").Replace('\\', '/');
        string code = $"public class {name}\n{{\n{body.ReplaceLineEndings("\n")}\n}}";
        File.WriteAllText(path, code);
        var node = SymbolNode.Create(NodeKind.Class, name, "App." + name, path, new SourceSpan(0, code.Length));
        graph.AddNode(node);
        graph.AddExternalBase(new ExternalBase(node.Id, definition, definition[..definition.LastIndexOf('.')], "Lib", kind, path, 1));
    }

    private void AddFrontend(CodeGraph graph, string? hook = null)
    {
        const string service = "export const fileService = {\n  async remove(\n    id: number\n  ): Promise<void> {\n    await http.delete(`/files/${id}`)\n  }\n}\n";
        hook ??= "import { fileService } from './fileService'\nexport function useFiles() {\n  return () => fileService.remove(1)\n}\nother.remove(2)\n";
        SymbolNode Node(NodeKind kind, string fqn, string file, string text, string code)
        {
            string path = Path.Combine(_directory, "web", file).Replace('\\', '/');
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            int start = text.IndexOf(code, StringComparison.Ordinal);
            var node = SymbolNode.Create(kind, fqn[(fqn.LastIndexOfAny(['#', '/']) + 1)..], fqn, path, new SourceSpan(start, start + code.Length));
            graph.AddNode(node);
            return node;
        }

        var call = Node(NodeKind.FrontendCallSite, "DELETE src/fileService.ts:5:11", "src/fileService.ts", service, "http.delete(");
        var serviceFile = Node(NodeKind.FrontendModule, "src/fileService.ts", "src/fileService.ts", service, service);
        var hookFile = Node(NodeKind.FrontendModule, "src/useFiles.ts", "src/useFiles.ts", hook, hook);
        var useFiles = Node(NodeKind.FrontendHook, "src/useFiles.ts#useFiles", "src/useFiles.ts", hook, hook[hook.IndexOf("export", StringComparison.Ordinal)..(hook.IndexOf("\n}", StringComparison.Ordinal) + 2)]);
        var page = Node(NodeKind.FrontendComponent, "src/app/files/page.tsx#Page", "src/app/files/page.tsx", "export default function Page() {}", "export default function Page() {}");
        Build.Edge(graph, call, graph.Nodes.Single(static n => n.Fqn == "DELETE /api/files/{id}"), RelationshipKind.CallsEndpoint);
        Build.Edge(graph, hookFile, serviceFile, RelationshipKind.Imports);
        Build.Edge(graph, page, useFiles, RelationshipKind.UsesHook);
    }

    private CodeGraph FileGraph(string guardCall = "EnsureOpen(request", bool noteConfiguration = false, bool writes = false, string? longCode = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppFile)!);
        File.WriteAllText(AppFile, _files);
        string longFile = Path.Combine(_directory, "App", "Long.cs").Replace('\\', '/');
        string body = "public static async Task RunAsync()\n{\n" + string.Join('\n', Enumerable.Range(1, 40).Select(static i => $"    // step {i}")) + (longCode is null ? string.Empty : "\n" + longCode) + "\n}";
        File.WriteAllText(longFile, body);

        var graph = new CodeGraph();
        var endpoints = Add(graph, NodeKind.Class, "App.FileEndpoints", "public class FileEndpoints", "\n}\npublic record GetFile");
        var get = Add(graph, NodeKind.Method, "App.FileEndpoints.Get(App.GetFile)", "public Task<int> Get(", "\n");
        var delete = Add(graph, NodeKind.Method, "App.FileEndpoints.Delete(App.DeleteFile)", "public Task<int> Delete(", "\n");
        var getRoute = Endpoint(graph, "GET", "group.MapGet(");
        var deleteRoute = Endpoint(graph, "DELETE", "group.MapDelete(");
        var getFile = Add(graph, NodeKind.Record, "App.GetFile", "public record GetFile", "\n");
        var getHandler = Add(graph, NodeKind.Class, "App.GetFileHandler", "public class GetFileHandler", "\n[Authorize");
        var getHandle = Add(graph, NodeKind.Method, "App.GetFileHandler.Handle(App.GetFile)", "public async Task<int> Handle(GetFile", "\n}\n");
        var deleteFile = Add(graph, NodeKind.Record, "App.DeleteFile", "public record DeleteFile", "\n");
        var deleteHandler = Add(graph, NodeKind.Class, "App.DeleteFileHandler", "public class DeleteFileHandler", "\npublic static class FileGuards");
        var deleteHandle = Add(graph, NodeKind.Method, "App.DeleteFileHandler.Handle(App.DeleteFile)", "public async Task<int> Handle(DeleteFile", "\n}\n");
        var ensure = Add(graph, NodeKind.Method, "App.FileGuards.EnsureOpen(int)", "public static void EnsureOpen", "\n}\n");
        var isClosed = Add(graph, NodeKind.Method, "App.FileGuards.IsClosed(int)", "private static bool IsClosed", "\n");
        var key = Add(graph, NodeKind.Field, "App.FileGuards.ClosedKey", "ClosedKey = ", ";");
        var save = Add(graph, NodeKind.Method, "App.IDb.SaveAsync()", "Task<int> SaveAsync();", "\n");
        var set = Add(graph, NodeKind.Property, "App.IDb.Files", "DbSet<StoredFile> Files", "\n");
        var context = Add(graph, NodeKind.Interface, "App.IDb", "public interface IDb", "\npublic class FileNote\n");
        Add(graph, NodeKind.Class, "App.FileNote", "public class FileNote\n", "\npublic class FileNoteDto");
        var noteSet = Add(graph, NodeKind.Property, "App.IDb.Notes", "DbSet<FileNote> Notes", "\n");
        Add(graph, NodeKind.Property, "App.FileNote.StoredFileId", "public int StoredFileId { get; set; }\n", "\n");
        var noteFile = Add(graph, NodeKind.Property, "App.FileNote.File", "public StoredFile File", "\n");
        Add(graph, NodeKind.Property, "App.FileNoteDto.StoredFileId", "public int StoredFileId { get; set; } //", "\n");
        var entity = Add(graph, NodeKind.Class, "App.StoredFile", "public class StoredFile\n", "\npublic class StoredFileConfiguration");
        var configuration = Add(graph, NodeKind.Class, "App.StoredFileConfiguration", "public class StoredFileConfiguration", "\npublic class AuditStep");
        var step = Add(graph, NodeKind.Class, "App.AuditStep<TRequest, TResponse>", "public class AuditStep", "\n}");
        var stepHandle = Add(graph, NodeKind.Method, "App.AuditStep.Handle(TRequest)", "public async Task<TResponse> Handle(TRequest", "\n}");
        var run = SymbolNode.Create(NodeKind.Method, "RunAsync", "App.Long.RunAsync()", longFile, new SourceSpan(0, body.Length));
        graph.AddNode(run);

        foreach (var (owner, member) in new[] { (endpoints, get), (endpoints, delete), (endpoints, getRoute), (endpoints, deleteRoute), (getHandler, getHandle), (deleteHandler, deleteHandle), (step, stepHandle), (context, set), (context, noteSet) })
        {
            Build.Edge(graph, owner, member, RelationshipKind.Contains);
        }

        Build.Edge(graph, getRoute, get, RelationshipKind.HandledBy);
        Build.Edge(graph, deleteRoute, delete, RelationshipKind.HandledBy);
        foreach (var (user, used) in new[] { (get, getFile), (getHandle, getFile), (delete, deleteFile), (deleteHandle, deleteFile), (ensure, key), (set, entity), (noteFile, entity), (configuration, entity) })
        {
            Build.Edge(graph, user, used, RelationshipKind.References);
        }

        foreach (var (called, code) in new[] { (ensure, guardCall), (run, "RunAsync()"), (save, "SaveAsync();\n    }") })
        {
            graph.AddEdge(new RelationshipEdge(deleteHandle.Id, called.Id, RelationshipKind.Calls) { Location = new EdgeLocation(AppFile, At(code)) });
        }

        Build.Edge(graph, ensure, isClosed, RelationshipKind.Calls);

        void Base(SymbolNode type, string definition, string constructed) =>
            graph.AddExternalBase(new ExternalBase(type.Id, definition, definition[..definition.LastIndexOf('.')], "Lib", ExternalBaseKinds.Interface, AppFile, 1) { ConstructedFqn = constructed });
        Base(getHandler, "Mediator.IRequestHandler<TRequest, TResponse>", "Mediator.IRequestHandler<App.GetFile, int>");
        Base(deleteHandler, "Mediator.IRequestHandler<TRequest, TResponse>", "Mediator.IRequestHandler<App.DeleteFile, int>");
        Base(step, "Mediator.IPipelineBehavior<TMessage, TResponse>", "Mediator.IPipelineBehavior<TRequest, TResponse>");
        Base(configuration, "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<TEntity>", "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<App.StoredFile>");
        if (noteConfiguration)
        {
            var notes = Add(graph, NodeKind.Class, "App.FileNoteConfiguration", "public class FileNoteConfiguration", "\n// end");
            Base(notes, "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<TEntity>", "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<App.FileNote>");
        }

        if (writes)
        {
            Build.Edge(graph, deleteHandle, set, RelationshipKind.Writes);
        }

        return graph;
    }

    private SymbolNode Endpoint(CodeGraph graph, string verb, string registration)
    {
        int at = At(registration);
        var node = SymbolNode.Create(NodeKind.Endpoint, "/api/files/{id}", $"{verb} /api/files/{{id}}", AppFile, new SourceSpan(at, at + registration.Length));
        graph.AddNode(node);
        return node;
    }

    private SymbolNode Add(CodeGraph graph, NodeKind kind, string fqn, string from, string to)
    {
        int start = At(from);
        string name = fqn.Split('(', '<')[0];
        var node = SymbolNode.Create(kind, name[(name.LastIndexOf('.') + 1)..], fqn, AppFile, new SourceSpan(start, _files.IndexOf(to, start + 1, StringComparison.Ordinal)));
        graph.AddNode(node);
        return node;
    }

    private int At(string code)
    {
        int start = _files.IndexOf(code, StringComparison.Ordinal);
        Assert.True(start >= 0, $"not in the sources: {code}");
        return start;
    }
}
