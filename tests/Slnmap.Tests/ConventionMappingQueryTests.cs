using Microsoft.Data.Sqlite;
using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Slnmap.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The mapping-pair plumbing on synthetic graphs (schema v3): the fact formats, the fact-set
/// operations every rebuild relies on, the section's cap, and a graph that predates the table.
/// </summary>
public sealed class ConventionMappingQueryTests
{
    private const string Dir = "C:/repo/Lib/";

    [Fact]
    public void ConfiguredMembers_MatchCaseInsensitively_AndTheWildcardAppliesToTheRest()
    {
        string? configured = MappingConfiguredMembers.Format([("Label", "map"), ("*", "ignore")]);
        Assert.Equal("Label:map;*:ignore", configured);
        Assert.Equal("map", MappingConfiguredMembers.VerbFor(configured, "label"));
        Assert.Equal("ignore", MappingConfiguredMembers.VerbFor(configured, "ContactEmail"));
        Assert.Null(MappingConfiguredMembers.VerbFor(null, "ContactEmail"));
        Assert.Null(MappingConfiguredMembers.Format([]));
        Assert.Equal("contactEmail", MappingDestinationMembers.Find("Id,contactEmail", "ContactEmail"));
        Assert.Null(MappingDestinationMembers.Find("Id,Label", "ContactEmail"));
    }

    [Fact]
    public void FactOperations_CoverMappingPairs()
    {
        var pair = Pair("Demo.Seller", "Demo.SellerDto", "Mappings.cs", 10);
        var a = new CodeGraph();
        var b = new CodeGraph();
        b.AddMappingPair(pair);
        Assert.False(a.FactsEqual(b));
        Assert.Equal(1, b.FactCount);

        // Incremental eviction keeps a pair only when its owning file is kept.
        var kept = new CodeGraph();
        kept.CopyFactsFrom(b, file => file != "Mappings.cs");
        Assert.Empty(kept.MappingPairs);
        kept.CopyFactsFrom(b);
        Assert.True(kept.FactsEqual(b));
    }

    [Fact]
    public void FactOperations_CoverMappingPairsAndExternalBases_Together()
    {
        // Both schema v3 fact kinds go through the same operations every rebuild relies on, each
        // evicted by its own owning file only.
        var pair = Pair("Demo.Seller", "Demo.SellerDto", "Mappings.cs", 10);
        var externalBase = new ExternalBase(
            SymbolNode.CreateId(NodeKind.Class, "Demo.Seller"), "Acme.Audit.IAudited", "Acme.Audit", "Acme.Audit", ExternalBaseKinds.Interface, "Seller.cs", 3);
        var both = new CodeGraph();
        both.AddMappingPair(pair);
        both.AddExternalBase(externalBase);
        Assert.Equal(2, both.FactCount);

        var mappingsEvicted = new CodeGraph();
        mappingsEvicted.CopyFactsFrom(both, file => file != "Mappings.cs");
        Assert.Empty(mappingsEvicted.MappingPairs);
        Assert.Equal(externalBase, Assert.Single(mappingsEvicted.ExternalBases));
        Assert.False(mappingsEvicted.FactsEqual(both));

        var sellerEvicted = new CodeGraph();
        sellerEvicted.CopyFactsFrom(both, file => file != "Seller.cs");
        Assert.Equal(pair, Assert.Single(sellerEvicted.MappingPairs));
        Assert.Empty(sellerEvicted.ExternalBases);
        Assert.False(sellerEvicted.FactsEqual(both));

        var copy = new CodeGraph();
        copy.CopyFactsFrom(both);
        Assert.True(copy.FactsEqual(both));
        Assert.Equal(2, copy.FactCount);
    }

    [Fact]
    public async Task FindUsages_Paged_PrintsTheInferredSectionOnce_WithTheFirstPage()
    {
        // The section is about the member, not about one page of its usages: page one ends the list
        // with its paging footer and then the section; later pages carry the list alone.
        var (graph, email) = SellerGraph(pairs: 1);
        for (int i = 0; i < 55; i++)
        {
            var reader = Build.Node(NodeKind.Method, $"Demo.Reader{i:D2}.Read()", $"{Dir}Reader{i:D2}.cs", 1);
            graph.AddNode(reader);
            Build.Edge(graph, reader, email, RelationshipKind.References);
        }

        await using var test = await TestGraph.CreateAsync(graph);
        string first = await test.Queries.FindUsagesAsync("Demo.Seller.ContactEmail");
        string second = await test.Queries.FindUsagesAsync("Demo.Seller.ContactEmail", includeImplementations: false, offset: 50);

        int footer = first.IndexOf("...5 more; pass offset=50 for the next page.", StringComparison.Ordinal);
        int section = first.IndexOf("Possible by-convention reads (1 site(s))", StringComparison.Ordinal);
        Assert.True(footer > 0 && section > footer, first);
        Assert.StartsWith(
            "55 usage(s) of Demo.Seller.ContactEmail (by containing member, up to 50) (showing 51-55 of 55):", second, StringComparison.Ordinal);
        Assert.DoesNotContain("by-convention", second, StringComparison.Ordinal);

        // impact_analysis is not paged: its section is always there, after the dependents.
        string impact = await test.Queries.ImpactAnalysisAsync("Demo.Seller.ContactEmail");
        int dependents = impact.IndexOf("Demo.Reader00.Read()", StringComparison.Ordinal);
        int mappings = impact.IndexOf("Possible by-convention mappings (1)", StringComparison.Ordinal);
        Assert.True(dependents > 0 && mappings > dependents, impact);
    }

