using Slnmap.Core.Graph;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// Direct unit tests against <see cref="CrossStackLinker"/> (cross-stack-linker-implementation.md
/// Part 4): small hand-built graphs, no full solution analysis, exercising the §Q2.2 precedence
/// shapes and the six-outcome taxonomy's edge cases the fixture-based
/// <c>CrossStackLinkerGapTests</c> don't specifically isolate.
/// </summary>
public sealed class CrossStackLinkerTests
{
    private static SymbolNode Endpoint(string verb, string template) =>
        SymbolNode.Create(NodeKind.Endpoint, template, $"{verb} {template}", "Endpoints.cs", new SourceSpan(0, 1));

    private static SymbolNode CallSite(string verb, string template, string location = "src/x.ts:1:1") =>
        SymbolNode.Create(NodeKind.FrontendCallSite, template, $"{verb} {location}", "x.ts", new SourceSpan(0, 1));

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

    [Fact]
    public void Precedence_LiteralCallSite_LiteralVsParamSiblings_ResolvesToTheLiteral()
    {
        var literalEndpoint = Endpoint("GET", "/api/AccountProfiles/current");
        var paramEndpoint = Endpoint("GET", "/api/AccountProfiles/{id}");
        var callSite = CallSite("GET", "/AccountProfiles/current");

        var result = LinkSingle(callSite, literalEndpoint, paramEndpoint);

        Assert.Equal(CallSiteLinkOutcome.PrecedenceResolved, result.Outcome);
        Assert.Equal([literalEndpoint], result.Endpoints);
    }

    [Fact]
    public void Precedence_LiteralCallSite_ConstrainedParamSibling_LiteralStillWins()
    {
        // Mirrors real production data: /RecurringOrders/stats/summary (literal) vs
        // /RecurringOrders/{month:int}/{year:int} (2 constrained holes). Route constraints apply:
        // ':int' can never bind "stats", so the constrained sibling is not a candidate at all --
        // the literal is the only match (Unique), no precedence needed.
        var literalEndpoint = Endpoint("GET", "/api/RecurringOrders/stats/summary");
        var constrainedParamEndpoint = Endpoint("GET", "/api/RecurringOrders/{month:int}/{year:int}");
        var callSite = CallSite("GET", "/RecurringOrders/stats/summary");

        var result = LinkSingle(callSite, literalEndpoint, constrainedParamEndpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([literalEndpoint], result.Endpoints);
    }

    [Fact]
    public void Precedence_CallSiteHoleAtTheOnlyDifferingPosition_CannotResolve_BecomesSetEdge()
    {
        // The call site itself has NO known runtime value at the differing position -- the same
        // shape as real fan-out, and the linker deliberately does not distinguish the two.
        var literalEndpoint = Endpoint("GET", "/api/CartSnapshots/my-carts");
        var paramEndpoint = Endpoint("GET", "/api/CartSnapshots/{id}");
        var callSite = CallSite("GET", "/CartSnapshots/{*}");

        var result = LinkSingle(callSite, literalEndpoint, paramEndpoint);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
        Assert.Contains(literalEndpoint, result.Endpoints);
        Assert.Contains(paramEndpoint, result.Endpoints);
    }

    [Fact]
    public void Precedence_TwoParamEndpointsWithDifferentNames_AreIndistinguishable_BecomesSetEdge()
    {
        // {id} and {sellerId} both normalize to the identical "{x}" skeleton segment -- there is
        // no differing NORMALIZED position between them at all, so precedence has nothing to
        // compare (this is not the same code path as "call site has a hole"; here even a
        // literal call site can't disambiguate two candidates the normalizer can't tell apart).
        var paramEndpointA = Endpoint("GET", "/api/Widgets/{id}");
        var paramEndpointB = Endpoint("GET", "/api/Widgets/{widgetId}");
        var callSite = CallSite("GET", "/Widgets/42");

        var result = LinkSingle(callSite, paramEndpointA, paramEndpointB);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
    }

    [Fact]
    public void FanOut_ThreeLiteralSiblings_CallSiteHole_LinksToAllThreeAndOnlyThose()
    {
        // The real OrderQueue shape: exactly 3 registered endpoints, one call site with a hole.
        var pickups = Endpoint("POST", "/api/OrderQueue/pickups/{taskId}/reminder");
        var risks = Endpoint("POST", "/api/OrderQueue/carts/{taskId}/reminder");
        var refunds = Endpoint("POST", "/api/OrderQueue/refunds/{taskId}/reminder");
        var callSite = CallSite("POST", "/OrderQueue/{*}/{*}/reminder");

        var result = LinkSingle(callSite, pickups, risks, refunds);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(3, result.Endpoints.Count);
        Assert.Contains(pickups, result.Endpoints);
        Assert.Contains(risks, result.Endpoints);
        Assert.Contains(refunds, result.Endpoints);
    }

    [Fact]
    public void VerbGate_UnknownVerb_IsCountedNotLinked_EvenWithAPerfectSkeletonMatch()
    {
        // A bare fetch(url, { method: computeMethod() }) -- the verb is genuinely unknown, never
        // guessed, even when exactly one endpoint would otherwise skeleton-match uniquely.
        var endpoint = Endpoint("GET", "/api/Sellers");
        var callSite = CallSite("UNKNOWN", "/Sellers");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.UnknownVerb, result.Outcome);
        Assert.Empty(result.Endpoints);
    }

