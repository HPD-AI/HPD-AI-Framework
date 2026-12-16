using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;

namespace HPD.Agent;

internal sealed partial class Agent
{
    /// <summary>
    /// The client set of one run, or of one caller outside a run. Every family, chat included, resolves on first
    /// use through <paramref name="runConfig"/>, the agent's definition and the agent's client cache.
    /// </summary>
    internal AgentClientSet CreateClientSet(AgentRunConfig runConfig)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        _ = Config ?? throw new InvalidOperationException("Agent configuration is not available.");
        var leases = new List<IAsyncDisposable>();
        var resolved = new ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig>();
        var identities = new ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity>();
        var result = new AgentClientSet
        {
            ResolvedConfigs = resolved,
            ExecutionIdentities = identities
        };
        result.SetLeases(leases);
        result.SetSource(new ClientSetSource(this, runConfig, leases, resolved, identities));
        return result;
    }

    /// <summary>
    /// The client set of a caller outside a run: <paramref name="runConfig"/> is captured the way a run's is.
    /// </summary>
    /// <remarks>
    /// The agent tracks the sets it hands out this way. Disposing the agent releases them without waiting for their
    /// holders (a live call may hold one for its whole life), so the agent's client caches drain at once; the holder's
    /// next use of the set fails with <see cref="ObjectDisposedException"/>.
    /// </remarks>
    internal AgentClientSet AcquireClients(AgentRunConfig? runConfig)
    {
        var set = CreateClientSet(
            AgentRunConfigSnapshot.Capture(runConfig, _chatClientResolver.Composition) ?? new AgentRunConfig());
        lock (_externalClientSets)
        {
            if (_externalClientSetsClosed)
                throw new ObjectDisposedException(nameof(Agent));
            _externalClientSets.Add(set);
        }
        set.SetOnDisposed(ForgetExternalClientSet);
        return set;
    }

    private readonly HashSet<AgentClientSet> _externalClientSets = new(ReferenceEqualityComparer.Instance);
    private bool _externalClientSetsClosed;

    private void ForgetExternalClientSet(AgentClientSet set)
    {
        lock (_externalClientSets)
            _externalClientSets.Remove(set);
    }

    /// <summary>Releases every set handed out by <see cref="AcquireClients"/> that its holder has not disposed.</summary>
    private async ValueTask ReleaseExternalClientSetsAsync()
    {
        AgentClientSet[] sets;
        lock (_externalClientSets)
        {
            _externalClientSetsClosed = true;
            sets = _externalClientSets.ToArray();
            _externalClientSets.Clear();
        }
        List<Exception>? failures = null;
        foreach (var set in sets)
        {
            try { await set.ForceDisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private sealed class ClientSetSource(
        Agent agent,
        AgentRunConfig runConfig,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities) : AgentClientSetSource
    {
        internal override async ValueTask<object?> ResolveAsync<TClient>(
            ProviderClientFamily family,
            CancellationToken cancellationToken) =>
            family switch
            {
                ProviderClientFamily.Chat => await agent.ResolveChatForSetAsync(
                    runConfig, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
                ProviderClientFamily.VoiceActivityDetection or ProviderClientFamily.EndOfTurnDetection =>
                    await agent.ResolveFamilyAsync<TClient>(
                        family, runConfig.Clients.GetFamilyConfig(family), middleware: null,
                        agent.GetComponentManager<TClient>(), leases, resolved, identities,
                        cancellationToken).ConfigureAwait(false),
                _ => await agent.ResolveRequestedFamilyAsync(
                    family, runConfig, leases, resolved, identities, cancellationToken).ConfigureAwait(false)
            };

        internal override RuntimeModels? Models => agent.Runtime.Models;

        internal override ValueTask<IModelCatalogClient?> ResolveNativeModelCatalogAsync(
            ProviderClientFamily family,
            ProviderClientExecutionIdentity identity,
            CancellationToken cancellationToken) =>
            agent.ResolveNativeModelCatalogAsync(family, runConfig, identity, leases, cancellationToken);
    }

    private readonly ConcurrentDictionary<Type, IAsyncDisposable> _componentManagers = new();

    /// <summary>The client cache of a voice-activity or end-of-turn contract, which the provider package defines.</summary>
    private ProviderClientManager<TClient> GetComponentManager<TClient>() where TClient : class =>
        (ProviderClientManager<TClient>)_componentManagers.GetOrAdd(
            typeof(TClient), static _ => new ProviderClientManager<TClient>());

    private async ValueTask DisposeComponentManagersAsync()
    {
        foreach (var manager in _componentManagers.Values)
            await manager.DisposeAsync().ConfigureAwait(false);
        _componentManagers.Clear();
    }

    private async ValueTask<IChatClient> ResolveChatForSetAsync(
        AgentRunConfig runConfig,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities,
        CancellationToken cancellationToken)
    {
        var lease = await _chatClientResolver.ResolveAsync(
            new AgentChatClientResolutionRequest
            {
                AgentConfig = Config ?? throw new InvalidOperationException("Agent configuration is not available."),
                RunConfig = runConfig,
                BuilderDefault = _defaultChatClientHandle
            },
            cancellationToken).ConfigureAwait(false);
        lock (leases)
            leases.Add(lease);
        lock (resolved)
        {
            if (lease.Handle.ResolvedConfig is { } config)
                resolved[ProviderClientFamily.Chat] = config;
            if (lease.Handle.ExecutionIdentity is { } identity)
                identities[ProviderClientFamily.Chat] = identity;
        }
        return lease.Client;
    }

    private async ValueTask<object?> ResolveRequestedFamilyAsync(
        ProviderClientFamily family,
        AgentRunConfig runConfig,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities,
        CancellationToken cancellationToken) => family switch
    {
        ProviderClientFamily.TextToSpeech => await ResolveFamilyAsync(
            family, runConfig.Clients.TextToSpeech.GetValueOrDefault(),
            Config!.Clients.TextToSpeech?.Middleware,
            _textToSpeechClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.SpeechToText => await ResolveFamilyAsync(
            family, runConfig.Clients.SpeechToText.GetValueOrDefault(),
            Config!.Clients.SpeechToText?.Middleware,
            _speechToTextClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.Realtime => await ResolveFamilyAsync(
            family, runConfig.Clients.Realtime.GetValueOrDefault(),
            Config!.Clients.Realtime?.Middleware,
            _realtimeClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.ImageGeneration => await ResolveFamilyAsync(
            family, runConfig.Clients.ImageGeneration.GetValueOrDefault(),
            Config!.Clients.ImageGeneration?.Middleware,
            _imageGeneratorManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.Embeddings => await ResolveFamilyAsync(
            family, runConfig.Clients.Embeddings.GetValueOrDefault(),
            Config!.Clients.Embeddings?.Middleware,
            _embeddingGeneratorManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.HostedFiles => await ResolveFamilyAsync(
            family, runConfig.Clients.HostedFiles.GetValueOrDefault(),
            Config!.Clients.HostedFiles?.Middleware,
            _hostedFileClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.Decision => await ResolveFamilyAsync(
            family, runConfig.Clients.Decision.GetValueOrDefault(),
            Config!.Clients.Decision?.Middleware,
            _decisionClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        ProviderClientFamily.ModelCatalog => await ResolveFamilyAsync(
            family, runConfig.Clients.ModelCatalog.GetValueOrDefault(),
            Config!.Clients.ModelCatalog?.Middleware,
            _modelCatalogClientManager, leases, resolved, identities, cancellationToken).ConfigureAwait(false),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    private async ValueTask<TClient?> ResolveFamilyAsync<TClient>(
        ProviderClientFamily family,
        IProviderClientConfigOverrides? runConfig,
        IReadOnlyList<Func<TClient, IServiceProvider?, TClient>>? middleware,
        ProviderClientManager<TClient> manager,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities,
        CancellationToken cancellationToken,
        AgentConfig? definition = null)
        where TClient : class
    {
        return await ResolveOwnFamilyAsync().ConfigureAwait(false);

        async ValueTask<TClient?> ResolveOwnFamilyAsync()
        {
        var agent = definition ?? Config!;
        var runtimeOverride = GetOverride<TClient>(runConfig);
        var runAuthoring = runConfig is null
            ? null
            : ProviderClientConfigs.Apply(runConfig, agent.Clients.GetFamilyConfig(family), family, $"run.clients.{family}");
        if (runtimeOverride is not null)
            return InstallRunOverride(runtimeOverride, family, runAuthoring, leases, resolved, identities);
        var agentOverride = GetOverride<TClient>(agent.Clients.GetFamilyConfig(family));
        if (agentOverride is not null)
            return InstallAgentOverride(
                agentOverride, family, agent.Clients.GetFamilyConfig(family), leases, resolved, identities);
        if (runConfig is null && agent.Clients.GetFamilyConfig(family) is null &&
            !agent.ProviderDefaults.Any(value => value.Family == family))
            return null;

        var composition = _chatClientResolver.Composition;
        if (composition is null || _providerRegistry is null)
            throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = "ProviderCompositionNotInstalled",
                Path = $"clients.{family}",
                Family = family,
                Message = "Provider client resolution requires a generated provider composition."
            });
        var effective = new EffectiveProviderClientConfigResolver(composition,
            _serviceProvider?.GetService(typeof(IProviderAuthenticationDefaults)) as IProviderAuthenticationDefaults)
            .Resolve(agent, family, runConfig is null ? null : CreateRunFamily(family, runConfig), _providerProfileIndex);
        var providerKey = effective.Provider.Backend.ProviderKey;
        var provider = composition.Runtime.GetFactory(
            providerKey, effective.Provider.Backend.BackendKey, family).Factory();
        var factory = provider is CompositeProvider composite
            ? composite.GetTypedFamilyProvider<IProviderClientFactory<TClient>>(family)
            : provider as IProviderClientFactory<TClient>
                ?? throw ClientSetupException.ForConfiguration(
                    effective,
                    "provider.family_unavailable",
                    $"clients.{family}",
                    $"Provider '{providerKey}' backend '{effective.Provider.Backend.BackendKey}' does not implement family '{family}'.");
        var validation = provider.ValidateConfiguration(effective);
        if (!validation.IsValid)
            throw ClientSetupException.FromValidation(validation, effective);

        var bindingDescriptor = new ProviderClientBindingDescriptor
        {
            EffectiveConfig = effective
        };
        var binding = factory.ResolveCredentialBinding(bindingDescriptor);
        var credentialSource = _serviceProvider?.GetService<IProviderCredentialSource>()
            ?? throw ClientSetupException.ForConfiguration(
                effective,
                "provider.credential_service_unavailable",
                "services.IProviderCredentialSource",
                "Provider credential resolution is not configured.",
                "Register an IProviderCredentialSource in the host service provider.");
        var scope = _serviceProvider?.GetService<ProviderAuthorizationScope>()
            ?? new ProviderAuthorizationScope { TrustDomainId = "local-process" };
        var runAuthentication = runConfig?.Provider.GetValueOrDefault()?.Authentication;
        if (runAuthentication is not null && (runConfig is null || !ProviderClientConfigs.IsAuthenticationInherited(runConfig)))
        {
            var authorizer = _serviceProvider?.GetService<IProviderAuthenticationSelectionAuthorizer>();
            if (authorizer is null)
                throw ClientSetupException.ForConfiguration(
                    effective,
                    "AuthenticationSelectionAuthorizerRequired",
                    $"clients.{family}.provider.authentication",
                    "Explicit per-run authentication references require a host selection authorizer.",
                    "Register an authentication-selection authorizer in the host service provider.");
            await authorizer.AuthorizeAsync(new ProviderAuthenticationSelectionContext
            {
                Caller = new ProviderAuthorizationScopeSnapshot
                {
                    TrustDomainId = scope.TrustDomainId,
                    TenantId = scope.TenantId,
                    PrincipalId = scope.PrincipalId
                },
                Backend = effective.Provider.Backend,
                Family = family,
                Authentication = effective.Provider.Authentication,
                Source = ProviderSelectionSource.LocalRun
            }, cancellationToken).ConfigureAwait(false);
        }
        var plan = await credentialSource.PrepareAsync(new ProviderCredentialRequest
        {
            ProviderKey = providerKey,
            BackendKey = effective.Provider.Backend.BackendKey,
            Family = family,
            Authentication = effective.Provider.Authentication.Configuration,
            AuthorizationScope = scope,
            Audience = factory.ResolveCredentialAudience(bindingDescriptor)
        }, cancellationToken).ConfigureAwait(false);
        if (!composition.Descriptors.TryGet(providerKey, out var providerDescriptor) || providerDescriptor is null)
            throw new InvalidOperationException($"Provider descriptor '{providerKey}' is not registered.");
        var backend = providerDescriptor.Backends[effective.Provider.Backend.BackendKey];
        var bindsModel = backend.Families[family].BindsModelToClient;
        var runtimeServices = _serviceProvider?.GetService<IProviderRuntimeServices>()
            ?? new DefaultProviderRuntimeServices(_serviceProvider);
        var lifetime = backend.Families[family].Lifetime;
        IAsyncDisposable owner;
        TClient client;
        if (lifetime != ProviderFamilyLifetime.ReusableClient)
        {
            // A stateful component is this set's own: built for it, never shared through the cache.
            var transfer = binding == ProviderClientCredentialBinding.RequestTime
                ? null
                : new ProviderCredentialTransfer(
                    await credentialSource.AcquireAsync(plan, cancellationToken).ConfigureAwait(false));
            try
            {
                var created = await CreateConstructionFactory(
                    factory, effective, plan, scope, runtimeServices, credentialSource, binding, middleware,
                    _serviceProvider, transfer, lifetime)(cancellationToken).ConfigureAwait(false);
                client = created.Client;
                owner = created.Owner;
            }
            finally
            {
                if (transfer is not null)
                    await transfer.DisposeUnconsumedAsync().ConfigureAwait(false);
            }
        }
        else
        {
            var lease = await AcquireCachedClientAsync().ConfigureAwait(false);
            client = lease.Client;
            owner = lease;
        }

        lock (leases)
            leases.Add(owner);
        lock (resolved)
        {
        var authoring = runAuthoring ?? agent.Clients.GetFamilyConfig(family);
        if (authoring is not null)
            resolved[family] = ProviderClientConfigSnapshot.Clone(authoring, providerKey, family, composition);
        identities[family] = ProviderClientExecutionIdentity.CreateSafe(
            effective.Provider.Backend.ProviderKey,
            effective.Provider.Backend.BackendKey,
            family,
            effective.ModelName,
            $"{effective.Provider.Backend.ProviderKey}/{effective.Provider.Backend.BackendKey}/{family}",
            effective.Provider.Backend.ProviderKey);
        }
        return client;

        async ValueTask<IProviderClientLease<TClient>> AcquireCachedClientAsync()
        {
            if (binding == ProviderClientCredentialBinding.RequestTime)
                return await manager.AcquireAsync(
                    CreateCacheKey(effective, plan, bindsModel,
                        new ProviderClientCredentialCacheIdentity.RequestTime(
                            plan.StableCredentialIdentity,
                            plan.Grant.GrantIdentity)),
                    CreateConstructionFactory(
                        factory, effective, plan, scope, runtimeServices, credentialSource, binding, middleware,
                        _serviceProvider),
                    cancellationToken).ConfigureAwait(false);
            var credential = await credentialSource.AcquireAsync(plan, cancellationToken).ConfigureAwait(false);
            var transfer = new ProviderCredentialTransfer(credential);
            try
            {
                return await manager.AcquireAsync(
                    CreateCacheKey(effective, plan, bindsModel,
                        new ProviderClientCredentialCacheIdentity.ConstructionTime(
                            plan.StableCredentialIdentity,
                            credential.Generation)),
                    CreateConstructionFactory(
                        factory, effective, plan, scope, runtimeServices, credentialSource, binding, middleware,
                        _serviceProvider, transfer),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await transfer.DisposeUnconsumedAsync().ConfigureAwait(false);
            }
        }
        }
    }

    private static Func<CancellationToken, ValueTask<ProviderClientConstruction<TClient>>>
        CreateConstructionFactory<TClient>(
            IProviderClientFactory<TClient> factory,
            EffectiveProviderClientConfig effective,
            ProviderCredentialPlan plan,
            ProviderAuthorizationScope scope,
            IProviderRuntimeServices runtimeServices,
            IProviderCredentialSource credentialSource,
            ProviderClientCredentialBinding binding,
            IReadOnlyList<Func<TClient, IServiceProvider?, TClient>>? middleware,
            IServiceProvider? services,
            ProviderCredentialTransfer? transfer = null,
            ProviderFamilyLifetime lifetime = ProviderFamilyLifetime.ReusableClient)
        where TClient : class => async cancellationToken =>
        {
            IProviderCredentialLease? exactCredential = null;
            try
            {
                ProviderCredentialBindingContext credentialBinding;
                if (binding == ProviderClientCredentialBinding.RequestTime)
                {
                    credentialBinding = new ProviderCredentialBindingContext.RequestTime(
                        credentialSource,
                        plan);
                }
                else
                {
                    exactCredential = transfer!.Consume();
                    credentialBinding = new ProviderCredentialBindingContext.ConstructionTime(plan, exactCredential);
                }
                var created = await factory.CreateAsync(new ProviderClientConstructionContext
                {
                    EffectiveConfig = effective,
                    AuthorizationScope = new ProviderAuthorizationScopeSnapshot
                    {
                        TrustDomainId = scope.TrustDomainId,
                        TenantId = scope.TenantId,
                        PrincipalId = scope.PrincipalId
                    },
                    Grant = plan.Grant,
                    CredentialBinding = credentialBinding,
                    Lifetime = new ProviderComponentLifetimeContext(Lifetime: lifetime),
                    Services = runtimeServices
                }, cancellationToken).ConfigureAwait(false);
                // Accounting sits next to the provider, so the agent's middleware wraps an accounted client.
                var accounted = ProviderFamilyClientRuntime.AddUsageAccounting(
                    created.Client, effective.Family, effective.Provider.Backend.ProviderKey, effective.ModelName);
                var client = ApplyClientMiddleware(accounted, middleware, services);
                return exactCredential is null
                    ? new ProviderClientConstruction<TClient> { Client = client, Owner = created.Owner }
                    : new ProviderClientConstruction<TClient>
                    {
                        Client = client,
                        Owner = new AggregateAsyncOwner(created.Owner, exactCredential)
                    };
            }
            catch
            {
                if (exactCredential is not null)
                    await exactCredential.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        };

    private static TClient ApplyClientMiddleware<TClient>(
        TClient client,
        IReadOnlyList<Func<TClient, IServiceProvider?, TClient>>? middleware,
        IServiceProvider? services)
        where TClient : class
    {
        if (middleware is null)
            return client;
        var current = client;
        for (var index = middleware.Count - 1; index >= 0; index--)
            current = middleware[index](current, services)
                ?? throw new InvalidOperationException("Provider client middleware returned null.");
        return current;
    }

    private static ProviderClientCacheKey CreateCacheKey(
        EffectiveProviderClientConfig effective,
        ProviderCredentialPlan plan,
        bool bindsModel,
        ProviderClientCredentialCacheIdentity credential) => new()
    {
        ProviderKey = effective.Provider.Backend.ProviderKey,
        BackendKey = effective.Provider.Backend.BackendKey,
        Family = effective.Family,
        ModelName = bindsModel ? effective.ModelName : null,
        Credential = credential,
        AuthorizationScopeIdentity = plan.AuthorizationScopeIdentity,
        EffectiveConfigurationFingerprint = effective.ConstructionFingerprint,
        ProviderManifestRevision = effective.ProviderManifestRevision
    };

    private static AgentClientsConfigOverrides CreateRunFamily(
        ProviderClientFamily family,
        IProviderClientConfigOverrides config) =>
        new AgentClientsConfigOverrides().WithFamilyConfig(family, config);

    private static ClientOverride<TClient>? GetOverride<TClient>(IProviderClientConfigOverrides? layer)
        where TClient : class => layer switch
    {
        TextToSpeechClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        SpeechToTextClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        RealtimeClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        ImageGenerationClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        EmbeddingsClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        HostedFilesClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        DecisionClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        ModelCatalogClientConfigOverrides value => value.Override.GetValueOrDefault() as ClientOverride<TClient>,
        _ => null
    };

    private static ClientOverride<TClient>? GetOverride<TClient>(ProviderClientConfig? config)
        where TClient : class => config switch
    {
        TextToSpeechClientConfig value => value.Override as ClientOverride<TClient>,
        SpeechToTextClientConfig value => value.Override as ClientOverride<TClient>,
        RealtimeClientConfig value => value.Override as ClientOverride<TClient>,
        ImageGenerationClientConfig value => value.Override as ClientOverride<TClient>,
        EmbeddingsClientConfig value => value.Override as ClientOverride<TClient>,
        HostedFilesClientConfig value => value.Override as ClientOverride<TClient>,
        DecisionClientConfig value => value.Override as ClientOverride<TClient>,
        ModelCatalogClientConfig value => value.Override as ClientOverride<TClient>,
        _ => null
    };

    /// <summary>
    /// Installs the agent definition's own override for one set. An agent-lifetime transfer is installed once into
    /// the runtime's override roots, which own it, and every set borrows it, the way the chat override is.
    /// </summary>
    private TClient InstallAgentOverride<TClient>(
        ClientOverride<TClient> agentOverride,
        ProviderClientFamily family,
        ProviderClientConfig? config,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities)
        where TClient : class
    {
        if (agentOverride is ClientOverride<TClient>.Transferred { Lifetime: RuntimeOverrideLifetime.Agent } transfer)
        {
            RuntimeOptions.ClientOverrides.InstallFamily(transfer);
            return RecordOverride(agentOverride, family, config, resolved, identities);
        }
        return InstallRunOverride(agentOverride, family, config, leases, resolved, identities);
    }

    private static TClient InstallRunOverride<TClient>(
        ClientOverride<TClient> runtimeOverride,
        ProviderClientFamily family,
        ProviderClientConfig? config,
        List<IAsyncDisposable> leases,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities)
        where TClient : class
    {
        if (runtimeOverride is ClientOverride<TClient>.Transferred transferred)
        {
            if (transferred.Lifetime != RuntimeOverrideLifetime.Run)
                throw new InvalidOperationException("A per-run override must declare Run lifetime.");
            if (!transferred.TryConsume())
                throw new InvalidOperationException("A transferred client override can be installed exactly once.");
            lock (leases) leases.Add(transferred.Owner);
        }
        return RecordOverride(runtimeOverride, family, config, resolved, identities);
    }

    private static TClient RecordOverride<TClient>(
        ClientOverride<TClient> runtimeOverride,
        ProviderClientFamily family,
        ProviderClientConfig? config,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientConfig> resolved,
        ConcurrentDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities)
        where TClient : class
    {
        // Identity the override leaves out is derived (ClientOverride<T>.CreateExecutionIdentity): optional means optional.
        var identity = runtimeOverride.CreateExecutionIdentity(family, config);
        lock (resolved)
        {
            if (config is not null)
                resolved[family] = config;
            identities[family] = identity;
        }
        return runtimeOverride.Client;
    }

    private sealed class ProviderCredentialTransfer(IProviderCredentialLease credential)
    {
        private IProviderCredentialLease? _credential = credential;

        internal IProviderCredentialLease Consume() =>
            Interlocked.Exchange(ref _credential, null)
            ?? throw new InvalidOperationException("The construction credential was already transferred.");

        internal ValueTask DisposeUnconsumedAsync() =>
            Interlocked.Exchange(ref _credential, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