    [Fact]
    public async Task NoDependents_StillListsTheInferredMappings()
    {
        var (graph, _) = SellerGraph(pairs: 1);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ImpactAnalysisAsync("Demo.Seller.ContactEmail");

        Assert.StartsWith("Impact of changing Property Demo.Seller.ContactEmail: nothing else in the graph depends on it.", result, StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Dto0.ContactEmail — possible by-convention mapping (Mapster NewConfig<Seller, Dto0> at Mappings.cs:?)", result, StringComparison.Ordinal);

        string usages = await test.Queries.FindUsagesAsync("Demo.Seller.ContactEmail");
        Assert.StartsWith("No usages found for Demo.Seller.ContactEmail.", usages, StringComparison.Ordinal);
        Assert.Contains("Possible by-convention reads (1 site(s))", usages, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonMemberTargets_GetNoSection()
    {
        var (graph, _) = SellerGraph(pairs: 1);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ImpactAnalysisAsync("Demo.Seller");

        Assert.DoesNotContain("by-convention", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSectionIsCapped()
    {
        var (graph, _) = SellerGraph(pairs: 60);
        await using var test = await TestGraph.CreateAsync(graph);

        string result = await test.Queries.ImpactAnalysisAsync("Demo.Seller.ContactEmail");

        Assert.Contains("Possible by-convention mappings (60)", result, StringComparison.Ordinal);
        Assert.Equal(25, result.Split('\n').Count(l => l.StartsWith("  [inferred]", StringComparison.Ordinal)));
        Assert.Contains("  ...and 35 more.", result, StringComparison.Ordinal);
        Assert.True(result.Length < 12_000, $"output is {result.Length} chars");
    }

    [Fact]
    public async Task AGraphThatPredatesTheTable_SaysSo_InsteadOfAnsweringNone()
    {
        var (graph, _) = SellerGraph(pairs: 1);
        await using var test = await TestGraph.CreateAsync(graph);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = test.Store.DatabasePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE meta SET value = '2' WHERE key = '{MetaKeys.SchemaVersion}'; DROP TABLE mapping_pairs;";
            await command.ExecuteNonQueryAsync();
        }

        string result = await test.Queries.ImpactAnalysisAsync("Demo.Seller.ContactEmail");

        Assert.Contains("note: this graph predates by-convention mapping detection (schema 2)", result, StringComparison.Ordinal);
        Assert.Empty(await test.Store.GetMappingPairsFromTypeAsync(SymbolNode.CreateId(NodeKind.Class, "Demo.Seller")));
        Assert.Empty((await test.Store.LoadGraphAsync()).MappingPairs);
    }

    private static MappingPair Pair(string source, string destination, string file, int span) =>
        new(source, destination, MappingPairKinds.MapsterNewConfig, null, file, span, "Id,ContactEmail");

    /// <summary>Demo.Seller { ContactEmail } with <paramref name="pairs"/> NewConfig registrations onto Dto0..DtoN.</summary>
    private static (CodeGraph Graph, SymbolNode Member) SellerGraph(int pairs)
    {
        var graph = new CodeGraph();
        var project = Build.Node(NodeKind.Project, "Lib", Dir + "Lib.csproj");
        var seller = Build.Node(NodeKind.Class, "Demo.Seller", Dir + "Seller.cs");
        var email = Build.Node(NodeKind.Property, "Demo.Seller.ContactEmail", Dir + "Seller.cs", 5);
        graph.AddNode(project);
        graph.AddNode(seller);
        graph.AddNode(email);
        Build.Edge(graph, seller, email, RelationshipKind.Contains);
        for (int i = 0; i < pairs; i++)
        {
            graph.AddMappingPair(Pair("Demo.Seller", $"Demo.Dto{i}", "Mappings.cs", i));
        }

        return (graph, email);
    }
}
