using HPD.Agent.AspNetCore.Serialization;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Serialization;
using HPD.Agent.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;

namespace HPD.Agent.AspNetCore;

/// <summary>
/// Extension methods for registering HPD agent host services.
/// </summary>
public static class HPDAgentHostServiceCollectionExtensions
{
    /// <summary>
    /// Hosts one agent runtime. <paramref name="definition"/> is the default agent; <paramref name="configure"/>
    /// is the builder recipe (stores, providers, permissions, sandbox, harnesses, middleware) that the
    /// runtime applies, exactly as a console app's <see cref="AgentBuilder"/> chain does.
    /// </summary>
    public static IServiceCollection AddHPDAgent(
        this IServiceCollection services,
        AgentConfig definition,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
        => services.AddHPDAgent(Options.DefaultName, definition, configure, transport);

    /// <summary>Hosts one named agent runtime. Each name is an independent runtime at its own route prefix.</summary>
    public static IServiceCollection AddHPDAgent(
        this IServiceCollection services,
        string name,
        AgentConfig definition,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        // The registry copies the definition when it builds the runtime.
        return services.AddHPDAgent(name, (_, _) => Task.FromResult(definition), configure, transport);
    }

    /// <summary>Hosts one agent runtime whose default agent is read from a JSON or YAML file at startup.</summary>
    public static IServiceCollection AddHPDAgentFromFile(
        this IServiceCollection services,
        string configPath,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
        => services.AddHPDAgentFromFile(Options.DefaultName, configPath, configure, transport);

    /// <summary>Hosts one named agent runtime whose default agent is read from a JSON or YAML file at startup.</summary>
    public static IServiceCollection AddHPDAgentFromFile(
        this IServiceCollection services,
        string name,
        string configPath,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        return services.AddHPDAgent(
            name,
            async (provider, ct) => await HpdAgentConfigSerializer.ReadFileAsync(
                    configPath,
                    provider.GetRequiredService<HPDApplicationComposition>().Providers,
                    ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Agent configuration file '{configPath}' is empty."),
            configure,
            transport);
    }

    /// <summary>Hosts one agent runtime whose default agent is bound from configuration.</summary>
    public static IServiceCollection AddHPDAgentFromConfiguration(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
        => services.AddHPDAgentFromConfiguration(Options.DefaultName, configuration, configure, transport);

    /// <summary>Hosts one named agent runtime whose default agent is bound from configuration.</summary>
    public static IServiceCollection AddHPDAgentFromConfiguration(
        this IServiceCollection services,
        string name,
        IConfiguration configuration,
        Action<AgentBuilder>? configure = null,
        HPDAgentHostTransportOptions? transport = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var document = ConfigurationToJson(configuration);
        return services.AddHPDAgent(
            name,
            (provider, _) => Task.FromResult(
                HpdAgentConfigSerializer.Deserialize(
                    document,
                    provider.GetRequiredService<HPDApplicationComposition>().Providers)
                ?? throw new InvalidOperationException("The agent configuration section is empty.")),
            configure,
            transport);
    }

    private static IServiceCollection AddHPDAgent(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, CancellationToken, Task<AgentConfig>> definition,
        Action<AgentBuilder>? configure,
        HPDAgentHostTransportOptions? transport)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(name);

        // Generated provider/event/input composition is application-wide.
        services.AddHPD();
        services.AddSingleton(new DependencyInjection.HPDAgentHostRegistration(
            name, definition, configure, transport ?? new HPDAgentHostTransportOptions()));

        services.TryAddSingleton<DependencyInjection.HPDAgentRegistry>();
        services.TryAddSingleton<IHPDAgentHostingServicesProvider, DependencyInjection.HPDAgentHostingServicesProvider>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Lifecycle.HPDAgentRuntimeHostedService>());
        services.TryAddSingleton<IClientToolProviderRegistry, InMemoryClientToolProviderRegistry>();
        services.TryAddSingleton(sp =>
            sp.GetRequiredService<HPDApplicationComposition>().Providers);

        // The first registered profile is also the unkeyed default.
        services.TryAddSingleton(sp => sp.GetRequiredService<DependencyInjection.HPDAgentRegistry>().Get(name).Host);
        services.TryAddKeyedSingleton(name, (sp, _) => sp.GetRequiredService<DependencyInjection.HPDAgentRegistry>().Get(name).Host);
        Register<IAgentSessionService>(services, name, static s => s.Sessions);
        Register<IAgentThreadService>(services, name, static s => s.Threads);
        Register<IAgentThreadExecutionService>(services, name, static s => s.ThreadExecutions);
        Register<IAgentContentService>(services, name, static s => s.Content);
        Register<IAgentDefinitionService>(services, name, static s => s.Agents);
        Register<IAgentMiddlewareResponseService>(services, name, static s => s.MiddlewareResponses);
        Register<IAgentStreamingService>(services, name, static s => s.Streaming);
        services.TryAddSingleton<IThreadJournalRebaseSeedProvider>(sp =>
            new HostedThreadJournalRebaseSeedProvider(sp.GetRequiredService<HPDAgentHost>()));
        services.TryAddKeyedSingleton<IThreadJournalRebaseSeedProvider>(name, (sp, _) =>
            new HostedThreadJournalRebaseSeedProvider(sp.GetRequiredKeyedService<HPDAgentHost>(name)));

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
            select(sp.GetRequiredService<DependencyInjection.HPDAgentRegistry>().Get(name).HostingServices));
        services.TryAddKeyedSingleton(name, (sp, _) =>
            select(sp.GetRequiredService<DependencyInjection.HPDAgentRegistry>().Get(name).HostingServices));
    }

    private static string ConfigurationToJson(IConfiguration configuration)
        => ConfigurationToJsonNode(configuration).ToJsonString();

    private static JsonNode ConfigurationToJsonNode(IConfiguration configuration)
    {
        var children = configuration.GetChildren().ToArray();
        if (children.Length == 0)
            return JsonValue.Create((configuration as IConfigurationSection)?.Value) ?? JsonValue.Create(string.Empty)!;

        if (children.All(static child => int.TryParse(child.Key, out _)))
        {
            var array = new JsonArray();
            foreach (var child in children.OrderBy(static child => int.Parse(child.Key)))
                array.Add(ConfigurationToJsonNode(child));
            return array;
        }

        var obj = new JsonObject();
        foreach (var child in children)
            obj[child.Key] = ConfigurationToJsonNode(child);
        return obj;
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
