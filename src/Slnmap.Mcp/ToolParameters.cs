using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Slnmap.Core.Storage;

namespace Slnmap.Mcp;

/// <summary>
/// The parameter names each tool advertises, read from its real input schema: the SDK generates
/// it from the <see cref="SlnmapTools"/> method here exactly as it does for the server (the graph
/// store injected, not a parameter). Every failure payload's <c>valid_parameters</c> comes from a
/// schema — <see cref="ToolCallValidator"/> reads the one it is handed, the in-handler value guards
/// read this — so a parameter added to a tool can never leave its failures listing an older set.
/// (Hand-written lists did: get_dependencies kept answering ["fqn","direction","depth"] after it
/// gained offset.)
/// </summary>
internal static class ToolParameters
{
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<string>>> ByMethod = new(Build);

    /// <summary>The advertised parameter names of a tool, in schema order.</summary>
    /// <param name="toolMethod">The name of the <see cref="SlnmapTools"/> method behind the tool: <c>nameof(SlnmapTools.X)</c>.</param>
    public static IReadOnlyList<string> Of(string toolMethod) => ByMethod.Value[toolMethod];

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Build()
    {
        var options = new McpServerToolCreateOptions { Services = InjectedServices.Instance };
        var byMethod = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var method in typeof(SlnmapTools).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.GetCustomAttribute<McpServerToolAttribute>() is null)
            {
                continue;
            }

            var schema = McpServerTool.Create(method, target: null, options).ProtocolTool.InputSchema;
            var names = new List<string>();
            if (schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("properties", out var properties)
                && properties.ValueKind == JsonValueKind.Object)
            {
                names.AddRange(properties.EnumerateObject().Select(static p => p.Name));
            }

            byMethod[method.Name] = names;
        }

        return byMethod;
    }

    /// <summary>
    /// Tells the SDK which parameters the server fills from dependency injection — the graph store,
    /// registered in <see cref="McpServerHost"/> — so they stay out of the schema here as they do
    /// there. Only ever asked whether a type is a service, never to resolve one.
    /// </summary>
    private sealed class InjectedServices : IServiceProvider, IServiceProviderIsService
    {
        public static readonly InjectedServices Instance = new();

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProviderIsService) ? this : null;

        public bool IsService(Type serviceType) => serviceType == typeof(IGraphStore) || serviceType == typeof(AnswerStyle);
    }
}
