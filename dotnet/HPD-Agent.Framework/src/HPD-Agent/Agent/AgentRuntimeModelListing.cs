using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>The models of one provider, as listed by <see cref="AgentRuntime.ListModelsAsync"/>.</summary>
/// <param name="Models">The models, each merged <c>Declared &gt; Native &gt; Observed &gt; Fallback</c>.</param>
/// <param name="UsedNativeCatalog">Whether the provider's own catalog answered, so the list is the provider's live models.</param>
/// <param name="Diagnostics">Sources that failed or were unavailable. Never carries a credential.</param>
public sealed record ModelListing(
    IReadOnlyList<ModelDescriptor> Models,
    bool UsedNativeCatalog,
    IReadOnlyList<ModelCatalogDiagnostic> Diagnostics);

public sealed partial class AgentRuntime
{
    private const string ModelListingAgentId = "hpd.model-listing";
    private const string ModelListingOwner = "model-listing";
    private const string FallbackCatalogProviderKey = "modelsdev";
    private readonly SemaphoreSlim _modelListingGate = new(1, 1);
    private bool _modelListingAgentDefined;

    /// <summary>
    /// Lists the models of <paramref name="providerKey"/> before any agent that uses it exists: what the provider's own
    /// catalog reports for this runtime's credentials, merged field by field over the fallback catalog (models.dev)
    /// and the host's declared models, the way <see cref="AgentClientSet.GetModelAsync"/> merges a model at run time.
    /// </summary>
    /// <param name="providerKey">The provider, such as <c>openai</c>.</param>
    /// <param name="backendKey">The backend, or null for the provider's default.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <remarks>
    /// When the provider has no catalog, no credential, or its catalog fails, the list is the fallback catalog's
    /// (<see cref="ModelListing.UsedNativeCatalog"/> is false) and the reason is in <see cref="ModelListing.Diagnostics"/>;
    /// a failing source never throws. Credentials come from the runtime's secret resolvers and are never logged.
    /// </remarks>
    public async ValueTask<ModelListing> ListModelsAsync(
        string providerKey,
        string? backendKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ThrowIfDisposed();
        var diagnostics = new List<ModelCatalogDiagnostic>();
        var composition = ProviderComposition;
        string? canonical = null;
        string? backend = backendKey;
        var hasNative = false;
        if (composition is not null && composition.Descriptors.TryGet(providerKey, out var descriptor) && descriptor is not null)
        {
            canonical = descriptor.ProviderKey;
            if (backend is null)
                backend = (descriptor.Backends.Values.FirstOrDefault(static candidate => candidate.IsDefault)
                    ?? descriptor.Backends.Values.FirstOrDefault())?.BackendKey;
            hasNative = backend is not null &&
                descriptor.Backends.TryGetValue(backend, out var selected) &&
                selected.Families.ContainsKey(ProviderClientFamily.ModelCatalog);
        }
        canonical ??= providerKey;
        var hasFallback = composition is not null &&
            composition.Descriptors.TryGet(FallbackCatalogProviderKey, out var fallbackDescriptor) &&
            fallbackDescriptor is not null && fallbackDescriptor.Families.ContainsKey(ProviderClientFamily.ModelCatalog);

        var agent = await GetModelListingAgentAsync(hasFallback, cancellationToken).ConfigureAwait(false);
        var query = new ModelQuery { ProviderKey = canonical, BackendKey = null };

        List<ModelDescriptor>? native = null;
        if (hasNative)
        {
            await using var clients = agent.AcquireClients(new AgentRunConfig
            {
                Clients = new ClientsSettings
                {
                    ModelCatalog = new ModelCatalogClientSettings
                    {
                        Provider = new ProviderReference { Key = canonical, Backend = backend }
                    }
                }
            });
            try
            {
                if (await clients.GetModelCatalogClientAsync(cancellationToken).ConfigureAwait(false) is { } catalog)
                {
                    native = [];
                    await foreach (var model in catalog.ListModelsAsync(query, cancellationToken).ConfigureAwait(false))
                        native.Add(model);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                native = null;
                diagnostics.Add(new ModelCatalogDiagnostic(canonical, "model_catalog.source_failed",
                    $"The model catalog of provider '{canonical}' failed: {exception.Message}"));
            }
        }
        else
        {
            diagnostics.Add(new ModelCatalogDiagnostic(canonical, "model_catalog.native_unavailable",
                $"Provider '{canonical}' has no model catalog."));
        }

        var fallback = new List<ModelDescriptor>();
        if (hasFallback)
        {
            await using var clients = agent.AcquireClients(null);
            try
            {
                if (await clients.GetModelCatalogClientAsync(cancellationToken).ConfigureAwait(false) is { } catalog)
                    await foreach (var model in catalog.ListModelsAsync(query, cancellationToken).ConfigureAwait(false))
                        fallback.Add(model);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                diagnostics.Add(new ModelCatalogDiagnostic(FallbackCatalogProviderKey, "model_catalog.source_failed",
                    $"The fallback model catalog failed: {exception.Message}"));
            }
        }

        var fallbackByName = new Dictionary<string, ModelDescriptor>(StringComparer.Ordinal);
        foreach (var model in fallback)
            fallbackByName.TryAdd(model.Key.ModelName, model);

        var declared = Models.Declared.All
            .Where(model => string.Equals(model.Key.ProviderKey, canonical, StringComparison.OrdinalIgnoreCase) &&
                (backendKey is null || string.Equals(model.Key.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var merged = new Dictionary<ModelKey, ModelDescriptor>(ModelKeyComparer.Instance);
        // The provider's own list is the list when it answered; otherwise the fallback catalog's is.
        foreach (var model in native ?? fallback)
        {
            var key = model.Key;
            merged[key] = ModelDescriptorMerge.Merge(
                key,
                Models.Declared.Get(key),
                native is null ? null : model,
                Models.Observed.Get(key),
                native is null ? model : fallbackByName.GetValueOrDefault(key.ModelName),
                null);
        }
        foreach (var model in declared)
            if (!merged.ContainsKey(model.Key))
                merged[model.Key] = ModelDescriptorMerge.Merge(
                    model.Key, model, null, Models.Observed.Get(model.Key),
                    fallbackByName.GetValueOrDefault(model.Key.ModelName), null);
        return new ModelListing(merged.Values.ToArray(), native is not null, diagnostics);
    }

    private async ValueTask<Agent> GetModelListingAgentAsync(bool withFallbackCatalog, CancellationToken cancellationToken)
    {
        if (!Volatile.Read(ref _modelListingAgentDefined))
        {
            await _modelListingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_modelListingAgentDefined)
                {
                    var config = new AgentConfig { Name = ModelListingAgentId };
                    if (withFallbackCatalog)
                        config.Clients = config.Clients with
                        {
                            ModelCatalog = new ModelCatalogClientSettings
                            {
                                Provider = new ProviderReference { Key = FallbackCatalogProviderKey }
                            }
                        };
                    await Catalog.SetFeatureDefinitionAsync(
                        ModelListingAgentId, config, ModelListingOwner, null, cancellationToken).ConfigureAwait(false);
                    Volatile.Write(ref _modelListingAgentDefined, true);
                }
            }
            finally
            {
                _modelListingGate.Release();
            }
        }
        return await Catalog.GetOrBuildAsync(ModelListingAgentId, cancellationToken).ConfigureAwait(false);
    }
}