    [Fact]
    public void VerbGate_ExactCaseSensitiveEquality_DifferentVerbNeverLinks()
    {
        var getEndpoint = Endpoint("GET", "/api/Sellers");
        var deleteCallSite = CallSite("DELETE", "/Sellers");

        var result = LinkSingle(deleteCallSite, getEndpoint);

        Assert.Equal(CallSiteLinkOutcome.VerbMismatch, result.Outcome);
        Assert.Empty(result.Endpoints);
    }

    [Fact]
    public void NoSkeletonMatch_DifferentSegmentCount_IsOrphanNotVerbMismatch()
    {
        var endpoint = Endpoint("GET", "/api/Sellers");
        var callSite = CallSite("GET", "/Sellers/Reports/Export");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.Empty(result.Endpoints);
    }

    // ── v0.13.0: absolute-URL call sites (reports/ts-http-wrapper-resolution-report.md's
    // follow-up finding — resolveHttpWrapper can now resolve a template like
    // `https://host/api/x`, which the linker previously could never match at all) ──────────

    [Fact]
    public void AbsoluteUrl_CallSite_LinksToARelativeEndpoint_HostStrippedForMatching()
    {
        // The exact regression the follow-up asked for: an absolute-URL call site MUST link to
        // its relative backend endpoint.
        var endpoint = Endpoint("GET", "/api/articles/{slug}");
        var callSite = CallSite("GET", "https://conduit.productionready.io/api/articles/{*}");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
        Assert.Equal("conduit.productionready.io", result.Host);
    }

    [Fact]
    public void AbsoluteUrl_CallSite_DoesNotGetTheBasePathPrefixAppliedToIt()
    {
        // An absolute URL already specifies its own root -- prepending the assumed "/api" base
        // path the way a bare relative call site would get is wrong for an absolute URL (it
        // would have to match "/api/api/articles", which the real endpoint never registers).
        var endpoint = Endpoint("GET", "/api/articles");
        var callSite = CallSite("GET", "https://conduit.productionready.io/articles");

        var result = LinkSingle(callSite, endpoint);

        // The call site's OWN path is "/articles" (no /api) -- matching it against the
        // "/api"-prefixed endpoint fails, exactly as a relative "/articles" call site would if
        // basePathPrefix weren't applied. This proves the base-path dance is skipped, not
        // silently double-applied to produce a false match.
        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
    }

    [Fact]
    public void AbsoluteUrl_GenuinelyExternalHost_StillLinksByPath_ButCarriesItsHostVisibly()
    {
        // A call site that happens to hit a COMPLETELY different, external API (not this
        // backend at all) -- the linker has no way to know "which host is the real backend", so
        // it links purely structurally by path, and the mismatched host is surfaced on the
        // result rather than silently hidden, so a human can notice something is off.
        var endpoint = Endpoint("POST", "/api/charges");
        var callSite = CallSite("POST", "https://api.totally-unrelated-payments.example/api/charges");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
        Assert.Equal("api.totally-unrelated-payments.example", result.Host);
    }

