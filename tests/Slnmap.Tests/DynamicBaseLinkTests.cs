using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// v0.15.0: a call site whose template starts with an unresolved hole (<c>{*}/api/SellerPortal</c>,
/// from <c>`${apiUrl}/api/SellerPortal`</c> with a runtime-computed <c>apiUrl</c>) links by its
/// remainder, marked as inferred. Found on a production frontend, where it was an orphan.
/// </summary>
public sealed class DynamicBaseLinkTests
{
    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode CallSite(string verb, string template) =>
        SymbolNode.Create(NodeKind.FrontendCallSite, template, $"{verb} src/x.ts:1:1", "x.ts", new SourceSpan(0, 1));

    private static CallSiteLinkResult LinkSingle(SymbolNode callSite, params SymbolNode[] endpoints)
    {
        var graph = new CodeGraph();
        graph.AddNode(callSite);
        foreach (var e in endpoints)
        {
            graph.AddNode(e);
        }

        return Assert.Single(CrossStackLinker.Link(graph));
    }

    [Theory]
    [InlineData("{*}/api/SellerPortal", true, "/api/SellerPortal")]
    [InlineData("{*}/SellerPortal/{*}", true, "/SellerPortal/{*}")]
    // Holes only: the remainder would match every parameterized endpoint.
    [InlineData("{*}/{*}", false, "{*}/{*}")]
    [InlineData("{*}", false, "{*}")]
    // Not a whole leading segment.
    [InlineData("{*}users", false, "{*}users")]
    [InlineData("/api/{*}/x", false, "/api/{*}/x")]
    [InlineData("https://host/api/{*}", false, "https://host/api/{*}")]
    public void TrySplitDynamicBase_SplitsOnlyAWholeLeadingHoleWithALiteralAfterIt(string template, bool expected, string expectedRemainder)
    {
        Assert.Equal(expected, CrossStackLinker.TrySplitDynamicBase(template, out string remainder));
        Assert.Equal(expectedRemainder, remainder);
    }

    [Fact]
    public void LeadingHole_RemainderMatchesAsAuthored_LinksAndIsMarked()
    {
        // The production shape: the backend route carries /api, the remainder does too.
        var result = LinkSingle(CallSite("GET", "{*}/api/SellerPortal"), Endpoint("GET", "/api/SellerPortal"));

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.True(result.ViaDynamicBase);
        Assert.False(result.ViaPrefixStripped);
        Assert.Equal(" via dynamic-base path", result.InferredMarker);
    }

    [Fact]
    public void LeadingHole_RemainderMatchesWithTheBasePath_LinksAndIsMarked()
    {
        // The hole was the host and the base path is absorbed elsewhere: the ordinary relative flow.
        var result = LinkSingle(CallSite("GET", "{*}/SellerPortal"), Endpoint("GET", "/api/SellerPortal"));

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.True(result.ViaDynamicBase);
    }

    [Fact]
    public void LeadingHole_NoMatch_StaysAnHonestOrphan_Unmarked()
    {
        var result = LinkSingle(CallSite("GET", "{*}/api/Nothing"), Endpoint("GET", "/api/SellerPortal"));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.False(result.ViaDynamicBase);
        Assert.Equal(string.Empty, result.InferredMarker);
    }

    [Fact]
    public void LeadingHole_VerbMismatch_NamesTheConflictingEndpoint()
    {
        var result = LinkSingle(CallSite("POST", "{*}/api/SellerPortal"), Endpoint("GET", "/api/SellerPortal"));

        Assert.Equal(CallSiteLinkOutcome.VerbMismatch, result.Outcome);
        Assert.False(result.ViaDynamicBase);
        Assert.Equal("GET /api/SellerPortal", Assert.Single(result.ConflictingVerbEndpoints).Fqn);
    }

    [Fact]
    public void HolesOnly_LinksToNothing_AndSaysWhy()
    {
        // `${path}/${route}` fits every two-segment endpoint, which is no evidence for any of them.
        var result = LinkSingle(CallSite("GET", "{*}/{*}"), Endpoint("GET", "/api/{id}"), Endpoint("GET", "/api/SellerPortal"), Endpoint("GET", "/api"));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.Empty(result.Endpoints);
        Assert.Contains("every segment of the path is a runtime value", result.AmbiguityReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ALiteralRelativeCallSite_IsNeverMarked()
    {
        var result = LinkSingle(CallSite("GET", "/SellerPortal"), Endpoint("GET", "/api/SellerPortal"));

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.False(result.ViaDynamicBase);
        Assert.Equal(string.Empty, result.InferredMarker);
    }
}
