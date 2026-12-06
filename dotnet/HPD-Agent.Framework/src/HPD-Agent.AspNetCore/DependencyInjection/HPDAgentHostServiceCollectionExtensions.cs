using HPD.Agent.AspNetCore.Serialization;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Serialization;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HPD.Agent.AspNetCore;

/// <summary>
/// Extension methods for hosting HPD agent runtimes in ASP.NET Core.
/// </summary>
public static class HPDAgentHostServiceCollectionExtensions
{
    /// <summary>
    /// Hosts the unnamed agent runtime. <paramref name="configure"/> is the runtime recipe: the runtime's agents
    /// (<see cref="AgentRuntimeBuilder.AddAgent(string, AgentConfig, bool)"/>) and its stores, providers and
    /// secrets, permissions, sandbox, and shared middleware, applied exactly as a console app's
    /// <see cref="AgentRuntimeBuilder"/> chain is.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">The runtime recipe.</param>
    /// <param name="transport">The host transport options.</param>
    /// <returns>The application's services.</returns>
    public static IServiceCollection AddHPDAgentRuntime(
        this IServiceCollection services,
        Action<AgentRuntimeBuilder> configure,
        HPDAgentHostTransportOptions? transport = null)
        => services.AddHPDAgentRuntime(Options.DefaultName, configure, transport);

    /// <summary>
    /// Hosts the unnamed agent runtime with a recipe that reads the application's services, for example the
    /// generated <see cref="ProviderComposition"/> a definition file with provider-specific payloads is bound through.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">The runtime recipe, given the application's service provider.</param>
    /// <param name="transport">The host transport options.</param>
    /// <returns>The application's services.</returns>
    public static IServiceCollection AddHPDAgentRuntime(
        this IServiceCollection services,
        Action<IServiceProvider, AgentRuntimeBuilder> configure,
        HPDAgentHostTransportOptions? transport = null)
        => services.AddHPDAgentRuntime(Options.DefaultName, configure, transport);

