using System.Collections.Concurrent;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Serialization;
using HPD.Agent.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.DependencyInjection;

/// <summary>The hosted agent profiles: one <see cref="HPDAgentHost"/> and its services per name.</summary>
internal sealed class HPDAgentRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, HPDAgentPair> _pairs = new(StringComparer.Ordinal);
    private readonly IServiceProvider _serviceProvider;
    private readonly IReadOnlyDictionary<string, HPDAgentHostRegistration> _registrations;

    public HPDAgentRegistry(IServiceProvider serviceProvider, IEnumerable<HPDAgentHostRegistration> registrations)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _registrations = registrations
            .GroupBy(static registration => registration.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
    }

    public IEnumerable<string> Names => _registrations.Keys;

    public HPDAgentPair Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _pairs.GetOrAdd(name, CreatePair);
    }

    private HPDAgentPair CreatePair(string name)
    {
        if (!_registrations.TryGetValue(name, out var registration))
            throw new InvalidOperationException($"No HPD agent is registered under the name '{name}'. Call AddHPDAgent first.");
        var composition = _serviceProvider.GetRequiredService<HPDApplicationComposition>();
        var host = new HPDAgentHost(name, ct => BuildAsync(registration, composition, ct), registration.Transport);
        var services = new HPDAgentHostingServices(
            new AgentSessionService(host),
            new AgentThreadService(host),
            new AgentThreadExecutionService(host),
            new AgentContentService(host),
            new AgentDefinitionService(host),
            new AgentMiddlewareResponseService(host),
            new AgentStreamingService(host, inputComposition: composition.Inputs),
            new AgentCapabilityService(host));
        return new HPDAgentPair(host, services, composition.Events, composition.Inputs);
    }

    private async Task<Agent> BuildAsync(
        HPDAgentHostRegistration registration,
        HPDApplicationComposition composition,
        CancellationToken cancellationToken)
    {
        var definition = AgentConfigSnapshot.Create(
            await registration.Definition(_serviceProvider, cancellationToken).ConfigureAwait(false));
        var agentId = string.IsNullOrWhiteSpace(registration.Name) ? "default" : registration.Name;
        if (definition.Name == new AgentConfig().Name)
            definition.Name = agentId;
        AgentConfigValidator.ValidateAndThrow(definition, registration.Transport.ValidationLimits);

        var builder = new AgentBuilder(definition, composition.Providers)
            .WithEventComposition(composition.Events)
            .WithServiceProvider(_serviceProvider)
            .WithAgentId(agentId);
        registration.Configure?.Invoke(builder);
        return await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pair in _pairs.Values)
            await pair.Host.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>One hosted profile: the host handle and the services endpoints call.</summary>
internal sealed record HPDAgentPair(
    HPDAgentHost Host,
    HPDAgentHostingServices HostingServices,
    AgentEventComposition EventComposition,
    AgentInputComposition InputComposition)
{
    /// <summary>The running agent's stores and whether they survive a restart.</summary>
    public HPDAgentStorageInfo GetStorage()
    {
        var agent = Host.Agent;
        var session = agent.SessionStore;
        var agents = agent.Runtime.AgentStore;
        var content = agent.ContentStore;
        return new HPDAgentStorageInfo(
            Describe(session.PersistenceCapability, session is InMemorySessionStore),
            Describe(agents?.PersistenceCapability ?? StorePersistenceCapability.Ephemeral, agents is null or InMemoryAgentStore),
            Describe(
                content?.PersistenceCapability == ContentStorePersistenceCapability.RestartDurable
                    ? StorePersistenceCapability.RestartDurable
                    : StorePersistenceCapability.Ephemeral,
                content is null or InMemoryContentStore));

        static HPDAgentStoreInfo Describe(StorePersistenceCapability capability, bool isDefault) =>
            new(capability, Configured: !isDefault, UsingDefaultFallback: isDefault);
    }
}
