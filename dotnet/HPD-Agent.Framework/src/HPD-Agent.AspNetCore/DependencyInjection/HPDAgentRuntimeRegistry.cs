using System.Collections.Concurrent;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Secrets;
using HPD.Agent.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.DependencyInjection;

/// <summary>The hosted runtimes: one <see cref="HPDAgentHost"/> and its services per runtime name.</summary>
internal sealed class HPDAgentRuntimeRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, HPDHostedAgentRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly IServiceProvider _serviceProvider;
    private readonly IReadOnlyDictionary<string, HPDAgentRuntimeRegistration> _registrations;

    public HPDAgentRuntimeRegistry(IServiceProvider serviceProvider, IEnumerable<HPDAgentRuntimeRegistration> registrations)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _registrations = registrations
            .GroupBy(static registration => registration.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
    }

    public IEnumerable<string> Names => _registrations.Keys;

    public HPDHostedAgentRuntime Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _runtimes.GetOrAdd(name, Create);
    }

    private HPDHostedAgentRuntime Create(string name)
    {
        if (!_registrations.TryGetValue(name, out var registration))
            throw new InvalidOperationException(
                $"No HPD agent runtime is registered under the name '{name}'. Call AddHPDAgentRuntime first.");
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
            new AgentCapabilityService(host),
            new AgentCompositionService(host),
            new ProviderAccountManagementService(host));
        return new HPDHostedAgentRuntime(host, services, composition.Events, composition.Inputs);
    }

    private async Task<AgentRuntime> BuildAsync(
        HPDAgentRuntimeRegistration registration,
        HPDApplicationComposition composition,
        CancellationToken cancellationToken)
    {
        // The generated composition and the application's services come first; the recipe then adds
        // the runtime's agents and settings exactly as a console app's AgentRuntimeBuilder chain does.
        var builder = new AgentRuntimeBuilder(composition.Providers)
            .WithEventComposition(composition.Events)
            .WithInputComposition(composition.Inputs)
            .WithServiceProvider(_serviceProvider);
        // Secrets saved through the host (AddProviderCredentialStore) resolve like any other secret.
        if (_serviceProvider.GetService<ISecretStore>() is { } savedSecrets)
            builder.AddSecretResolver(savedSecrets);
        registration.Configure(_serviceProvider, builder);
        return await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var runtime in _runtimes.Values)
            await runtime.Host.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>One hosted runtime: the host handle and the services endpoints call.</summary>
internal sealed record HPDHostedAgentRuntime(
    HPDAgentHost Host,
    HPDAgentHostingServices HostingServices,
    AgentEventComposition EventComposition,
    AgentInputComposition InputComposition);
