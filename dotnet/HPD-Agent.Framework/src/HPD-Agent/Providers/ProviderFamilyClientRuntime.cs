#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Providers;

/// <summary>
/// Constructs any of the nine provider client families through the uniform asynchronous
/// authentication, validation, and ownership contract.
/// </summary>
internal sealed class ProviderFamilyClientRuntime
{
    private readonly ProviderComposition _composition;
    private readonly IProviderRegistry _providers;
    private readonly IServiceProvider _services;

    /// <summary>Creates a family-neutral provider client runtime.</summary>
    /// <param name="composition">The immutable generated provider composition.</param>
    /// <param name="providers">The runtime provider registry.</param>
    /// <param name="services">Host services containing credential and authorization infrastructure.</param>
    public ProviderFamilyClientRuntime(
        ProviderComposition composition,
        IProviderRegistry providers,
        IServiceProvider services)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>The trust boundary this runtime's credentials are authorized in; the same for every client it builds.</summary>
    public ProviderAuthorizationScope AuthorizationScope =>
        _services.GetService<ProviderAuthorizationScope>()
            ?? new ProviderAuthorizationScope { TrustDomainId = "local-process" };

    /// <summary>
    /// The credential request a client built from <paramref name="agentConfig"/> makes, without validating the
    /// configuration, acquiring a credential or contacting the provider. A host signs an account in with this request
    /// so the stored authorization is the one that client finds.
    /// </summary>
    public ProviderCredentialRequest CreateCredentialRequest<TClient>(AgentConfig agentConfig, ProviderClientFamily family)
        where TClient : class
    {
        ArgumentNullException.ThrowIfNull(agentConfig);
        var (effective, _, factory) = Resolve<TClient>(agentConfig, family, null);
        return CredentialRequest(effective, family, factory,
            new ProviderClientBindingDescriptor { EffectiveConfig = effective });
    }

    private (EffectiveProviderClientConfig Effective, IProvider Provider, IProviderClientFactory<TClient> Factory) Resolve<TClient>(
        AgentConfig agentConfig, ProviderClientFamily family, AgentClientsConfigOverrides? runClients)
        where TClient : class
    {
        var effective = new EffectiveProviderClientConfigResolver(_composition, _services.GetService<IProviderAuthenticationDefaults>())
            .Resolve(agentConfig, family, runClients);
        var providerKey = effective.Provider.Backend.ProviderKey;
        var provider = _composition.Runtime.GetFactory(
            providerKey, effective.Provider.Backend.BackendKey, family).Factory();
        var factory = provider is CompositeProvider composite
            ? composite.GetTypedFamilyProvider<IProviderClientFactory<TClient>>(family)
            : provider as IProviderClientFactory<TClient>
                ?? throw ClientSetupException.ForConfiguration(
                    effective,
                    "provider.family_unavailable",
                    $"clients.{family}",
                    $"Provider '{providerKey}' does not implement the async factory for family '{family}'.");
        return (effective, provider, factory);
    }

    private ProviderCredentialRequest CredentialRequest<TClient>(
        EffectiveProviderClientConfig effective,
        ProviderClientFamily family,
        IProviderClientFactory<TClient> factory,
        ProviderClientBindingDescriptor bindingDescriptor)
        where TClient : class => new()
        {
            ProviderKey = effective.Provider.Backend.ProviderKey,
            BackendKey = effective.Provider.Backend.BackendKey,
            Family = family,
            Authentication = effective.Provider.Authentication.Configuration,
            AuthorizationScope = AuthorizationScope,
            Audience = factory.ResolveCredentialAudience(bindingDescriptor)
        };

    /// <summary>Resolves and constructs one owned provider-family client asynchronously.</summary>
    /// <typeparam name="TClient">The exact client or leaf-package product contract.</typeparam>
    /// <param name="agentConfig">The durable agent provider profiles and defaults.</param>
    /// <param name="family">The requested provider client family.</param>
    /// <param name="runClients">Optional portable per-run family selections.</param>
    /// <param name="source">The provenance used for mandatory selection authorization.</param>
    /// <param name="lifetime">The component lifetime required by the caller.</param>
    /// <param name="cancellationToken">A token that cancels resolution or construction.</param>
    /// <returns>The client and its exact asynchronous lifetime owner.</returns>
    public async ValueTask<ProviderClientConstruction<TClient>> CreateAsync<TClient>(
        AgentConfig agentConfig,
        ProviderClientFamily family,
        AgentClientsConfigOverrides? runClients = null,
        ProviderSelectionSource source = ProviderSelectionSource.BuilderLocal,
        ProviderComponentLifetimeContext? lifetime = null,
        CancellationToken cancellationToken = default)
        where TClient : class
    {
        ArgumentNullException.ThrowIfNull(agentConfig);
        var (effective, provider, factory) = Resolve<TClient>(agentConfig, family, runClients);
        var providerKey = effective.Provider.Backend.ProviderKey;
        var validation = provider.ValidateConfiguration(effective);
        if (!validation.IsValid)
            throw ClientSetupException.FromValidation(validation, effective);

        var scope = AuthorizationScope;
        var runSelection = runClients?.GetFamilyConfig(family);
        var runAuthentication = runSelection?.Provider.GetValueOrDefault()?.Authentication;
        if (source is not ProviderSelectionSource.BuilderLocal &&
            runAuthentication is not null &&
            (runSelection is null || !ProviderClientConfigs.IsAuthenticationInherited(runSelection)))
        {
            var authorizer = _services.GetService<IProviderAuthenticationSelectionAuthorizer>();
            if (authorizer is null)
                throw ClientSetupException.ForConfiguration(
                    effective,
                    "AuthenticationSelectionAuthorizerRequired",
                    $"clients.{family}.provider.authentication",
                    "Explicit non-builder authentication references require a host selection authorizer.",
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
                Source = source
            }, cancellationToken).ConfigureAwait(false);
        }