    /// <summary>
    /// Hosts one named agent runtime. The name selects the runtime when its endpoints are mapped
    /// (<c>MapHPDAgent(name)</c>) and keys its services; it is not an agent id. Agents come from
    /// <paramref name="configure"/>: one registered code agent is the default unless another is marked
    /// <c>isDefault: true</c>, and a runtime with no code agents has no default, so every input names its agent.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="name">The runtime's name. Each name is an independent runtime; the first registered is also the unkeyed one.</param>
    /// <param name="configure">The runtime recipe.</param>
    /// <param name="transport">The host transport options.</param>
    /// <returns>The application's services.</returns>
    public static IServiceCollection AddHPDAgentRuntime(
        this IServiceCollection services,
        string name,
        Action<AgentRuntimeBuilder> configure,
        HPDAgentHostTransportOptions? transport = null)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return services.AddHPDAgentRuntime(name, (_, runtime) => configure(runtime), transport);
    }

    /// <summary>
    /// Hosts one named agent runtime with a recipe that reads the application's services. The recipe runs once,
    /// when the host starts, after the generated provider, event, and input composition and the application's
    /// service provider are applied to the builder.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="name">The runtime's name. Each name is an independent runtime; the first registered is also the unkeyed one.</param>
    /// <param name="configure">The runtime recipe, given the application's service provider.</param>
    /// <param name="transport">The host transport options.</param>
    /// <returns>The application's services.</returns>
    public static IServiceCollection AddHPDAgentRuntime(
        this IServiceCollection services,
        string name,
        Action<IServiceProvider, AgentRuntimeBuilder> configure,
        HPDAgentHostTransportOptions? transport = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(configure);

        // Generated provider/event/input composition is application-wide.
        services.AddHPD();
        services.AddSingleton(new DependencyInjection.HPDAgentRuntimeRegistration(
            name, configure, transport ?? new HPDAgentHostTransportOptions()));

        services.TryAddSingleton<DependencyInjection.HPDAgentRuntimeRegistry>();
        services.TryAddSingleton<IHPDAgentHostingServicesProvider, DependencyInjection.HPDAgentHostingServicesProvider>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Lifecycle.HPDAgentRuntimeHostedService>());
        services.TryAddSingleton<IClientToolProviderRegistry, InMemoryClientToolProviderRegistry>();
        services.TryAddSingleton(sp =>
            sp.GetRequiredService<HPDApplicationComposition>().Providers);

        // The first registered runtime is also the unkeyed default.
        services.TryAddSingleton(sp => sp.GetRequiredService<DependencyInjection.HPDAgentRuntimeRegistry>().Get(name).Host);
        services.TryAddKeyedSingleton(name, (sp, _) => sp.GetRequiredService<DependencyInjection.HPDAgentRuntimeRegistry>().Get(name).Host);
        Register<IAgentSessionService>(services, name, static s => s.Sessions);
        Register<IAgentThreadService>(services, name, static s => s.Threads);
        Register<IAgentThreadExecutionService>(services, name, static s => s.ThreadExecutions);
        Register<IAgentContentService>(services, name, static s => s.Content);
        Register<IAgentDefinitionService>(services, name, static s => s.Agents);
        Register<IAgentMiddlewareResponseService>(services, name, static s => s.MiddlewareResponses);
        Register<IAgentStreamingService>(services, name, static s => s.Streaming);
        Register<IAgentCompositionService>(services, name, static s => s.Composition);
        Register<IProviderAccountManagementService>(services, name, static s => s.ProviderAccounts);

        services.AddOptions<JsonOptions>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<JsonOptions>,
                HPDAgentApiJsonOptionsSetup>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPostConfigureOptions<JsonOptions>,
                HPDJsonOptionsReadOnlyPostConfigure>());

        return services;
    }

    private static void Register<TService>(
        IServiceCollection services,
        string name,
        Func<HPDAgentHostingServices, TService> select)
        where TService : class
    {
        services.TryAddSingleton(sp =>
            select(sp.GetRequiredService<DependencyInjection.HPDAgentRuntimeRegistry>().Get(name).HostingServices));
        services.TryAddKeyedSingleton(name, (sp, _) =>
            select(sp.GetRequiredService<DependencyInjection.HPDAgentRuntimeRegistry>().Get(name).HostingServices));
    }
}

/// <summary>
/// Configures JSON serialization for HPD Agent API DTOs.
/// </summary>
internal class HPDAgentApiJsonOptionsSetup(IServiceProvider services) : IConfigureOptions<JsonOptions>
{
    public void Configure(JsonOptions options)
    {
        if (services.GetService<ProviderComposition>() is { } composition)
            options.SerializerOptions.Converters.Add(new AgentRunConfigJsonConverter(composition));

        // Internal endpoint types (WriteScoreRequest, etc.)
        options.SerializerOptions.TypeInfoResolverChain.Insert(0,
            HPDAgentAspNetCoreJsonSerializerContext.Default);
        // Web API-specific DTOs (from HPD-Agent.Hosting)
        options.SerializerOptions.TypeInfoResolverChain.Insert(1,
            HPDAgentApiJsonSerializerContext.Default);
        // Agent event types (PermissionResponseEvent, etc.)
        options.SerializerOptions.TypeInfoResolverChain.Insert(2,
            HPD.Agent.Serialization.AgentEventJsonContext.Default);
        // Core types including AgentConfig (from HPD-Agent core)
        options.SerializerOptions.TypeInfoResolverChain.Insert(3,
            HPDJsonContext.Default);

    }
}

/// <summary>
/// Freezes HTTP JSON options after every library has had a chance to register
/// its source-generated contexts.
/// </summary>
internal sealed class HPDJsonOptionsReadOnlyPostConfigure : IPostConfigureOptions<JsonOptions>
{
    public void PostConfigure(string? name, JsonOptions options)
    {
        // Make options read-only to enforce source-gen-only JSON serialization when IsAotCompatible is true.
        // Post-configure keeps this composable with other HPD packages that add their own contexts.
        if (!options.SerializerOptions.IsReadOnly)
            options.SerializerOptions.MakeReadOnly();
    }
}
