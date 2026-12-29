using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Slnmap.Core.Provenance;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>Hosts the Slnmap MCP server over stdio.</summary>
public static class McpServerHost
{
    /// <summary>Runs the server until <paramref name="cancellationToken"/> is signalled or stdin closes.</summary>
    public static Task RunAsync(IGraphStore store, CancellationToken cancellationToken = default) =>
        RunAsync(store, fullOutput: false, cancellationToken: cancellationToken);

    /// <summary>
    /// The tools an agent needs for daily work. Every tool definition is sent with every request the agent
    /// makes, used or not, so the ones for a rare question are left to <c>slnmap serve --tools all</c>.
    /// </summary>
    internal static readonly IReadOnlySet<string> CoreTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "find_symbol", "find_usages", "impact_analysis", "find_implementations", "find_endpoint", "explain", "changes",
    };

    /// <summary>Sent once per session. Without it an agent greps first and checks the graph's answers with grep again.</summary>
    internal const string Instructions =
        "A compiler-made graph of this solution's C# code and of the frontend analyzed with it: its components and " +
        "hooks, and its functions, types and constants. Ask it before " +
        "searching or reading files: find_usages for who calls or uses a symbol and, for a property or a DbSet, who " +
        "changes it (with context: 10 when each caller has " +
        "to be reviewed or changed), impact_analysis for what a change " +
        "reaches (endpoints, frontend calls, route pages), changes for what your edits or a whole branch reach and which " +
        "tests to run, explain for how an endpoint, request, handler, method, " +
        "entity or frontend function works, and with \"/api/route/*\" for the permissions and checks of a whole feature. explain shows " +
        "the code itself, whole, with line numbers: ask it first and do not open those files again. The lists are " +
        "complete and rows show the line of code, so do not search for the same thing again or open a file only to " +
        "see that line. Files you edit meanwhile are taken into account: line numbers are those of the files now, and " +
        "a note lists the changed lines that name the symbol. A unique short name works (Repo.Get), and so does a place (src/Repo.cs:42). The graph has no text: use text search for labels, " +
        "messages and configuration.";

    /// <summary>Added when only <see cref="CoreTools"/> are offered, so that a question they do not answer is not taken for one the graph cannot answer.</summary>
    internal const string MoreTools =
        " Tools for rarer questions (all endpoints, dependencies of a type or project, cycles, unused symbols, dependency injection, " +
        "attributes, calls into libraries, frontend calls without an endpoint) are offered by 'slnmap serve --tools all'.";

    /// <param name="fullOutput">
    /// Keeps every path absolute and every parameter type fully qualified, for scripts that read the
    /// answers. By default they are shortened, which is what an agent wants to pay for.
    /// </param>
    /// <param name="allTools">Offers every tool instead of <see cref="CoreTools"/>.</param>
    /// <param name="updatedDatabase">The database to keep up to date while C# files change (<c>slnmap update</c> in the background); null leaves that to the user.</param>
    public static async Task RunAsync(
        IGraphStore store, bool fullOutput, bool allTools = false, string? updatedDatabase = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        // Ensure the database and schema exist so tools return a clean "not analyzed yet" message
        // rather than failing on a missing table when the graph has never been built.
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);

        // Every tool reads through this: places are given as they are in the files now.
        store = new LiveGraphStore(store);

        var builder = Host.CreateApplicationBuilder();

        // stdout carries the MCP protocol; all logging must go to stderr. Default to Warning so the
        // server is quiet in normal use (the SDK logs each request at Information otherwise).
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(fullOutput ? AnswerStyle.Full : AnswerStyle.WithCode);
        builder.Services
            .AddMcpServer(options => options.ServerInstructions = allTools ? Instructions : Instructions + MoreTools)
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        // The error-shape choke point: rewrap every registered tool in ShapedFailureTool, so
        // argument validation and exception sanitization are structural (one class, 15 tools) —
        // never per-tool discipline. See reports/mcp-error-shape-report.md. One HEAD cache for the
        // whole server, so the stale-graph check costs at most one git process per few seconds.
        var heads = new GitHeadCache(new GitCommandReader());
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var updates = updatedDatabase is null ? null : BackgroundUpdate.For(updatedDatabase, stopping.Token);
        foreach (var descriptor in builder.Services.Where(d => d.ServiceType == typeof(McpServerTool)).ToList())
        {
            builder.Services.Remove(descriptor);
            builder.Services.Add(ServiceDescriptor.Describe(
                typeof(McpServerTool),
                provider => new ShapedFailureTool((McpServerTool)CreateInner(provider, descriptor), store, heads, fullOutput, updates),
                descriptor.Lifetime));
        }

        if (!allTools)
        {
            builder.Services.PostConfigure<McpServerOptions>(static options =>
            {
                foreach (var tool in options.ToolCollection?.Where(t => !CoreTools.Contains(t.ProtocolTool.Name)).ToList() ?? [])
                {
                    options.ToolCollection!.Remove(tool);
                }
            });
        }

        // stdout is reserved for the JSON-RPC protocol; this readiness note goes to stderr so a human
        // who runs `slnmap serve` by hand sees the process is listening rather than a silent hang.
        Console.Error.WriteLine("Slnmap MCP server ready on stdio; waiting for a client..." +
            (allTools ? string.Empty : $" ({CoreTools.Count} tools for daily work; --tools all offers every one)"));

        await builder.Build().RunAsync(cancellationToken).ConfigureAwait(false);
        if (updates is not null)
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await updates.Running.ConfigureAwait(false);
        }
    }

    /// <summary>Materializes the tool a service descriptor would have produced, whatever form the SDK registered it in.</summary>
    private static object CreateInner(IServiceProvider provider, ServiceDescriptor descriptor) =>
        descriptor.ImplementationInstance
        ?? descriptor.ImplementationFactory?.Invoke(provider)
        ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);
}