        var credentialSource = _services.GetService<IProviderCredentialSource>()
            ?? throw ClientSetupException.ForConfiguration(
                effective,
                "provider.credential_service_unavailable",
                "services.IProviderCredentialSource",
                "Provider credential resolution is not configured.",
                "Register an IProviderCredentialSource in the host service provider.");
        var bindingDescriptor = new ProviderClientBindingDescriptor
        {
            EffectiveConfig = effective
        };
        var plan = await credentialSource.PrepareAsync(
            CredentialRequest(effective, family, factory, bindingDescriptor), cancellationToken).ConfigureAwait(false);
        var binding = factory.ResolveCredentialBinding(bindingDescriptor);
        IProviderCredentialLease? credential = null;
        try
        {
            ProviderCredentialBindingContext credentialBinding;
            if (binding == ProviderClientCredentialBinding.RequestTime)
            {
                credentialBinding = new ProviderCredentialBindingContext.RequestTime(credentialSource, plan);
            }
            else
            {
                credential = await credentialSource.AcquireAsync(plan, cancellationToken).ConfigureAwait(false);
                credentialBinding = new ProviderCredentialBindingContext.ConstructionTime(plan, credential);
            }
            var descriptor = _composition.Descriptors.TryGet(providerKey, out var found) && found is not null
                ? found.Backends[effective.Provider.Backend.BackendKey].Families[family]
                : throw new InvalidOperationException($"Provider descriptor '{providerKey}' is not registered.");
            if (lifetime is not null && lifetime.Lifetime != descriptor.Lifetime)
                throw ClientSetupException.ForConfiguration(
                    effective,
                    "ProviderLifetimeMismatch",
                    $"clients.{family}.lifetime",
                    $"Provider family '{family}' requires lifetime '{descriptor.Lifetime}', not '{lifetime.Lifetime}'.");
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
                Lifetime = lifetime ?? new ProviderComponentLifetimeContext(Lifetime: descriptor.Lifetime),
                Services = _services.GetService<IProviderRuntimeServices>()
                    ?? new DefaultProviderRuntimeServices(_services)
            }, cancellationToken).ConfigureAwait(false);
            created = created with
            {
                Client = AddUsageAccounting(created.Client, family, providerKey, effective.ModelName)
            };
            if (credential is null)
                return created;
            var owner = new AggregateAsyncOwner(created.Owner, credential);
            credential = null;
            return new ProviderClientConstruction<TClient> { Client = created.Client, Owner = owner };
        }
        catch
        {
            if (credential is not null)
                await credential.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Wraps a provider-created client of a non-chat family so each call inside a message turn reports a
    /// <see cref="ProviderOperationUsageEvent"/>. Chat and realtime responses are accounted by the agent loop.
    /// </summary>
    internal static TClient AddUsageAccounting<TClient>(
        TClient client,
        ProviderClientFamily family,
        string providerKey,
        string? modelId) where TClient : class
    {
        object accounted = family switch
        {
            ProviderClientFamily.Embeddings when client is Microsoft.Extensions.AI.IEmbeddingGenerator embeddings =>
                new UsageAccountingEmbeddingGenerator(
                    (Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>)embeddings,
                    providerKey,
                    modelId),
            ProviderClientFamily.ImageGeneration when client is Microsoft.Extensions.AI.IImageGenerator images =>
                new UsageAccountingImageGenerator(images, providerKey, modelId),
            ProviderClientFamily.HostedFiles when client is Microsoft.Extensions.AI.IHostedFileClient files =>
                new UsageAccountingHostedFileClient(files, providerKey),
            ProviderClientFamily.Decision when client is Microsoft.Extensions.AI.IDecisionClient decisions =>
                new UsageAccountingDecisionClient(decisions, providerKey, modelId),
            _ => client
        };
        return (TClient)accounted;
    }
}
