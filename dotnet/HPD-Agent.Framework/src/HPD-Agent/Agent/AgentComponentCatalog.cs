using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HPD.Agent.Middleware;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

/// <summary>
/// The generated harness, middleware, and middleware-state registrations one runtime builds its agents from, captured
/// once when the runtime is built. Agents never read the process-wide generated registry.
/// </summary>
internal sealed class AgentComponentCatalog
{
    private readonly Dictionary<string, MiddlewareFactory> _middlewares = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MiddlewareStateFactory> _states = new(StringComparer.Ordinal);

    private AgentComponentCatalog()
    {
    }

    /// <summary>The harnesses, by exact activation identity.</summary>
    internal ToolHarnessCatalog Harnesses { get; } = new();

    /// <summary>The middleware, by identity.</summary>
    internal IReadOnlyDictionary<string, MiddlewareFactory> Middlewares => _middlewares;

    /// <summary>The middleware state types, by fully qualified name.</summary>
    internal IReadOnlyDictionary<string, MiddlewareStateFactory> States => _states;

    /// <summary>
    /// Captures the registrations loaded in this process, those of the assemblies the runtime builder loaded
    /// catalogs from, and the state types it registered explicitly.
    /// </summary>
    /// <exception cref="AgentRunConfigurationException">Two middleware types declare the same identity.</exception>
    internal static AgentComponentCatalog Capture(
        IEnumerable<Assembly> catalogAssemblies,
        IReadOnlyDictionary<string, MiddlewareStateFactory> explicitStates,
        ILogger? logger)
    {
        var catalog = new AgentComponentCatalog();
        var (harnesses, middlewares, states) = AgentGeneratedRegistry.Snapshot();
        foreach (var factory in harnesses)
            catalog.Harnesses.Register(factory);
        foreach (var factory in middlewares)
            catalog.AddMiddleware(factory);
        foreach (var factory in states)
            catalog._states.TryAdd(factory.FullyQualifiedName, factory);
        foreach (var assembly in catalogAssemblies)
            catalog.LoadAssembly(assembly, logger);
        foreach (var (name, factory) in explicitStates)
            catalog._states.TryAdd(name, factory);
        return catalog;
    }

    private void AddMiddleware(MiddlewareFactory factory)
    {
        if (_middlewares.TryGetValue(factory.Name, out var existing))
        {
            if (existing.MiddlewareType != factory.MiddlewareType)
                throw new AgentRunConfigurationException("middleware_identity_conflict", "middlewares",
                    $"Middleware identity '{factory.Name}' is declared by both '{existing.MiddlewareType.FullName}' and '{factory.MiddlewareType.FullName}'.");
            return;
        }
        _middlewares.Add(factory.Name, factory);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "WithToolHarnessCatalogFrom<T> loaded the assembly with RequiresUnreferencedCode at its call site.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The generated registry types are rooted by their assembly's module initializer.")]
    private void LoadAssembly(Assembly assembly, ILogger? logger)
    {
        var harnesses = ReadField<ToolHarnessFactory>(assembly, "HPD.Agent.Generated.ToolHarnessRegistry", BindingFlags.Public, logger);
        foreach (var factory in harnesses)
            Harnesses.Register(factory);
        foreach (var factory in ReadField<MiddlewareFactory>(assembly, "HPD.Agent.Generated.MiddlewareRegistry", BindingFlags.Public, logger))
            AddMiddleware(factory);
        foreach (var factory in ReadField<MiddlewareStateFactory>(assembly, "HPD.Agent.Generated.MiddlewareStateRegistry", BindingFlags.NonPublic, logger))
            _states.TryAdd(factory.FullyQualifiedName, factory);
    }

    [RequiresUnreferencedCode("Registry lookup via Assembly.GetType requires the generated registry type to be preserved.")]
    private static T[] ReadField<T>(Assembly assembly, string registryTypeName, BindingFlags visibility, ILogger? logger)
    {
        try
        {
            return assembly.GetType(registryTypeName)
                ?.GetField("All", visibility | BindingFlags.Static)
                ?.GetValue(null) as T[] ?? [];
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger?.LogWarning(exception, "Failed to load {Registry}.All from assembly {Assembly}", registryTypeName, assembly.FullName);
            return [];
        }
    }
}
