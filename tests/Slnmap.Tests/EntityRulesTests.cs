using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>What the text of an EF Core configuration, of its generated snapshot and of an exception handler is read as.</summary>
public sealed class EntityRulesTests
{
    private static IReadOnlyList<(int Number, string Text)> Lines(string code) =>
        [.. code.ReplaceLineEndings("\n").Split('\n').Select(static (text, i) => (i + 1, text)).Where(static l => l.text.Length > 0)];

    private static EntityRules Configured(string body) => EntityRules.Of(Lines(
        $"public class OrderConfiguration : IEntityTypeConfiguration<Order>\n{{\n    public void Configure(EntityTypeBuilder<Order> builder)\n    {{\n{body}\n    }}\n}}"));

    [Theory]
    [InlineData("builder.HasIndex(x => x.Code).IsUnique();", "(Code)")]
    [InlineData("builder.HasIndex(x => new { x.TenantId, x.Code })\n    .IsUnique()\n    .HasFilter(\"[IsDeleted] = 0\")\n    .HasDatabaseName(\"UX_Code\");", "(TenantId, Code) where [IsDeleted] = 0")]
    [InlineData("builder.HasIndex(nameof(Order.TenantId), \"Code\").IsUnique();", "(TenantId, Code)")]
    [InlineData("builder.HasIndex(\"Code\").IsUnique().HasFilter(\"\\\"Code\\\" IS NOT NULL\");", "(Code) where \"Code\" IS NOT NULL")]
    [InlineData("builder.HasAlternateKey(o => o.Number);", "(Number)")]
    [InlineData("builder.HasIndex(x => x.Code);", null)]
    [InlineData("builder.HasIndex(x => x.Code).IsUnique(false);", null)]
    [InlineData("// builder.HasIndex(x => x.Code).IsUnique();", null)]
    public void AUniqueIndex_ComesWithItsColumnsAndFilter(string code, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], Configured(code).Unique);

    [Fact]
    public void TheOtherRulesOfAWrite_AreOnOneLine()
    {
        var rules = Configured("""
            builder.ToTable("Orders", t => t.HasCheckConstraint("CK_Total", "[Total] >= 0"));
            builder.Property(o => o.RowVersion).IsRowVersion();
            builder.Property(o => o.Name).HasMaxLength(200).IsRequired();
            builder.HasQueryFilter(o => !o.IsDeleted && o.Customer != null);
            """);

        Assert.Equal("row version RowVersion (a stale save fails); check [Total] >= 0; every query is filtered by !o.IsDeleted && o.Customer != null", rules.OneLine());
        Assert.Equal(string.Empty, Configured("builder.HasKey(o => o.Id);").OneLine());
    }

    [Fact]
    public void ARelationship_SaysWhichSideHasTheKey()
    {
        var relations = Configured("""
            builder.HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
            builder.HasMany(o => o.Lines).WithOne(l => l.Order).HasForeignKey(l => l.OrderId).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(o => o.Invoice).WithOne(i => i.Order).HasForeignKey<Invoice>(i => i.OrderId).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(o => o.Parcel).WithOne(p => p.Order).OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<Shop>().WithMany().HasForeignKey("ShopId");
            """).Relations;

        Assert.Equal(
            ["Customer||Orders|CustomerId||False|Restrict", "Lines||Order|OrderId||True|Cascade", "Invoice||Order|OrderId|Invoice|False|Cascade", "|Shop||ShopId||False|"],
            relations.Select(static r => $"{r.Here}|{r.Other}|{r.There}|{string.Join(',', r.Keys)}|{r.Holder}|{r.IsPrincipal}|{r.OnDelete}"));
    }

    private const string Snapshot = """
        modelBuilder.Entity("App.Order", b =>
            {
                b.Property<int>("Id").ValueGeneratedOnAdd().HasColumnType("int");

                b.Property<string>("Note")
                    .HasDefaultValue("a; .IsConcurrencyToken()");

                b.Property<byte[]>("RowVersion")
                    .IsConcurrencyToken()
                    .ValueGeneratedOnAddOrUpdate();

                b.HasKey("Id");

                b.HasIndex("CustomerId");

                b.HasIndex("TenantId", "Code")
                    .IsUnique()
                    .HasDatabaseName("UX_Code")
                    .HasFilter("[State] = 'Open; new'");

                b.ToTable("Orders", null, t =>
                    {
                        t.HasCheckConstraint("CK_Total", "[Total] >= 0");
                    });
            });

        modelBuilder.Entity("App.WebOrder", b =>
            {
                b.HasBaseType("App.Order");
            });

        modelBuilder.Entity("App.Engine", b =>
            {
                b.HasIndex("OrderId")
                    .IsUnique();
            });

        modelBuilder.Entity("App.Order", b =>
            {
                b.HasOne("App.Customer", "Customer")
                    .WithMany("Orders")
                    .HasForeignKey("CustomerId")
                    .OnDelete(DeleteBehavior.Restrict)
                    .IsRequired();

                b.HasOne("App.Order", null)
                    .WithMany()
                    .HasForeignKey("ParentId");
            });

        modelBuilder.Entity("App.Engine", b =>
            {
                b.HasOne("App.Order", "Order")
                    .WithOne("Engine")
                    .HasForeignKey("App.Engine", "OrderId")
                    .OnDelete(DeleteBehavior.Cascade)
                    .IsRequired();
            });
        """;

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void TheSnapshot_HasTheKeysAndIndexesOfTheDatabase(string newLine)
    {
        var model = StoredModel.Of(Snapshot.ReplaceLineEndings(newLine));
        var order = model.EntityOf("App.Order")!;

        Assert.Equal(["(TenantId, Code) where [State] = 'Open; new'"], order.Unique);
        Assert.Equal(["RowVersion"], order.Versions);
        Assert.Equal(["[Total] >= 0"], order.Checks);
        Assert.Null(model.EntityOf("App.Unknown"));

        static string[] Read(IEnumerable<StoredModel.Relation> relations) =>
            [.. relations.Select(static r => $"{r.Dependent}|{r.Navigation}|{string.Join(',', r.Keys)}|{r.OnDelete}")];
        Assert.Equal(["App.Order||ParentId|ClientSetNull", "App.Engine|Order|OrderId|Cascade"], Read(model.PointingTo("App.Order")));
        Assert.Equal(["App.Order|Customer|CustomerId|Restrict"], Read(model.PointingTo("App.Customer")));

        // A type in the table of its base is pointed to by the keys to the base.
        Assert.Equal(2, model.PointingTo("App.WebOrder").Count);
    }

    [Fact]
    public void TheSnapshot_AddsToTheConfiguration_AndSaysWhatNoMigrationHas()
    {
        var stored = StoredModel.Of(Snapshot).EntityOf("App.Order")!;

        // A filter the code builds has its value in the snapshot.
        Assert.Equal(["(TenantId, Code) where [State] = 'Open; new'"],
            Configured("builder.HasIndex(x => new { x.TenantId, x.Code }).IsUnique().HasFilter($\"[State] = '{State.Open}'\");").With(stored).Unique);
        Assert.Equal(["(TenantId, Code) where [State] = 'Open; new'", "(Number) (written, not in the last migration)"],
            Configured("builder.HasIndex(x => x.Number).IsUnique();").With(stored).Unique);
        Assert.Equal(["(TenantId, Code) where [State] = 'Open; new'"], EntityRules.None.With(stored).Unique);
    }

    private static string[] Statuses(string code) =>
        [.. ExceptionStatuses.Of(Lines(code)).Select(static c => $"{c.Type} {string.Join('/', c.Statuses)}")];

    [Fact]
    public void ASwitchOverTypes_GivesEachItsStatus_AlsoFromTheMethodItCalls() =>
        Assert.Equal(
            ["App.NotFoundException 404", "Lib.NotFoundException 404", "ConflictException 409", "DownloadException 404/400", "LockedException 403"],
            Statuses("""
                public class Handler : IExceptionHandler
                {
                    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken token)
                    {
                        switch (exception)
                        {
                            case App.NotFoundException:
                            case Lib.NotFoundException:
                                await NotFound(context);
                                return true;
                            case ConflictException conflict:
                                await Write(context, StatusCodes.Status409Conflict, conflict.Message); // not StatusCodes.Status400BadRequest
                                return true;
                            case DownloadException download:
                                await Download(context, download);
                                return true;
                            case QuietException:
                                return false;
                            case LockedException { Reason: "x" }:
                                await Forward(context);
                                return true;
                            default:
                                await Write(context, StatusCodes.Status500InternalServerError, "error");
                                return true;
                        }
                    }
                    private static Task Forward(HttpContext context) => Locked(context);
                    private static Task Locked(HttpContext context) => Write(context, 403 == 1 ? 0 : StatusCodes.Status403Forbidden, "");
                    private static async Task NotFound(HttpContext context)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        await context.Response.WriteAsync("status: none");
                    }
                    private static Task Download(HttpContext context, DownloadException e)
                    {
                        int status = e.Missing ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest;
                        return Write(context, status, e.Message);
                    }
                    private static Task Write(HttpContext context, int status, string text) => Task.CompletedTask;
                }
                """));

    [Fact]
    public void OtherWaysToWriteIt_AreReadToo()
    {
        Assert.Equal(["NotFoundException 404", "ValidationException 400", "ArgumentException 400", "UnauthorizedAccessException 401"], Statuses("""
            public class Middleware
            {
                private static int StatusOf(Exception exception) => exception switch
                {
                    NotFoundException => StatusCodes.Status404NotFound,
                    ValidationException or ArgumentException => 400,
                    UnauthorizedAccessException e when e.Message != "" => (int)HttpStatusCode.Unauthorized,
                    _ => 500,
                };
            }
            """));
        Assert.Equal(["ConflictException 409", "GoneException 410"], Statuses("""
            public class Middleware
            {
                public async Task InvokeAsync(HttpContext context)
                {
                    try { await _next(context); }
                    catch (ConflictException) { context.Response.StatusCode = 409; }
                    catch (Exception e)
                    {
                        if (e is GoneException) { context.Response.StatusCode = StatusCodes.Status410Gone; return; }
                        context.Response.StatusCode = 500;
                    }
                }
            }
            """));
        Assert.Equal(["NotFoundException 404", "ConflictException 409"], Statuses("""
            public class Filter : ExceptionFilterAttribute
            {
                private readonly Dictionary<Type, Action<ExceptionContext>> _handlers = new()
                {
                    { typeof(NotFoundException), NotFound },
                    { typeof(ConflictException), Conflict },
                };
                private static void NotFound(ExceptionContext context) => context.Result = new ObjectResult(null) { StatusCode = StatusCodes.Status404NotFound };
                private static void Conflict(ExceptionContext context) => context.Result = new ObjectResult(null) { StatusCode = StatusCodes.Status409Conflict };
            }
            """));
    }

    [Fact]
    public void ACaseWithoutAStatus_IsLeftOut() =>
        Assert.Empty(Statuses("public class Log { void M(Exception e) { if (e is TimeoutException) { _log.Write(\"StatusCodes.Status504GatewayTimeout\"); } } }"));

    [Fact]
    public void WhatAMemberThrows_IsReadFromItsCode() =>
        Assert.Equal(["App.ConflictException", "ForbiddenException", "NotFoundException"], ExceptionStatuses.ThrownBy(Lines("""
            Guard.Against.NotFound(id, order);
            // throw new OldException();
            if (order.Closed) throw new App.ConflictException("throw new TextException()");
            _ = user ?? throw new ForbiddenException();
            """)));
}
