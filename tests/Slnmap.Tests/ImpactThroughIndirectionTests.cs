using Slnmap.Core.Graph;
using Slnmap.Core.Storage;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// impact_analysis across the two places where no edge points at the code that runs: a caller that
/// holds an interface, and a mediator handler that is reached only through its request type.
/// </summary>
public sealed class ImpactThroughIndirectionTests
{
    private const string Dir = "C:/repo/App/";

    [Fact]
    public async Task ImplementingMember_IncludesTheCallersOfItsInterfaceMember()
    {
        var graph = new CodeGraph();
        var (_, implementation) = Resolver(graph);
        var caller = Method(graph, "App.Caller", "App.Caller.Run()");
        Build.Edge(graph, caller, Find(graph, "App.IResolver.Resolve()"), RelationshipKind.Calls);

        string result = await Impact(graph, implementation.Fqn);

        Assert.Contains("App.Caller.Run()", result, StringComparison.Ordinal);
        Assert.Contains("Includes callers through the interface member it implements: App.IResolver.Resolve()", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandlerClass_ContinuesFromItsRequestToTheEndpoint()
    {
        var graph = new CodeGraph();
        var (handler, _) = HandlerWithEndpoint(graph);

        string result = await Impact(graph, handler.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
        Assert.Contains("Continues through 1 mediator request type(s)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceBehindAnInterface_CalledByAHandler_ReachesTheEndpoint()
    {
        var graph = new CodeGraph();
        var (_, implementation) = Resolver(graph);
        var (_, handle) = HandlerWithEndpoint(graph);
        Build.Edge(graph, handle, Find(graph, "App.IResolver.Resolve()"), RelationshipKind.Calls);

        string result = await Impact(graph, implementation.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterfaceInTheMiddleOfTheChain_IsCrossedToo()
    {
        // Helper.Compute <- Resolver.Resolve : IResolver.Resolve <- CreateOrderHandler.Handle : CreateOrder <- endpoint
        var graph = new CodeGraph();
        var (_, implementation) = Resolver(graph);
        var helper = Method(graph, "App.Helper", "App.Helper.Compute()");
        Build.Edge(graph, implementation, helper, RelationshipKind.Calls);
        var (_, handle) = HandlerWithEndpoint(graph);
        Build.Edge(graph, handle, Find(graph, "App.IResolver.Resolve()"), RelationshipKind.Calls);

        string result = await Impact(graph, helper.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandlerThatSendsAnotherRequest_IsFollowedToItsOwnEndpoint()
    {
        // CreateOrderHandler : CreateOrder <- ImportHandler.Build <- ImportHandler.Handle : Import <- POST /api/import
        var graph = new CodeGraph();
        var (handler, _) = HandlerWithEndpoint(graph);
        var (_, importHandle) = HandlerWithEndpoint(graph, request: "App.Import", route: "POST /api/import", controller: "App.Imports");
        var build = Node(graph, NodeKind.Method, "App.ImportHandler.Build()");
        Build.Edge(graph, Find(graph, "App.ImportHandler"), build, RelationshipKind.Contains);
        Build.Edge(graph, build, Find(graph, "App.CreateOrder"), RelationshipKind.References);
        Build.Edge(graph, importHandle, build, RelationshipKind.Calls);

        string result = await Impact(graph, handler.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
        Assert.Contains("[Endpoint] POST /api/import", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemberThatNamesTheRequestForAConstant_SendsNothing()
    {
        // CreateOrderHandler : CreateOrder <- PreviewHandler.Check, for CreateOrder.MaxLines only <- POST /api/preview
        var graph = new CodeGraph();
        var (handler, _) = HandlerWithEndpoint(graph);
        var (_, previewHandle) = HandlerWithEndpoint(graph, request: "App.Preview", route: "POST /api/preview", controller: "App.Previews");
        Build.Edge(graph, previewHandle, Find(graph, "App.CreateOrder"), RelationshipKind.References);
        Build.Edge(graph, previewHandle, Find(graph, "App.CreateOrder"), RelationshipKind.NamesOnly);

        string result = await Impact(graph, handler.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/preview", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("App.CreateOrderHandler", null)]
    [InlineData("App.CreateOrderValidator", "FluentValidation.AbstractValidator")]
    public async Task WhatHandlesOrValidatesARequest_DoesNotSendIt(string type, string? externalBase)
    {
        // Helper.Compute <- CreateOrderHandler.Handle : CreateOrder <- the type itself, in its base list <- PreviewHandler.Handle, for a limit it holds
        var graph = new CodeGraph();
        var (_, handle) = HandlerWithEndpoint(graph);
        var helper = Method(graph, "App.Helper", "App.Helper.Compute()");
        Build.Edge(graph, handle, helper, RelationshipKind.Calls);
        var (_, previewHandle) = HandlerWithEndpoint(graph, request: "App.Preview", route: "POST /api/preview", controller: "App.Previews");
        if (externalBase is not null)
        {
            var validator = SymbolNode.Create(NodeKind.Class, "CreateOrderValidator", type, Dir + "CreateOrderValidator.cs", new SourceSpan(0, 1), memberFlags: "external-base");
            graph.AddNode(validator);
            graph.AddExternalBase(new ExternalBase(validator.Id, externalBase + "<T>", "FluentValidation", null, ExternalBaseKinds.BaseClass, validator.FilePath!, 0) { ConstructedFqn = externalBase + "<App.CreateOrder>" });
        }

        Build.Edge(graph, Find(graph, type), Find(graph, "App.CreateOrder"), RelationshipKind.References);
        Build.Edge(graph, previewHandle, Find(graph, type), RelationshipKind.References);

        string result = await Impact(graph, helper.Fqn);

        Assert.Contains("[Endpoint] POST /api/orders", result, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/preview", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherGenericBase_IsNotTakenForAHandler()
    {
        var graph = new CodeGraph();
        var (handler, _) = HandlerWithEndpoint(graph, "FluentValidation.IValidator<T>", "FluentValidation.IValidator<App.CreateOrder>");

        string result = await Impact(graph, handler.Fqn);

        Assert.DoesNotContain("[Endpoint]", result, StringComparison.Ordinal);
        Assert.DoesNotContain("mediator request", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedComponent_ReachesARoutePageBeyondDepthFive()
    {
        var graph = new CodeGraph();
        var shared = Node(graph, NodeKind.FrontendComponent, "src/ui/Money.tsx#Money");
        var current = shared;
        for (int i = 1; i <= 8; i++)
        {
            var parent = Node(graph, NodeKind.FrontendComponent, $"src/features/L{i}.tsx#L{i}");
            Build.Edge(graph, parent, current, RelationshipKind.Renders);
            current = parent;
        }

        Build.Edge(graph, Node(graph, NodeKind.FrontendComponent, "src/app/[lang]/(shop)/cart/page.tsx#CartPage"), current, RelationshipKind.Renders);
        Build.Edge(graph, Node(graph, NodeKind.FrontendComponent, "src/features/homepage.tsx#Homepage"), current, RelationshipKind.Renders);

        string result = await Impact(graph, shared.Fqn);

        Assert.Contains("Route pages reached (1):\n  src/app/[lang]/(shop)/cart/page.tsx", result.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("Stops at depth", result, StringComparison.Ordinal);
    }

    private static async Task<string> Impact(CodeGraph graph, string fqn)
    {
        await using var test = await TestGraph.CreateAsync(graph);
        return await test.Queries.ImpactAnalysisAsync(fqn);
    }

    private static (SymbolNode Interface, SymbolNode Member) Resolver(CodeGraph graph)
    {
        var contract = Node(graph, NodeKind.Interface, "App.IResolver");
        Build.Edge(graph, contract, Node(graph, NodeKind.Method, "App.IResolver.Resolve()"), RelationshipKind.Contains);
        var implementation = Method(graph, "App.Resolver", "App.Resolver.Resolve()");
        Build.Edge(graph, Find(graph, "App.Resolver"), contract, RelationshipKind.Implements);
        return (contract, implementation);
    }

    /// <summary>route → controller.Run(request) and requestHandler : IRequestHandler&lt;request, int&gt;.</summary>
    private static (SymbolNode Handler, SymbolNode Handle) HandlerWithEndpoint(
        CodeGraph graph,
        string baseFqn = "Mediator.IRequestHandler<TRequest, TResponse>",
        string? constructed = null,
        string request = "App.CreateOrder",
        string route = "POST /api/orders",
        string controller = "App.Orders")
    {
        var record = Node(graph, NodeKind.Record, request);
        var handle = Method(graph, $"{request}Handler", $"{request}Handler.Handle({request})");
        var handler = Find(graph, $"{request}Handler");
        graph.AddExternalBase(new ExternalBase(handler.Id, baseFqn, "Mediator", "Mediator", ExternalBaseKinds.Interface, Dir + "App.cs", 1)
        {
            ConstructedFqn = constructed ?? $"Mediator.IRequestHandler<{request}, int>",
        });
        var action = Method(graph, controller, $"{controller}.Run({request})");
        Build.Edge(graph, action, record, RelationshipKind.References);
        Build.Edge(graph, Node(graph, NodeKind.Endpoint, route), action, RelationshipKind.HandledBy);
        return (handler, handle);
    }

    private static SymbolNode Method(CodeGraph graph, string type, string method)
    {
        var member = Node(graph, NodeKind.Method, method);
        Build.Edge(graph, Node(graph, NodeKind.Class, type), member, RelationshipKind.Contains);
        return member;
    }

    private static SymbolNode Node(CodeGraph graph, NodeKind kind, string fqn)
    {
        var node = Build.Node(kind, fqn, Dir + "App.cs");
        graph.AddNode(node);
        return node;
    }

    private static SymbolNode Find(CodeGraph graph, string fqn) => graph.Nodes.Single(n => n.Fqn == fqn);
}
