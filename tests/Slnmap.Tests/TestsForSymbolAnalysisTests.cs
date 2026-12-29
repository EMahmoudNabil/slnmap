using Slnmap.Analysis;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Restores and analyzes a small xUnit + FluentValidation test project once for the class: the
/// real shapes find_tests_for_symbol has to see through — a validator held in a test-class field
/// (initialized inline, or in the constructor) and used by every test through an extension method
/// from a package, and private helpers the tests call.
/// </summary>
public sealed class TestsForSymbolAnalysisFixture : IAsyncLifetime
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="xunit.extensibility.core" Version="2.9.3" />
            <PackageReference Include="FluentValidation" Version="11.11.0" />
          </ItemGroup>
        </Project>
        """;

    private const string Ordering = """
        using FluentValidation;

        namespace Demo.Orders;

        public sealed record PlaceOrderCommand(string Sku, int Quantity);

        public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrderCommand>
        {
            public PlaceOrderValidator()
            {
                RuleFor(c => c.Sku).NotEmpty();
                RuleFor(c => c.Quantity).GreaterThan(0);
            }
        }

        public sealed class OrderBook
        {
            private readonly List<string> _orders = [];

            public void Place(string sku) => _orders.Add(sku);

            public IReadOnlyList<string> List() => _orders;

            public void Cancel(string sku) => _orders.Remove(sku);
        }
        """;

    private const string Tests = """
        using FluentValidation.TestHelper;
        using Xunit;

        namespace Demo.Orders.Tests;

        public sealed class PlaceOrderValidatorTests
        {
            private readonly PlaceOrderValidator _validator = new();

            [Fact]
            public async Task Empty_sku_is_rejected()
            {
                var result = await _validator.TestValidateAsync(new PlaceOrderCommand("", 1));
                result.ShouldHaveValidationErrorFor(c => c.Sku);
            }

            [Fact]
            public async Task Valid_order_passes()
            {
                var result = await _validator.TestValidateAsync(new PlaceOrderCommand("SKU-1", 2));
                result.ShouldNotHaveAnyValidationErrors();
            }
        }

        public sealed class PlaceOrderValidatorCtorTests
        {
            private readonly PlaceOrderValidator _validator;

            public PlaceOrderValidatorCtorTests() => _validator = new PlaceOrderValidator();

            [Theory]
            [InlineData(0)]
            [InlineData(-1)]
            public async Task Non_positive_quantity_is_rejected(int quantity)
            {
                var result = await _validator.TestValidateAsync(new PlaceOrderCommand("SKU-1", quantity));
                result.ShouldHaveValidationErrorFor(c => c.Quantity);
            }
        }

        public sealed class OrderBookTests
        {
            private readonly OrderBook _book = new();

            [Fact]
            public void Place_adds_the_order()
            {
                _book.Place("SKU-1");
                Expect(ListOrders().Count == 1);
            }

            [Fact]
            public void Cancel_removes_the_order()
            {
                PlaceTwo();
                _book.Cancel("SKU-1");
                Expect(ListOrders().Count == 1);
            }

            private void PlaceTwo()
            {
                _book.Place("SKU-1");
                _book.Place("SKU-2");
            }

            private IReadOnlyList<string> ListOrders() => _book.List();

            private static void Expect(bool condition)
            {
                if (!condition)
                {
                    throw new InvalidOperationException("expectation failed");
                }
            }
        }
        """;

    /// <summary>Tests that share their steps in a base class, which calls what each class overrides.</summary>
    private const string Exports = """
        using Xunit;

        namespace Demo.Exports;

        public sealed class CsvExport
        {
            public IReadOnlyList<string> Rows() => ["a", "b"];
        }

        public sealed class PdfExport
        {
            public IReadOnlyList<int> Pages() => [1, 2];
        }

        public abstract class ExportTestBase<TRow>
        {
            protected abstract IReadOnlyList<TRow> Read();

            protected void ShouldHave(int count)
            {
                if (Read().Count != count)
                {
                    throw new InvalidOperationException("expectation failed");
                }
            }

            [Fact]
            public void Is_the_same_twice() => ShouldHave(2);
        }

        public class CsvExportTests : ExportTestBase<string>
        {
            protected override IReadOnlyList<string> Read() => new CsvExport().Rows();

            [Fact]
            public void Has_two_rows() => ShouldHave(2);

            [Fact]
            public void Reads_nothing() { }
        }

        public sealed class ZippedCsvExportTests : CsvExportTests
        {
            [Fact]
            public void Has_two_rows_zipped() => ShouldHave(2);
        }

        public sealed class PdfExportTests : ExportTestBase<int>
        {
            protected override IReadOnlyList<int> Read() => new PdfExport().Pages();

            [Fact]
            public void Has_two_pages() => ShouldHave(2);
        }
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-tests-for-symbol", Guid.NewGuid().ToString("N"));

    internal TestGraph Stored { get; private set; } = null!;

    internal SlnmapQueries Queries => Stored.Queries;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        string csproj = Path.Combine(_directory, "Demo.Orders.Tests.csproj");
        File.WriteAllText(csproj, Project);
        File.WriteAllText(Path.Combine(_directory, "Ordering.cs"), Ordering);
        File.WriteAllText(Path.Combine(_directory, "OrderTests.cs"), Tests);
        File.WriteAllText(Path.Combine(_directory, "ExportTests.cs"), Exports);
        DotNet.Run($"restore \"{csproj}\"", _directory);
        var snapshot = await new RoslynSolutionAnalyzer().AnalyzeAsync(csproj);
        Stored = await TestGraph.CreateAsync(snapshot.Graph);
    }

    public async Task DisposeAsync()
    {
        if (Stored is not null)
        {
            await Stored.DisposeAsync();
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}

public sealed class TestsForSymbolAnalysisTests : IClassFixture<TestsForSymbolAnalysisFixture>
{
    private readonly TestsForSymbolAnalysisFixture _fixture;

    public TestsForSymbolAnalysisTests(TestsForSymbolAnalysisFixture fixture) => _fixture = fixture;

    private static List<string> ResultLines(string output) =>
        output.Split('\n').Select(static l => l.TrimEnd('\r')).Where(static l => l.StartsWith("  [", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// S-028: a validator held in a test-class field and used through a package extension method
    /// (TestValidateAsync). Assigned in the constructor, the field had no edge to its type — the
    /// declared type was attributed to the test CLASS — so only the constructor reached the type
    /// and no [Theory] was found. Inline-initialized, the `new()` gave the field an edge.
    /// </summary>
    [Fact]
    public async Task Type_HeldInATestClassField_FindsEveryTestReadingTheField()
    {
        string result = await _fixture.Queries.FindTestsForSymbolAsync("Demo.Orders.PlaceOrderValidator");

        Assert.Contains("Tests exercising Class Demo.Orders.PlaceOrderValidator: 3 test(s)", result, StringComparison.Ordinal);
        var lines = ResultLines(result);
        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, l => l.StartsWith("  [2 hops] Demo.Orders.Tests.PlaceOrderValidatorCtorTests.Non_positive_quantity_is_rejected(int)", StringComparison.Ordinal)
            && l.EndsWith("via PlaceOrderValidatorCtorTests._validator", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("PlaceOrderValidatorTests.Empty_sku_is_rejected()", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("PlaceOrderValidatorTests.Valid_order_passes()", StringComparison.Ordinal));
        Assert.DoesNotContain("[Constructor]", result, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.Contains("PlaceOrderValidatorCtorTests.PlaceOrderValidatorCtorTests()", StringComparison.Ordinal));
    }

    /// <summary>The analyzer half of S-028: a field's declared type is the field's dependency.</summary>
    [Fact]
    public async Task FieldDeclaredType_IsAReferenceFromTheField_NotFromTheContainingClass()
    {
        string field = await _fixture.Queries.GetDependenciesAsync("Demo.Orders.Tests.PlaceOrderValidatorCtorTests._validator", "outgoing", 1);
        string type = await _fixture.Queries.GetDependenciesAsync("Demo.Orders.PlaceOrderValidator", "incoming", 1);

        Assert.Contains("[Class] Demo.Orders.PlaceOrderValidator", field, StringComparison.Ordinal);
        Assert.Contains("[Field] Demo.Orders.Tests.PlaceOrderValidatorCtorTests._validator", type, StringComparison.Ordinal);
        Assert.Contains("[Field] Demo.Orders.Tests.PlaceOrderValidatorTests._validator", type, StringComparison.Ordinal);
        Assert.DoesNotContain("[Class] Demo.Orders.Tests.PlaceOrderValidatorCtorTests", type, StringComparison.Ordinal);
    }

    /// <summary>S-026 + S-027 on real analysis: nearest first, helpers only as the "via" path.</summary>
    [Fact]
    public async Task Method_DirectTestFirst_HelperIsThePathNotAResult()
    {
        string result = await _fixture.Queries.FindTestsForSymbolAsync("Demo.Orders.OrderBook.Place(string)");

        Assert.Contains("2 test(s) across 1 test project(s), nearest first:", result, StringComparison.Ordinal);
        Assert.Contains("By distance: 1 hop 1, 2 hops 1", result, StringComparison.Ordinal);
        var lines = ResultLines(result);
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("  [1 hop] Demo.Orders.Tests.OrderBookTests.Place_adds_the_order()", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("  [2 hops] Demo.Orders.Tests.OrderBookTests.Cancel_removes_the_order()", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(" — via OrderBookTests.PlaceTwo()", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.Contains("] Demo.Orders.Tests.OrderBookTests.PlaceTwo()", StringComparison.Ordinal));
    }

    /// <summary>On a type, a test that only calls members of it reaches it, through the member.</summary>
    [Fact]
    public async Task Type_TestsCallingItsMembers_ReachIt()
    {
        string result = await _fixture.Queries.FindTestsForSymbolAsync("Demo.Orders.OrderBook");

        var lines = ResultLines(result);
        Assert.Contains(lines, l => l.Contains("OrderBookTests.Place_adds_the_order()", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("OrderBookTests.Cancel_removes_the_order()", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("] Demo.Orders.Tests.OrderBookTests.PlaceTwo()", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("] Demo.Orders.Tests.OrderBookTests.ListOrders()", StringComparison.Ordinal));
    }

    /// <summary>
    /// S-059: the test calls a method of its base class, and that one calls the abstract member the test
    /// class overrides. The walk ended at the override, so neither it nor what it calls had a test. The
    /// classes next to it override the same member with something else: their tests do not count.
    /// </summary>
    [Theory]
    [InlineData("Demo.Exports.CsvExportTests.Read()", 2, "ExportTestBase<TRow>.ShouldHave(int)")]
    [InlineData("Demo.Exports.CsvExport.Rows()", 3, "ExportTestBase<TRow>.ShouldHave(int) → CsvExportTests.Read()")]
    public async Task Override_CalledByTheBaseClass_FindsTheTestsOfItsOwnClass(string symbol, int hops, string via)
    {
        string result = await _fixture.Queries.FindTestsForSymbolAsync(symbol);

        var lines = ResultLines(result);
        Assert.Equal(
            [
                $"  [{hops} hops] Demo.Exports.CsvExportTests.Has_two_rows()",
                $"  [{hops} hops] Demo.Exports.ExportTestBase<TRow>.Is_the_same_twice()",
                $"  [{hops} hops] Demo.Exports.ZippedCsvExportTests.Has_two_rows_zipped()",
            ],
            lines.Select(static l => l[..(l.IndexOf(')', StringComparison.Ordinal) + 1)]));
        Assert.All(lines, l => Assert.EndsWith($" — via {via}", l, StringComparison.Ordinal));
    }

    /// <summary>The member of the base class itself is what every one of the classes tests.</summary>
    [Fact]
    public async Task AbstractMember_IsReachedByTheTestsOfEveryClass()
    {
        string result = await _fixture.Queries.FindTestsForSymbolAsync("Demo.Exports.ExportTestBase<TRow>.Read()");

        Assert.Equal(4, ResultLines(result).Count);
        Assert.Contains("PdfExportTests.Has_two_pages()", result, StringComparison.Ordinal);
    }
}
