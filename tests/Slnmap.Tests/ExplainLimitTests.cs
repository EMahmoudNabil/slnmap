using System.Globalization;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// An answer of <c>explain</c> that is too long keeps the endpoint's own code and shows what the methods it
/// calls check instead of their code, the longest first and no more of them than it takes.
/// </summary>
public sealed class ExplainLimitTests
{
    private static readonly string[] Around =
    [
        "Request SaveOrder — SaveOrder.cs:3",
        "3 | [Authorize(\"orders.edit\")]",
        "4 | public record SaveOrder(int Id);",
        "Handler SaveOrderHandler.Handle — SaveOrder.cs:8",
        "8 | public Task Handle(SaveOrder request)",
        "9 | {",
        "10 |     return Store(request);",
        "11 | }",
    ];

    private static readonly string[] After =
    [
        "Also calls (1):",
        "  Audit.WriteAsync — Audit.cs:9 (52 lines)",
        "HTTP status of what is thrown, from Statuses — Statuses.cs:4: ConflictException 409",
        "Tests that use it directly (1): SaveOrderTests.Saves",
        "(paths are relative to C:\\r)",
    ];

    [Fact]
    public void AnAnswerThatFits_IsLeftAsItIs()
    {
        string answer = Answer(Called("Guards.EnsureOpen", 20));

        Assert.Same(answer, ExplainLimit.Fit(answer, answer.Length));
    }

    [Fact]
    public void TheLongestCalledMethod_IsShownByWhatItChecks_AndTheOthersKeepTheirCode()
    {
        string answer = Answer(Called("Guards.EnsureOpen", 5), Called("Store.SaveAsync", 25), Called("Names.Trim", 4));

        string text = ExplainLimit.Fit(answer, answer.Length - 100);

        Assert.True(text.Length <= answer.Length - 100, text);
        var rows = Rows(text);
        int at = rows.IndexOf("Calls Store.SaveAsync — Store.cs:100 (28 lines, only its checks)");
        Assert.True(at > 0, text);
        Assert.Equal("    102 | if (order.IsClosed) throw new ConflictException(\"orders.closed\")", rows[at + 1]);
        Assert.StartsWith("Calls Names.Trim — ", rows[at + 2], StringComparison.Ordinal);
        Assert.DoesNotContain("SaveAsync step 7", text, StringComparison.Ordinal);
        Assert.Contains("EnsureOpen step 3", text, StringComparison.Ordinal);
        Assert.Contains("Trim step 3", text, StringComparison.Ordinal);
        Assert.Contains("explain with its name shows the code", text, StringComparison.Ordinal);
        Assert.All(Around.Concat(After), row => Assert.Contains(row, rows));
    }

    [Fact]
    public void AMethodCalledByACalledOne_IsFoldedToo()
    {
        string answer = Answer(Called("Guards.EnsureOpen", 5), Called("Guards.IsOpen", 25, "EnsureOpen calls"));

        string text = ExplainLimit.Fit(answer, answer.Length - 100);

        Assert.Contains("EnsureOpen calls Guards.IsOpen — Guards.cs:100 (28 lines, only its checks)", Rows(text));
        Assert.Contains("EnsureOpen step 3", text, StringComparison.Ordinal);
    }

    /// <summary>An attribute can be the permission.</summary>
    [Fact]
    public void TheAttributesOfAMethodWithoutItsCode_Stay()
    {
        var called = Called("Store.SaveAsync", 25).ToList();
        called.Insert(1, "99 | [Authorize(\"store.save\")]");
        string answer = Answer(called);

        var rows = Rows(ExplainLimit.Fit(answer, answer.Length - 100));

        Assert.Equal("99 | [Authorize(\"store.save\")]", rows[rows.IndexOf("Calls Store.SaveAsync — Store.cs:100 (29 lines, only its checks)") + 1]);
    }

