using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>Which statements of a handler count as a check, and that each one comes with the condition it stands under.</summary>
public sealed class MemberChecksTests
{
    private static string[] ChecksOf(string body, string newLine = "\n")
    {
        string member = $"public async Task<int> Handle(Request request, CancellationToken cancellationToken)\n{{\n{body}\n}}";
        var lines = member.ReplaceLineEndings(newLine).Split(newLine).Select(static (text, i) => (Number: i + 1, Text: text)).ToList();
        return [.. MemberChecks.Of(lines).Select(static r => $"{r.Line} | {r.Text}")];
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ARefusal_ComesWithItsCondition(string newLine)
    {
        const string body = """
            // An archived order is read-only; if (x) throw is not code here.
            if (order.Status == OrderStatus.Archived
                && !request.Force)
            {
                throw new ConflictException(
                    $"Order '{order.Name}' is archived; (closed) {{for good}}.");
            }

            order.Status = OrderStatus.Archived;
            """;

        Assert.Equal(
            ["4 | if (order.Status == OrderStatus.Archived && !request.Force) throw new ConflictException($\"Order '{order.Name}' is archived; (closed) {{for good}}.\")"],
            ChecksOf(body, newLine));
    }

    [Fact]
    public void ALookup_IsOneStatement_WithoutWhatItSelects()
    {
        const string body = """
            var order = await _db.Orders
                .Include(o => o.Lines.Where(l => l.Count > 0))
                .Where(o => o.Id == request.Id
                    && o.Tenant == tenant)
                .Select(o => new { o.Id, Open = o.Lines.Count(l => l.State == LineState.Open) })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException(nameof(Order), request.Id);
            """;

        Assert.Equal(
            ["3 | var order = await _db.Orders.Include(...).Where(o => o.Id == request.Id && o.Tenant == tenant).Select(...).FirstOrDefaultAsync() ?? throw new NotFoundException(nameof(Order), request.Id)"],
            ChecksOf(body));
    }

    [Fact]
    public void SeveralChecksUnderOneCondition_StandBelowIt()
    {
        const string body = """
            if (request.OwnerId is { } ownerId)
            {
                await Owners.EnsureActiveAsync(ownerId, cancellationToken);
                if (ownerId == order.OwnerId)
                {
                    return 0;
                }
            }
            else
            {
                throw new ValidationException("owner");
            }
            """;

        Assert.Equal(
            [
                "3 | if (request.OwnerId is { } ownerId)",
                "5 |   await Owners.EnsureActiveAsync(ownerId)",
                "6 |   if (ownerId == order.OwnerId) return 0",
                "11 | if (request.OwnerId is { } ownerId) ... else throw new ValidationException(\"owner\")",
            ],
            ChecksOf(body));
    }

    [Fact]
    public void APermissionThatOnlyChangesWhatIsShown_IsACheckToo()
    {
        const string body = """
            if (!_user.HasPermission(Orders.SeeAll))
            {
                hidden = true;
            }
            """;

        Assert.Equal(["3 | if (!_user.HasPermission(Orders.SeeAll))"], ChecksOf(body));
    }

    [Theory]
    [InlineData("if (order is null) throw new NotFoundException();")]
    [InlineData("await Policy.EnsureVisibleAsync(order);")]
    [InlineData("Guard.Against.Null(order);")]
    [InlineData("query = query.Where(o => o.Tenant == tenant);")]
    [InlineData("var orders = from o in _db.Orders where o.Tenant == tenant select o;")]
    [InlineData("var allowed = (owner != null && owner.Tenant == tenant) || _user.IsInRole(\"admin\");")]
    [InlineData("return _user.HasAnyPermission(Orders.Read) ? order : null;")]
    public void EveryWayToWriteACheck_IsFound(string statement) =>
        Assert.Equal([$"3 | {statement.TrimEnd(';')}"], ChecksOf(statement));

    [Theory]
    [InlineData("// throw new ForbiddenAccessException();")]
    [InlineData("var text = \"throw; if (a && b) Ensure()\";")]
    [InlineData("var text = $\"{Name(\"a && b\")} throw\";")]
    [InlineData("var name = order.Name;")]
    [InlineData("var rows = await _db.Orders.Select(o => new Row { Open = o.Lines.Count(l => l.State == LineState.Open), Name = o.Name }).ToListAsync();")]
    [InlineData("foreach (var line in order.Lines) { line.Close(); }")]
    public void OtherStatements_AreLeftOut(string statement) => Assert.Empty(ChecksOf(statement));

    [Fact]
    public void AnExpressionBody_IsRead()
    {
        (int Number, string Text)[] lines = [(7, "public Task<bool> Handle(Request request) =>"), (8, "    _db.Orders.AnyAsync(o => o.Tenant == tenant);")];

        Assert.Equal([new MemberChecks.Row(8, "_db.Orders.AnyAsync(o => o.Tenant == tenant)")], MemberChecks.Of(lines));
    }

    [Theory]
    [InlineData("var open = $\"")]
    [InlineData("if (a) { throw new X(")]
    [InlineData("}}}} throw new X();")]
    [InlineData("var c = '")]
    [InlineData("var raw = \"\"\"")]
    public void BrokenCode_DoesNotThrow(string code) => Assert.NotNull(ChecksOf(code));

    [Theory]
    [InlineData("EnsureOpen", "public static void EnsureOpen(int id) => _open.Add(id);", true)]
    [InlineData("Load", "public Order Load(int id) => Find(id) ?? throw new NotFoundException();", true)]
    [InlineData("IsClosed", "private static bool IsClosed(int id) => id == 0;", true)]
    [InlineData("Trimmed", "private static string? Trimmed(string? name, bool upper) => name?.Trim();", false)]
    public void OnlyAMethodThatDecides_IsShownAsACheck(string name, string code, bool expected) =>
        Assert.Equal(expected, MemberChecks.Decides(name, [(1, code)]));
}
