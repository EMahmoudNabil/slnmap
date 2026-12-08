using Slnmap.Analysis;
using Slnmap.Core.Analysis;
using Slnmap.Core.Graph;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// By-convention mapping pairs (schema v3), end to end against the real Mapster and AutoMapper
/// packages: the generic mapper calls are recognized by symbol and recorded as pairs, explicit
/// member configuration in the same fluent chain is read, unresolvable shapes are skipped, and
/// impact_analysis/find_usages of an entity property list the same-name DTO members as inferred.
/// </summary>
public sealed class ConventionMappingAnalysisTests : IClassFixture<ConventionMappingFixture>
{
    private readonly ConventionMappingFixture _fixture;

    public ConventionMappingAnalysisTests(ConventionMappingFixture fixture) => _fixture = fixture;

    private AnalysisSnapshot Snapshot => _fixture.Snapshot;

    private TestGraph Stored => _fixture.Stored!;

    private string MappingsFile => _fixture.MappingsFile;

    private MappingPair Pair(string source, string destination, string kind) =>
        Assert.Single(Snapshot.Graph.MappingPairs, p =>
            p.SourceFqn == "Demo.Sellers." + source && p.DestinationFqn == "Demo.Sellers." + destination && p.Kind == kind);

    [Fact]
    public void RecognizesEveryMapsterAndAutoMapperShape_BySymbol()
    {
        Assert.DoesNotContain(Snapshot.Graph.Disclosures, d => d.Kind == DisclosureKinds.ProjectNotRestored);

        var newConfig = Pair("Seller", "SellerSummaryDto", MappingPairKinds.MapsterNewConfig);
        Pair("Seller", "SellerAuditDto", MappingPairKinds.MapsterForType);
        Pair("PremiumSeller", "PremiumSellerDto", MappingPairKinds.MapsterNewConfig);   // TypeAdapterConfig<S, D>.NewConfig()
        Pair("Seller", "SellerCardDto", MappingPairKinds.MapsterAdapt);
        Pair("Seller", "SellerSummaryDto", MappingPairKinds.MapsterAdapt);              // List<Seller> -> List<SellerSummaryDto>, element-wise
        Pair("Seller", "SellerSummaryDto", MappingPairKinds.MapsterProjectToType);
        Pair("Seller", "SellerPatch", MappingPairKinds.MapsterAdapt);                   // seller.Adapt(patch)
        Pair("Seller", "SellerExportRow", MappingPairKinds.AutoMapperCreateMap);
        Pair("Seller", "SellerProfileDto", MappingPairKinds.AutoMapperCreateMap);
        Pair("SellerProfileDto", "Seller", MappingPairKinds.AutoMapperReverseMap);

        // Located at the call's own name, attributed to the enclosing member.
        string text = File.ReadAllText(MappingsFile);
        Assert.Equal(text.IndexOf("NewConfig<Seller, SellerSummaryDto>", StringComparison.Ordinal), newConfig.SpanStart);
        var caller = Assert.Single(Snapshot.Graph.Nodes, n => n.Id == newConfig.CallerId);
        Assert.Equal("Demo.Sellers.SellerMappingRegister.Register(Mapster.TypeAdapterConfig)", caller.Fqn);
    }

    [Fact]
    public void SkipsWhatCannotBeResolved()
    {
        // source.Adapt<D>() on an object, Adapt<T>() and a type mapped onto itself: nothing recorded.
        Assert.Equal(10, Snapshot.Graph.MappingPairs.Count());
        Assert.DoesNotContain(Snapshot.Graph.MappingPairs, p => p.SourceFqn == p.DestinationFqn);
    }

    [Fact]
    public void RecordsWritableDestinationMembers_IncludingPositionalRecordParameters()
    {
        Assert.Equal("Id,contactEmail", Pair("Seller", "SellerCardDto", MappingPairKinds.MapsterAdapt).DestinationMembers);

        // Inherited members of the destination count (Seller's Id comes from AuditedEntity).
        Assert.Equal("ContactEmail,DisplayName,Phone,Id", Pair("SellerProfileDto", "Seller", MappingPairKinds.AutoMapperReverseMap).DestinationMembers);
    }