    [Fact]
    public void AMethodWithNothingToCheck_SaysOnlyHowLongItIs()
    {
        string answer = Answer(Called("Store.SaveAsync", 25, check: "int count = 0;"));

        Assert.Contains("Calls Store.SaveAsync — Store.cs:100 (28 lines)", Rows(ExplainLimit.Fit(answer, answer.Length - 100)));
    }

    /// <summary>Whoever asks for an endpoint reads its handler: without it the file is opened next, and nothing is saved.</summary>
    [Fact]
    public void TheCodeThatWasAskedFor_IsKept_EvenIfTheAnswerStaysTooLong()
    {
        string[] handler = ["Handler SaveOrderHandler.Handle — SaveOrder.cs:20", .. Code(20, "Save", 100)];
        string answer = string.Join(Environment.NewLine, [.. handler, "... goes on to line 400.", .. Called("Store.SaveAsync", 25), .. After]);

        string text = ExplainLimit.Fit(answer, 1_000);

        var rows = Rows(text);
        Assert.All(handler, row => Assert.Contains(row, rows));
        Assert.Contains("... goes on to line 400.", rows);
        Assert.DoesNotContain("SaveAsync step 7", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OfManyChecks_ThoseThatRefuseStay_BeforeCodeIsCut()
    {
        string[] checks =
        [
            "    12 | if (a) return 1", "    14 | if (b) return 2", "    16 | if (c) return 3", "    18 | if (d) return 4",
            "    20 | if (e) throw new ConflictException(\"e\")", "    22 | if (f) throw new ConflictException(\"f\")",
        ];
        string answer = string.Join(Environment.NewLine,
            [.. Around, "Also calls (1):", "  Audit.WriteAsync — Audit.cs:9 (52 lines)", .. checks, "    ...and 5 more checks from line 30 on.", .. Called("Store.SaveAsync", 25), "Tests that use it directly: none."]);

        var rows = Rows(ExplainLimit.Fit(answer, 700));

        int at = rows.IndexOf("  Audit.WriteAsync — Audit.cs:9 (52 lines)");
        Assert.Equal([checks[0], checks[4], checks[5], "    ...and 8 more checks."], rows.Skip(at + 1).Take(4));
        Assert.All(Around, row => Assert.Contains(row, rows));
    }

    /// <summary>A list of a feature's checks is read to find a missing one. Cut, it would show one that is there as missing.</summary>
    [Fact]
    public void AnAnswerWithoutCodeToLeaveOut_StaysWhole()
    {
        string answer = string.Join(Environment.NewLine, Enumerable.Range(1, 90).Select(static n => $"  PUT /api/orders/{n} | if (order.IsClosed) throw new ConflictException(\"orders.closed\")"));

        Assert.Equal(answer, ExplainLimit.Fit(answer, 3_000));
    }

    private static string Answer(params IEnumerable<string>[] called) =>
        string.Join(Environment.NewLine, ["PUT /api/orders/{id} — Orders.cs:9 | group.MapPut(Save, \"{id}\");", .. Around, .. called.SelectMany(static c => c), .. After]);

    private static List<string> Rows(string text) => [.. text.Split('\n').Select(static l => l.TrimEnd('\r'))];

    /// <summary>A called method of <paramref name="steps"/> + 3 lines, from line 100 on, with one check.</summary>
    private static IEnumerable<string> Called(string name, int steps, string title = "Calls", string? check = null) =>
        Code(100, name.Split('.')[1], steps, check).Prepend($"{title} {name} — {name.Split('.')[0]}.cs:100");

    private static IEnumerable<string> Code(int first, string name, int steps, string? check = null) =>
        new[] { $"public Task {name}(Order order)", "{", "    " + (check ?? "if (order.IsClosed) throw new ConflictException(\"orders.closed\");") }
            .Concat(Enumerable.Range(3, steps - 1).Select(n => $"    Log(\"{name} step {n}\");"))
            .Append("}")
            .Select((text, i) => $"{(first + i).ToString(CultureInfo.InvariantCulture)} | {text}");
}