    [Fact]
    public void AbsoluteUrl_AmbiguousHost_EmptyHost_NeverGuessed_NotLinkedToAnything()
    {
        var endpoint = Endpoint("GET", "/api/sellers");
        var callSite = CallSite("GET", "https:///api/sellers"); // empty host

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.AmbiguousHost, result.Outcome);
        Assert.Empty(result.Endpoints);
        Assert.Null(result.Host);
        Assert.NotNull(result.AmbiguityReason);
    }

    [Fact]
    public void AbsoluteUrl_OrdinaryRelativeCallSite_HasNoHost_UnaffectedByThisFeature()
    {
        var endpoint = Endpoint("GET", "/api/sellers");
        var callSite = CallSite("GET", "/sellers");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Null(result.Host);
    }

    // ── v0.13.1: strip-prefix fallback (reports/v0130-regression-investigation-0of22-realworld.md,
    // fix A) — a real backend can register routes WITHOUT the base-path segment the frontend's
    // absolute-URL base bakes in (an ASP.NET IApplicationModelConvention injecting it at
    // runtime, invisible to static extraction) ─────────────────────────────────────────────

    [Fact]
    public void AbsoluteUrl_RealWorldShape_BackendMissingApiPrefix_LinksViaStrippedFallback_AndIsMarked()
    {
        // PERMANENT regression fixture: the exact real-world shape that was 0/22 before this fix.
        // gothinkster/aspnetcore-realworld-example-app's controllers are attribute-routed WITHOUT
        // "/api" ([Route("articles")]) — the prefix is injected at runtime by an
        // IApplicationModelConvention, invisible to static endpoint extraction. The real
        // frontend's API_ROOT bakes "/api" into every absolute URL it builds. Must never
        // silently regress back to NoSkeletonMatch, and the link must be visibly marked as
        // inferred — never identical to a literal match.
        var endpoint = Endpoint("GET", "/articles/{slug}"); // as extracted: no /api prefix at all
        var callSite = CallSite("GET", "https://conduit.productionready.io/api/articles/{*}");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([endpoint], result.Endpoints);
        Assert.Equal("conduit.productionready.io", result.Host);
        Assert.True(result.ViaPrefixStripped, "an inferred (prefix-stripped) link must never look identical to a literal one");
    }

    [Fact]
    public void AbsoluteUrl_AsAuthoredMatchTakesPriority_StrippedFallbackNeverEvenConsidered()
    {
        // Sequential fallback, not parallel preference: when the call site's own (as-authored)
        // path already matches a real endpoint, that is THE answer — literal, never marked as
        // inferred — even if a stripped-prefix endpoint also happens to exist elsewhere for a
        // DIFFERENT verb (which must not leak in as a false VerbMismatch/ambiguity either).
        var asAuthoredEndpoint = Endpoint("GET", "/api/articles");
        var callSite = CallSite("GET", "https://conduit.productionready.io/api/articles");

        var result = LinkSingle(callSite, asAuthoredEndpoint);

        Assert.Equal(CallSiteLinkOutcome.Unique, result.Outcome);
        Assert.Equal([asAuthoredEndpoint], result.Endpoints);
        Assert.False(result.ViaPrefixStripped, "a literal as-authored match must never be marked as inferred");
    }

    [Fact]
    public void AbsoluteUrl_BothAsAuthoredAndStrippedCandidatesMatch_DisclosedAsAmbiguity_NeverAGuess()
    {
        // A real backend could register BOTH "/api/articles" (matching the call site's own path
        // as-authored) AND "/articles" (matching the stripped fallback) — e.g. two separate route
        // groups. Neither is silently preferred; disclosed via the same "prefix-ambiguous" shape
        // the relative-path add-prefix case already uses (v0.12.3).
        var withPrefixEndpoint = Endpoint("GET", "/api/articles");
        var strippedEndpoint = Endpoint("GET", "/articles");
        var callSite = CallSite("GET", "https://conduit.productionready.io/api/articles");

        var result = LinkSingle(callSite, withPrefixEndpoint, strippedEndpoint);

        Assert.Equal(CallSiteLinkOutcome.SetEdge, result.Outcome);
        Assert.Equal(2, result.Endpoints.Count);
        Assert.Contains(withPrefixEndpoint, result.Endpoints);
        Assert.Contains(strippedEndpoint, result.Endpoints);
        Assert.NotNull(result.AmbiguityReason);
        Assert.Contains("prefix-ambiguous", result.AmbiguityReason, StringComparison.Ordinal);
        Assert.False(result.ViaPrefixStripped, "the ambiguous case is disclosed via AmbiguityReason, not marked as a clean stripped-path link");
    }

    [Fact]
    public void AbsoluteUrl_GenuinelyExternalUrl_NoMatchingLocalPathEitherCandidate_StaysNoSkeletonMatch()
    {
        // The strip-prefix fallback IS attempted (the call site's path starts with "/api"), but
        // neither the as-authored nor the stripped candidate corresponds to anything registered
        // locally — must not manufacture a false match out of nothing.
        var endpoint = Endpoint("GET", "/articles");
        var callSite = CallSite("GET", "https://api.stripe.com/api/v1/charges");

        var result = LinkSingle(callSite, endpoint);

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.Empty(result.Endpoints);
        Assert.Equal("api.stripe.com", result.Host);
        Assert.False(result.ViaPrefixStripped);
    }

    [Fact]
    public void AbsoluteUrl_StrippedFallback_Disabled_WhenBasePathPrefixIsEmpty()
    {
        // --base-path "" opts out of ALL base-path guessing -- must disable the strip fallback
        // too, the same "opt out entirely" contract the relative-path add-prefix flow already
        // honors.
        var endpoint = Endpoint("GET", "/articles/{slug}");
        var callSite = CallSite("GET", "https://conduit.productionready.io/api/articles/{*}");

        var graph = new CodeGraph();
        graph.AddNode(callSite);
        graph.AddNode(endpoint);
        var result = Assert.Single(CrossStackLinker.Link(graph, basePathPrefix: ""));

        Assert.Equal(CallSiteLinkOutcome.NoSkeletonMatch, result.Outcome);
        Assert.False(result.ViaPrefixStripped);
    }

    [Fact]
    public void Link_IsIdempotent_SameGraphTwiceProducesIdenticalResults()
    {
        var literalEndpoint = Endpoint("GET", "/api/AccountProfiles/current");
        var paramEndpoint = Endpoint("GET", "/api/AccountProfiles/{id}");
        var callSite = CallSite("GET", "/AccountProfiles/current");
        var graph = new CodeGraph();
        graph.AddNode(callSite);
        graph.AddNode(literalEndpoint);
        graph.AddNode(paramEndpoint);

        var first = CrossStackLinker.Link(graph);
        var second = CrossStackLinker.Link(graph);

        Assert.Equal(CrossStackLinker.ToEdges(first).ToHashSet(), CrossStackLinker.ToEdges(second).ToHashSet());
    }
}
