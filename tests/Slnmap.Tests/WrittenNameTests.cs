using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// A name is asked for the way it is at hand: typed in small letters, copied from the code with its parameter names,
/// or as the place an error or a search gave. When only one symbol fits, each of them is that symbol.
/// </summary>
public sealed class WrittenNameTests : IAsyncLifetime
{
    private const string OrderStore = """
        namespace Shop;

        public class OrderStore
        {
            private int _kept, _lost;

            /// <summary>Takes an order back.</summary>
            [Audited]
            public async Task<bool> CancelAsync(int id, string? reason,
                CancellationToken cancellationToken = default)
            {
                return await Send(id);
            }

            public int Count(int? limit) => 0;
            public int Count(string name) => 0;
        }

        public class OrderStoreOptions;
        """;

    private const string Notes = """
        namespace Shop;

        public record Note(
            int Id,
            string Text);

        public class NoteReader { public Note Read() => null; }
        """;

    private const string OrderApi = """
        import { http } from './http'

        export const cancelOrder = async (id: number) => {
          return http.post(`/orders/${id}/cancel`)
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "slnmap-names", Guid.NewGuid().ToString("N"));
    private TestGraph _db = null!;

    public async Task InitializeAsync()
    {
        var graph = new CodeGraph();
        string store = Write("src/Shop/OrderStore.cs", OrderStore);
        string notes = Write("src/Shop/Notes.cs", Notes);
        string api = Write("web/src/orders/api.ts", OrderApi);
        Add(graph, NodeKind.Class, "OrderStore", "Shop.OrderStore", store, OrderStore, "public class OrderStore", "=> 0;\n}");
        Add(graph, NodeKind.Field, "_kept", "Shop.OrderStore._kept", store, OrderStore, "_kept", "_kept");
        Add(graph, NodeKind.Field, "_lost", "Shop.OrderStore._lost", store, OrderStore, "_lost", "_lost");
        Add(graph, NodeKind.Method, "CancelAsync", "Shop.OrderStore.CancelAsync(int, string, System.Threading.CancellationToken)", store, OrderStore, "[Audited]", "Send(id);\n    }");
        Add(graph, NodeKind.Method, "Count", "Shop.OrderStore.Count(int?)", store, OrderStore, "public int Count(int?", "=> 0;");
        Add(graph, NodeKind.Method, "Count", "Shop.OrderStore.Count(string)", store, OrderStore, "public int Count(string", "=> 0;");
        Add(graph, NodeKind.Class, "OrderStoreOptions", "Shop.OrderStoreOptions", store, OrderStore, "public class OrderStoreOptions", ";");
        Add(graph, NodeKind.Record, "Note", "Shop.Note", notes, Notes, "public record Note", "Text);");
        Add(graph, NodeKind.Property, "Id", "Shop.Note.Id", notes, Notes, "int Id", "Id");
        Add(graph, NodeKind.Property, "Text", "Shop.Note.Text", notes, Notes, "string Text", "Text");
        Add(graph, NodeKind.Class, "NoteReader", "Shop.NoteReader", notes, Notes, "public class NoteReader", "null; }");
        Add(graph, NodeKind.Method, "Read", "Shop.NoteReader.Read()", notes, Notes, "public Note Read", "null;");
        graph.AddNode(SymbolNode.Create(NodeKind.FrontendModule, "api.ts", "src/orders/api.ts", api));
        Add(graph, NodeKind.FrontendFunction, "cancelOrder", "src/orders/api.ts#cancelOrder", api, OrderApi, "cancelOrder", ")\n}");
        graph.AddNode(SymbolNode.Create(NodeKind.FrontendFunction, "orderstore", "src/orders/legacy.ts#orderstore", null));

        _db = await TestGraph.CreateAsync(graph);
        await _db.Store.SaveAsync(
            graph,
            [new FileRecord(store, "1"), new FileRecord(notes, "2"), new FileRecord(api, "3")],
            new Dictionary<string, string>(StringComparer.Ordinal) { [MetaKeys.LastAnalyzed] = "test" });
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    // Another case.
    [InlineData("orderstore.cancelasync", "Shop.OrderStore.CancelAsync(")]
    [InlineData("shop.orderstoreoptions", "Shop.OrderStoreOptions")]
    [InlineData("CANCELORDER", "src/orders/api.ts#cancelOrder")]
    [InlineData("order store options", "Shop.OrderStoreOptions")]
    // Copied from the code.
    [InlineData("OrderStore.CancelAsync(int id, string? reason, CancellationToken cancellationToken = default)", "Shop.OrderStore.CancelAsync(")]
    [InlineData("public async Task<bool> OrderStore.CancelAsync(int id, string? reason, CancellationToken cancellationToken)", "Shop.OrderStore.CancelAsync(")]
    [InlineData("OrderStore.CancelAsync([FromRoute] int id, string? reason, in CancellationToken ct)", "Shop.OrderStore.CancelAsync(")]
    [InlineData("OrderStore.Count(int? limit)", "Shop.OrderStore.Count(int?)")]
    [InlineData("OrderStore.Count(string name)", "Shop.OrderStore.Count(string)")]
    [InlineData("OrderStore.CancelAsync()", "Shop.OrderStore.CancelAsync(")]
    [InlineData("OrderStore::CancelAsync", "Shop.OrderStore.CancelAsync(")]
    [InlineData("global::Shop.OrderStore.CancelAsync", "Shop.OrderStore.CancelAsync(")]
    [InlineData("class OrderStoreOptions", "Shop.OrderStoreOptions")]
    public async Task ANameWrittenAnotherWay_IsTheOneSymbolItFits(string asked, string symbol) => Assert.Equal(symbol, await SymbolOfAsync(asked, symbol));

    [Theory]
    [InlineData("src/Shop/OrderStore.cs:9", "Shop.OrderStore.CancelAsync(")] // the line of the declaration
    [InlineData("src/Shop/OrderStore.cs:8", "Shop.OrderStore.CancelAsync(")] // its attribute
    [InlineData("src/Shop/OrderStore.cs:12", "Shop.OrderStore.CancelAsync(")] // a line of its body
    [InlineData("src/Shop/OrderStore.cs:12:17", "Shop.OrderStore.CancelAsync(")]
    [InlineData("OrderStore.cs:3", "Shop.OrderStore")]
    [InlineData("OrderStore.cs:7", "Shop.OrderStore")] // between two members
    [InlineData("OrderStore.cs#L15", "Shop.OrderStore.Count(int?)")]
    [InlineData(@"src\Shop\OrderStore.cs(16)", "Shop.OrderStore.Count(string)")]
    [InlineData("backend/src/Shop/Notes.cs:4", "Shop.Note.Id")]
    [InlineData("src/Shop/Notes.cs:3", "Shop.Note")]
    [InlineData("src/Shop/Notes.cs:7", "Shop.NoteReader")] // the outer one of two that start on the line
    [InlineData("src/orders/api.ts:4", "src/orders/api.ts#cancelOrder")]
    [InlineData("web/src/orders/api.ts:3", "src/orders/api.ts#cancelOrder")]
    [InlineData("src/Shop/OrderStore.cs", "Shop.OrderStore")] // the type the file is named after
    [InlineData("src/orders/api.ts", "src/orders/api.ts")]
    public async Task APlaceInAFile_IsTheSymbolThere(string asked, string symbol) => Assert.Equal(symbol, await SymbolOfAsync(asked, symbol));

    [Fact]
    public async Task AFileOfSeveralSymbols_ListsThem_AndALineWithoutOneSaysSo()
    {
        string several = await _db.Queries.FindUsagesAsync("Shop/Notes.cs");
        Assert.Contains("[Record] Shop.Note\n", several.ReplaceLineEndings("\n") + "\n", StringComparison.Ordinal);
        Assert.Contains("[Class] Shop.NoteReader", several, StringComparison.Ordinal);
        Assert.DoesNotContain("Shop.Note.Id", several, StringComparison.Ordinal);

        string none = await _db.Queries.FindUsagesAsync("Shop/Notes.cs:1");
        Assert.StartsWith("No symbol is declared at line 1 of", none, StringComparison.Ordinal);
        Assert.Contains("Shop.NoteReader", none, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCaseThatIsWritten_ComesBeforeAnother_AndSeveralAreListed()
    {
        // The frontend has "orderstore" and the C# code "OrderStore": each is found by its own case.
        Assert.Equal("Shop.OrderStore", await SymbolOfAsync("OrderStore", "Shop.OrderStore"));
        Assert.Equal("src/orders/legacy.ts#orderstore", await SymbolOfAsync("orderstore", "src/orders/legacy.ts#orderstore"));

        // Two overloads fit a name in small letters: none is picked.
        string overloads = await _db.Queries.FindUsagesAsync("orderstore.count");
        Assert.Contains("matches 2 symbols", overloads, StringComparison.Ordinal);

        // A type of a parameter that no overload has is not made to fit.
        Assert.StartsWith("No symbol with FQN", await _db.Queries.FindUsagesAsync("OrderStore.Count(Guid id)"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindSymbol_TakesTheWordsOfAName_AndAPlace()
    {
        string words = await _db.Queries.FindSymbolAsync("order cancel", null);
        Assert.StartsWith("2 match(es) for 'order cancel'", words, StringComparison.Ordinal);
        // Both words in the name itself come before one that has the other in its type.
        Assert.True(words.IndexOf("#cancelOrder", StringComparison.Ordinal) < words.IndexOf("OrderStore.CancelAsync", StringComparison.Ordinal), words);

        Assert.StartsWith("1 match(es)", await _db.Queries.FindSymbolAsync("cancel order", "FrontendFunction"), StringComparison.Ordinal);
        Assert.StartsWith("No symbols match 'cancel invoice'", await _db.Queries.FindSymbolAsync("cancel invoice", null), StringComparison.Ordinal);

        string place = await _db.Queries.FindSymbolAsync("src/Shop/Notes.cs", null);
        Assert.StartsWith("5 match(es)", place, StringComparison.Ordinal);
        Assert.Contains("Shop.Note.Id", place, StringComparison.Ordinal);
        Assert.StartsWith("1 match(es)", await _db.Queries.FindSymbolAsync("src/Shop/Notes.cs:4", null), StringComparison.Ordinal);
    }

    /// <summary>"cancel" is in the namespace of a whole feature, and what is asked for has it in its own name.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Class")]
    public async Task FindSymbol_NamesASymbolOfThatName_BeforeWhatIsOnlyDeclaredUnderIt(string? kind)
    {
        var graph = new CodeGraph();
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "Rule", "A.Cancel.Rule", null));
        graph.AddNode(SymbolNode.Create(NodeKind.Class, "CancelOrder", "Shop.Orders.Commands.CancelOrder", null));
        await using var db = await TestGraph.CreateAsync(graph);

        string[] rows = (await db.Queries.FindSymbolAsync("cancel", kind)).ReplaceLineEndings("\n").Split('\n');

        Assert.Equal(["2 match(es) for 'cancel':", "  [Class] Shop.Orders.Commands.CancelOrder", "  [Class] A.Cancel.Rule"], rows);
    }

    [Fact]
    public async Task ANameOfSeveralWordsThatIsNone_SuggestsTheSymbolsWithTheWords()
    {
        string answer = await _db.Queries.FindUsagesAsync("cancel an order in the store");
        Assert.StartsWith("No symbol with FQN", answer, StringComparison.Ordinal);

        Assert.Contains("OrderStore.CancelAsync", await _db.Queries.FindUsagesAsync("store cancel"), StringComparison.Ordinal);
    }

    /// <summary>The symbol the answer is about; one that is expected as "Type.Method(" stands for whatever its parameters are.</summary>
    private async Task<string> SymbolOfAsync(string asked, string expected)
    {
        string head = (await _db.Queries.FindUsagesAsync(asked)).ReplaceLineEndings("\n").Split('\n')[0];
        const string none = "No usages found for ";
        string name = head.StartsWith(none, StringComparison.Ordinal) ? head[none.Length..].TrimEnd('.') : head;
        return expected.EndsWith('(') && name.StartsWith(expected, StringComparison.Ordinal) ? expected : name;
    }

    private string Write(string path, string text)
    {
        string file = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text.ReplaceLineEndings("\n"));
        return file;
    }

    private static void Add(CodeGraph graph, NodeKind kind, string name, string fqn, string file, string source, string from, string to)
    {
        string text = source.ReplaceLineEndings("\n");
        int start = text.IndexOf(from, StringComparison.Ordinal);
        int end = text.IndexOf(to, start, StringComparison.Ordinal) + to.Length;
        Assert.True(start >= 0 && end > start, fqn);
        graph.AddNode(SymbolNode.Create(kind, name, fqn, file, new SourceSpan(start, end)));
    }
}
