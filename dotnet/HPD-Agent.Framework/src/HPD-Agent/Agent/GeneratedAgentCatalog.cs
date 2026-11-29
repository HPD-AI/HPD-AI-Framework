using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace HPD.Agent;

/// <summary>
/// The generated harness and middleware registrations loaded in this process, read by the
/// <see cref="AgentConfig"/> methods that write typed references into a definition.
/// </summary>
/// <remarks>
/// Generated registries register themselves from module initializers (<see cref="AgentGeneratedRegistry"/>);
/// running a type's module constructor makes its assembly's registrations visible.
/// </remarks>
internal static class GeneratedAgentCatalog
{
    private static readonly object s_gate = new();
    private static ToolHarnessCatalog? s_harnesses;
    private static int s_harnessCount = -1;

    /// <summary>Gets a catalog of every generated harness registered in this process.</summary>
    internal static ToolHarnessCatalog Harnesses()
    {
        var (harnesses, _, _) = AgentGeneratedRegistry.Snapshot();
        lock (s_gate)
        {
            if (s_harnesses is null || s_harnessCount != harnesses.Length)
            {
                var catalog = new ToolHarnessCatalog();
                foreach (var factory in harnesses)
                    catalog.Register(factory);
                s_harnesses = catalog;
                s_harnessCount = harnesses.Length;
            }

            return s_harnesses;
        }
    }

    /// <summary>Gets the generated registration of <paramref name="harnessType"/>.</summary>
    /// <exception cref="InvalidOperationException">The type has no generated registration.</exception>
    internal static ToolHarnessFactory GetHarness(Type harnessType)
    {
        ArgumentNullException.ThrowIfNull(harnessType);
        RuntimeHelpers.RunModuleConstructor(harnessType.Assembly.ManifestModule.ModuleHandle);
        if (Harnesses().TryGetByType(harnessType, out var factory))
            return factory;

        throw new InvalidOperationException(
            $"ToolHarness '{harnessType.Name}' not found in ToolHarnessRegistry.All. Ensure the toolharness class has [AIFunction], [Skill], or [SubAgent] attributes and the source generator ran successfully.");
    }

    /// <summary>Gets the generated registration named <paramref name="harnessName"/> (an exact identity or an unambiguous short name).</summary>
    /// <exception cref="InvalidOperationException">No registration has the name, or the short name is ambiguous.</exception>
    internal static ToolHarnessFactory GetHarness(string harnessName)
    {
        if (Harnesses().TryGetValue(harnessName, out var factory))
            return factory;

        throw new InvalidOperationException(
            $"ToolHarness '{harnessName}' not found in ToolHarnessRegistry.All. " +
            $"Ensure the toolharness class has [AIFunction], [Skill], or [SubAgent] attributes and the source generator ran successfully.");
    }

    /// <summary>Gets the generated registration of <paramref name="middlewareType"/>, or <see langword="null"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The middleware registry of the type's assembly is generated and rooted by its module initializer.")]
    internal static Middleware.MiddlewareFactory? FindMiddleware(Type middlewareType)
    {
        ArgumentNullException.ThrowIfNull(middlewareType);
        RuntimeHelpers.RunModuleConstructor(middlewareType.Assembly.ManifestModule.ModuleHandle);
        var (_, middlewares, _) = AgentGeneratedRegistry.Snapshot();
        return middlewares.FirstOrDefault(candidate => candidate.MiddlewareType == middlewareType)
            ?? ReadMiddlewareRegistry(middlewareType.Assembly)
                .FirstOrDefault(candidate => candidate.MiddlewareType == middlewareType);
    }

    [RequiresUnreferencedCode("Middleware registry lookup via Assembly.GetType requires the MiddlewareRegistry type to be preserved.")]
    private static Middleware.MiddlewareFactory[] ReadMiddlewareRegistry(Assembly assembly)
    {
        var registry = assembly.GetType("HPD.Agent.Generated.MiddlewareRegistry");
        var all = registry?.GetField("All", BindingFlags.Public | BindingFlags.Static);
        return all?.GetValue(null) as Middleware.MiddlewareFactory[] ?? [];
    }
}
