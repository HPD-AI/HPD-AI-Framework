using System.Collections.Concurrent;
using HPD.Agent.Providers;

namespace HPD.Agent;

internal sealed partial class Agent
{
    /// <summary>
    /// The model catalog of the provider that serves <paramref name="family"/> in this set, constructed from that
    /// family's own provider, backend, and authentication; null when the provider does not implement
    /// <see cref="ProviderClientFamily.ModelCatalog"/> or the family's client is a code-supplied object.
    /// </summary>
    /// <remarks>
    /// The catalog is resolved through the same credential, validation, cache, and ownership path as every family.
    /// A provider the run selected keeps the run's authorization: its authentication is authorized as the run's own.
    /// </remarks>
    internal async ValueTask<IModelCatalogClient?> ResolveNativeModelCatalogAsync(
        ProviderClientFamily family,
        AgentRunConfig runConfig,
        ProviderClientExecutionIdentity identity,
        List<IAsyncDisposable> leases,
        CancellationToken cancellationToken)
    {
        if (family == ProviderClientFamily.ModelCatalog)
            return null;
        var agentConfig = Config ?? throw new InvalidOperationException("Agent configuration is not available.");
        var runFamily = runConfig.Clients.GetFamilyConfig(family);
        var agentFamily = agentConfig.Clients.GetFamilyConfig(family);
        if (runFamily is not null && ProviderClientConfigs.HasRuntimeOverride(runFamily) ||
            runFamily is null && agentFamily is not null && AgentConfigCopies.HasClientOverride(agentFamily))
            return null;
        var composition = _chatClientResolver.Composition;
        if (composition is null || _providerRegistry is null ||
            !composition.Descriptors.TryGet(identity.ProviderKey, out var descriptor) || descriptor is null ||
            !descriptor.Backends.TryGetValue(identity.BackendKey, out var backend) ||
            !backend.Families.ContainsKey(ProviderClientFamily.ModelCatalog))
            return null;

        // The run's provider selection, when it made one, stays the run's: it is authorized as a run selection.
        ModelCatalogClientConfigOverrides? runCatalog = runFamily?.Provider.GetValueOrDefault() is { } runProvider &&
            Matches(runProvider, identity.ProviderKey)
                ? CarryRun(runFamily, new ModelCatalogClientConfigOverrides
                {
                    Provider = Retarget(runProvider, identity),
                    AuthenticationIsInherited = ProviderClientConfigs.IsAuthenticationInherited(runFamily)
                })
                : null;
        var definition = agentConfig.MemberwiseCopy();
        definition.Clients = new AgentClientsConfig
        {
            ModelCatalog = agentFamily?.Provider is { } agentProvider && Matches(agentProvider, identity.ProviderKey)
                ? Carry(agentFamily, new ModelCatalogClientConfig { Provider = Retarget(agentProvider, identity) })
                : new ModelCatalogClientConfig
                {
                    Provider = new ProviderReference { Key = identity.ProviderKey, Backend = identity.BackendKey }
                }
        };
        definition.ProviderDefaults = agentConfig.ProviderDefaults
            .Where(value => value.Family == family)
            .Select(static value => value with { Family = ProviderClientFamily.ModelCatalog })
            .ToList();

        // The native catalog is the set's own, but it is not the family selection: its identity is not recorded.
        return await ResolveFamilyAsync<IModelCatalogClient>(
            ProviderClientFamily.ModelCatalog,
            runCatalog,
            middleware: null,
            _modelCatalogClientManager,
            leases,
            new ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig>(),
            new ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity>(),
            cancellationToken,
            definition).ConfigureAwait(false);

        // The catalog talks to the same server as the family: its endpoint and headers come along, and its
        // provider settings too when the provider accepts them for its catalog.
        ModelCatalogClientConfig Carry(ProviderClientConfig source, ModelCatalogClientConfig target)
        {
            var carried = target with
            {
                Endpoint = source.Endpoint,
                CustomHeaders = source.CustomHeaders
            };
            if (source.ProviderConfig is not null &&
                composition.Serialization.TryGet(
                    identity.ProviderKey, ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, out _))
                carried = carried with { ProviderConfig = source.ProviderConfig };
            return carried;
        }

        ModelCatalogClientConfigOverrides CarryRun(IProviderClientConfigOverrides source, ModelCatalogClientConfigOverrides target)
        {
            var carried = target with { Endpoint = source.Endpoint, CustomHeaders = source.CustomHeaders };
            if (source.ProviderConfig.GetValueOrDefault() is not null &&
                composition.Serialization.TryGet(
                    identity.ProviderKey, ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, out _))
                carried = carried with { ProviderConfig = source.ProviderConfig };
            return carried;
        }

        static bool Matches(ProviderReference reference, string providerKey) =>
            string.Equals(reference.Key, providerKey, StringComparison.OrdinalIgnoreCase);

        static ProviderReference Retarget(ProviderReference reference, ProviderClientExecutionIdentity identity) =>
            ProviderClientConfigSnapshot.CloneProviderReference(reference)! with { Backend = identity.BackendKey };
    }
}