    [Fact]
    public void ReadsTheExplicitMemberConfigurationOfTheFluentChain()
    {
        Assert.Equal("Label:map", Pair("Seller", "SellerSummaryDto", MappingPairKinds.MapsterNewConfig).ConfiguredMembers);
        Assert.Equal("ContactEmail:ignore", Pair("Seller", "SellerAuditDto", MappingPairKinds.MapsterForType).ConfiguredMembers);
        Assert.Equal("*:ignore;Tier:map", Pair("PremiumSeller", "PremiumSellerDto", MappingPairKinds.MapsterNewConfig).ConfiguredMembers);
        Assert.Equal("DisplayName:map", Pair("Seller", "SellerExportRow", MappingPairKinds.AutoMapperCreateMap).ConfiguredMembers);

        // The chain after ReverseMap() configures the reverse pair, not the forward one.
        Assert.Null(Pair("Seller", "SellerProfileDto", MappingPairKinds.AutoMapperCreateMap).ConfiguredMembers);
    }

    [Fact]
    public async Task ImpactAnalysis_OfAnEntityProperty_ListsSameNameDtoMembers_AsInferred_InTheirOwnSection()
    {
        string result = await Stored.Queries.ImpactAnalysisAsync("Demo.Sellers.Seller.ContactEmail");

        int section = result.IndexOf("Possible by-convention mappings", StringComparison.Ordinal);
        Assert.True(section > 0, result);
        string real = result[..section];
        string inferred = result[section..];

        // Never mixed with (or counted as) a real reference.
        Assert.DoesNotContain("SellerSummaryDto.ContactEmail", real, StringComparison.Ordinal);
        Assert.Contains("INFERRED", inferred, StringComparison.Ordinal);
        Assert.Contains(
            "[inferred] Demo.Sellers.SellerSummaryDto.ContactEmail — possible by-convention mapping (Mapster NewConfig<Seller, SellerSummaryDto> at "
            + MappingsFile + ":10; +2 more site(s)",
            inferred,
            StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Sellers.SellerCardDto.contactEmail — possible by-convention mapping (Mapster Seller.Adapt<SellerCardDto>", inferred, StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Sellers.SellerExportRow.ContactEmail — possible by-convention mapping (AutoMapper CreateMap<Seller, SellerExportRow>", inferred, StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Sellers.SellerProfileDto.ContactEmail", inferred, StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Sellers.SellerPatch.ContactEmail", inferred, StringComparison.Ordinal);

        // Explicitly configured members are named as such, never presented as filled by name.
        Assert.Contains(
            "Demo.Sellers.SellerAuditDto.ContactEmail — explicitly ignored in Mapster ForType<Seller, SellerAuditDto> at " + MappingsFile + ":13",
            inferred,
            StringComparison.Ordinal);
        Assert.Contains("Demo.Sellers.PremiumSellerDto.ContactEmail — explicitly ignored in Mapster NewConfig<PremiumSeller, PremiumSellerDto>", inferred, StringComparison.Ordinal);
        Assert.DoesNotContain("[inferred] Demo.Sellers.SellerAuditDto", inferred, StringComparison.Ordinal);
        Assert.DoesNotContain("[inferred] Demo.Sellers.PremiumSellerDto", inferred, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImpactAnalysis_OfABaseClassProperty_FollowsTheTypesDerivingFromIt()
    {
        string result = await Stored.Queries.ImpactAnalysisAsync("Demo.Sellers.AuditedEntity.Id");

        Assert.Contains("[inferred] Demo.Sellers.SellerSummaryDto.Id", result, StringComparison.Ordinal);
        Assert.Contains("[inferred] Demo.Sellers.SellerCardDto.Id", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImpactAnalysis_OfAnExplicitlyMappedDestinationMember_IsNotInferred()
    {
        // .Map(dest => dest.Label, src => src.DisplayName) is a real reference to DisplayName, and
        // SellerSummaryDto has no member named DisplayName; SellerExportRow's is mapped explicitly.
        string result = await Stored.Queries.ImpactAnalysisAsync("Demo.Sellers.Seller.DisplayName");

        Assert.Contains("SellerMappingRegister.Register", result, StringComparison.Ordinal);
        Assert.DoesNotContain("SellerSummaryDto", result, StringComparison.Ordinal);
        Assert.Contains("Demo.Sellers.SellerExportRow.DisplayName — explicitly mapped in AutoMapper CreateMap<Seller, SellerExportRow>", result, StringComparison.Ordinal);
        Assert.DoesNotContain("[inferred] Demo.Sellers.SellerExportRow", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindUsages_ListsTheMappingSitesThatMayReadTheMemberByName_AsInferred()
    {
        string result = await Stored.Queries.FindUsagesAsync("Demo.Sellers.Seller.ContactEmail");

        Assert.Contains("Possible by-convention reads", result, StringComparison.Ordinal);
        Assert.Contains(
            "[inferred] [Method] Demo.Sellers.SellerQueries.Card(Demo.Sellers.Seller) — " + MappingsFile
            + ":42 — Mapster Seller.Adapt<SellerCardDto> → Demo.Sellers.SellerCardDto.contactEmail",
            result,
            StringComparison.Ordinal);
        Assert.Contains(
            "[inferred] [Method] Demo.Sellers.SellerQueries.Query(System.Linq.IQueryable<Demo.Sellers.Seller>) — " + MappingsFile
            + ":46 — Mapster IQueryable<Seller>.ProjectToType<SellerSummaryDto> → Demo.Sellers.SellerSummaryDto.ContactEmail",
            result,
            StringComparison.Ordinal);
        Assert.DoesNotContain("[inferred] [Method] Demo.Sellers.SellerMappingRegister.Register(Mapster.TypeAdapterConfig) — " + MappingsFile + ":13", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Store_RoundTripsThePairs()
    {
        var loaded = await Stored.Store.LoadGraphAsync();
        Assert.True(loaded.FactsEqual(Snapshot.Graph));
        Assert.Equal(Snapshot.Graph.FactCount, loaded.FactCount);
    }
}

/// <summary>Restores and analyzes a small Mapster + AutoMapper project once for the whole class.</summary>
public sealed class ConventionMappingFixture : IAsyncLifetime
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Mapster" Version="10.0.14" />
            <PackageReference Include="AutoMapper" Version="16.1.1" />
          </ItemGroup>
        </Project>
        """;

    private const string Model = """
        namespace Demo.Sellers;

        public abstract class AuditedEntity
        {
            public Guid Id { get; set; }
        }

        public class Seller : AuditedEntity
        {
            public string ContactEmail { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string Phone { get; set; } = "";
        }

        public class PremiumSeller : Seller
        {
            public int Tier { get; set; }
        }

        public class SellerSummaryDto
        {
            public Guid Id { get; set; }
            public string ContactEmail { get; set; } = "";
            public string Label { get; set; } = "";
        }

        public sealed record SellerCardDto(Guid Id, string contactEmail);

        public class SellerAuditDto
        {
            public string ContactEmail { get; set; } = "";
            public string Phone { get; set; } = "";
        }

        public class SellerExportRow
        {
            public string ContactEmail { get; set; } = "";
            public string DisplayName { get; set; } = "";
        }

        public class SellerProfileDto
        {
            public string ContactEmail { get; set; } = "";
        }

        public class PremiumSellerDto
        {
            public string ContactEmail { get; set; } = "";
            public int Tier { get; set; }
        }

        public class SellerPatch
        {
            public string ContactEmail { get; set; } = "";
        }
        """;

    private const string Mappings = """
        using AutoMapper;
        using Mapster;

        namespace Demo.Sellers;

        public sealed class SellerMappingRegister : IRegister
        {
            public void Register(TypeAdapterConfig config)
            {
                config.NewConfig<Seller, SellerSummaryDto>()
                    .Map(dest => dest.Label, src => src.DisplayName);

                config.ForType<Seller, SellerAuditDto>()
                    .Ignore(dest => dest.ContactEmail);
            }
        }

        public static class SellerStaticMappings
        {
            public static void Configure()
            {
                TypeAdapterConfig<PremiumSeller, PremiumSellerDto>.NewConfig()
                    .IgnoreNonMapped(true)
                    .Map(dest => dest.Tier, src => src.Tier);
            }
        }

        public sealed class SellerProfile : Profile
        {
            public SellerProfile()
            {
                CreateMap<Seller, SellerExportRow>()
                    .ForMember(dest => dest.DisplayName, opt => opt.MapFrom(src => src.DisplayName.ToUpperInvariant()));

                CreateMap<Seller, SellerProfileDto>()
                    .ReverseMap();
            }
        }

        public sealed class SellerQueries
        {
            public SellerCardDto Card(Seller seller) => seller.Adapt<SellerCardDto>();

            public List<SellerSummaryDto> Summaries(List<Seller> sellers) => sellers.Adapt<List<SellerSummaryDto>>();

            public IQueryable<SellerSummaryDto> Query(IQueryable<Seller> sellers) => sellers.ProjectToType<SellerSummaryDto>();

            public void Patch(Seller seller, SellerPatch patch) => seller.Adapt(patch);

            // Unresolvable: the source is only known as object; a type parameter; a mapping to itself.
            public SellerSummaryDto Untyped(object source) => source.Adapt<SellerSummaryDto>();

            public T Generic<T>(Seller seller) => seller.Adapt<T>();

            public Seller Clone(Seller seller) => seller.Adapt<Seller>();
        }
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-mappings", Guid.NewGuid().ToString("N"));

    internal AnalysisSnapshot Snapshot { get; private set; } = null!;

    internal TestGraph? Stored { get; private set; }

    internal string MappingsFile => Path.Combine(_directory, "Mappings.cs");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        string csproj = Path.Combine(_directory, "Demo.csproj");
        File.WriteAllText(csproj, Project);
        File.WriteAllText(Path.Combine(_directory, "Model.cs"), Model);
        File.WriteAllText(MappingsFile, Mappings);
        DotNet.Run($"restore \"{csproj}\"", _directory);
        Snapshot = await new RoslynSolutionAnalyzer().AnalyzeAsync(csproj);
        Stored = await TestGraph.CreateAsync(Snapshot.Graph);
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

/// <summary>
/// Incremental re-analysis owns mapping pairs per file, like every other fact: a re-walked file's
/// pairs are evicted and recreated from its new text, an untouched file's are carried over, and the
/// result equals a full analysis of the edited project.
/// </summary>
public sealed class ConventionMappingIncrementalTests : IDisposable
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Mapster" Version="10.0.14" />
          </ItemGroup>
        </Project>
        """;

    private const string Model = """
        namespace Demo.Sellers;

        public class Seller
        {
            public Guid Id { get; set; }
            public string ContactEmail { get; set; } = "";
        }

        public class SellerDto
        {
            public string ContactEmail { get; set; } = "";
        }

        public class SellerCardDto
        {
            public Guid Id { get; set; }
            public string ContactEmail { get; set; } = "";
        }

        public class Buyer
        {
            public string DisplayName { get; set; } = "";
        }

        public class BuyerDto
        {
            public string DisplayName { get; set; } = "";
        }
        """;

    private const string BuyerMappings = """
        using Mapster;

        namespace Demo.Sellers;

        public sealed class BuyerMappingRegister : IRegister
        {
            public void Register(TypeAdapterConfig config)
            {
                config.NewConfig<Buyer, BuyerDto>();
            }
        }
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slnmap-mappings-incremental", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task EditingOneMappingFile_RecreatesItsPairs_KeepsTheOthers_AndMatchesAFullAnalysis()
    {
        Directory.CreateDirectory(_directory);
        string csproj = Path.Combine(_directory, "Demo.csproj");
        string sellerMappings = Path.Combine(_directory, "SellerMappings.cs");
        File.WriteAllText(csproj, Project);
        File.WriteAllText(Path.Combine(_directory, "Model.cs"), Model);
        File.WriteAllText(Path.Combine(_directory, "BuyerMappings.cs"), BuyerMappings);
        File.WriteAllText(sellerMappings, SellerMappings("config.NewConfig<Seller, SellerDto>();"));
        DotNet.Run($"restore \"{csproj}\"", _directory);
        var analyzer = new RoslynSolutionAnalyzer();

        var cold = await analyzer.AnalyzeAsync(csproj);
        Assert.Single(cold.Graph.MappingPairs, static p => p.DestinationFqn == "Demo.Sellers.SellerDto");
        var buyerPair = Assert.Single(cold.Graph.MappingPairs, static p => p.DestinationFqn == "Demo.Sellers.BuyerDto");

        File.WriteAllText(sellerMappings, SellerMappings("config.ForType<Seller, SellerCardDto>();"));
        var incremental = await analyzer.AnalyzeAsync(csproj, cold);

        Assert.True(
            incremental.Stats.DocumentsAnalyzed < cold.Stats.DocumentsAnalyzed,
            $"expected an incremental run, got {incremental.Stats.DocumentsAnalyzed} of {cold.Stats.DocumentsAnalyzed} documents re-walked");
        Assert.DoesNotContain(incremental.Graph.MappingPairs, static p => p.DestinationFqn == "Demo.Sellers.SellerDto");
        var recreated = Assert.Single(incremental.Graph.MappingPairs, static p => p.DestinationFqn == "Demo.Sellers.SellerCardDto");
        Assert.Equal(MappingPairKinds.MapsterForType, recreated.Kind);
        Assert.Equal(sellerMappings, recreated.FilePath);
        Assert.Contains(buyerPair, incremental.Graph.MappingPairs);

        var full = await new RoslynSolutionAnalyzer().AnalyzeAsync(csproj);
        Assert.True(full.Graph.FactsEqual(incremental.Graph), "incremental facts differ from a full analysis of the same text");
        Assert.Equal(full.Graph.FactCount, incremental.Graph.FactCount);
    }

    private static string SellerMappings(string registration) => $$"""
        using Mapster;

        namespace Demo.Sellers;

        public sealed class SellerMappingRegister : IRegister
        {
            public void Register(TypeAdapterConfig config)
            {
                {{registration}}
            }
        }
        """;
}
