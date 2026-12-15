using System.Runtime.CompilerServices;
using HPD.Agent.Providers;

namespace HPD.Agent.ModelsDev;

/// <summary>
/// An <see cref="IModelCatalogClient"/> over the models.dev catalog: the <c>modelsdev</c> provider's client, also
/// usable directly with any <see cref="IModelsDevCatalog"/>.
/// </summary>
/// <remarks>
/// models.dev lists models per provider, not per backend, so a model's details are the same on every backend of its
/// provider. <see cref="GetModelAsync"/> answers for the backend it is asked about; <see cref="ListModelsAsync"/>
/// names the queried backend, or <see cref="AnyBackend"/> when the query names none. Every value is labelled
/// <see cref="ModelFieldConfidence.Cataloged"/> with source <c>modelsdev</c> and the snapshot's retrieval time.
/// </remarks>
public sealed class ModelsDevModelCatalogClient : IModelCatalogClient
{
    /// <summary>The source id this client puts on every value, <c>modelsdev</c>.</summary>
    public const string SourceId = ModelsDevCatalogProvider.Key;

    /// <summary>The backend key of a listed model when the query names no backend: models.dev has no backends.</summary>
    public const string AnyBackend = "";

    private readonly IModelsDevCatalog _catalog;
    private readonly ModelsDevProviderMappings _mappings;
    private readonly ModelsDevRefreshMode _refreshMode;

    /// <summary>Creates a client over <paramref name="catalog"/>.</summary>
    /// <param name="catalog">The models.dev catalog.</param>
    /// <param name="mappings">Maps HPD provider keys to models.dev provider ids; <see cref="ModelsDevProviderMappings.Default"/> when null.</param>
    /// <param name="refreshMode">How each lookup refreshes the catalog.</param>
    public ModelsDevModelCatalogClient(
        IModelsDevCatalog catalog,
        ModelsDevProviderMappings? mappings = null,
        ModelsDevRefreshMode refreshMode = ModelsDevRefreshMode.IfStale)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _mappings = mappings ?? ModelsDevProviderMappings.Default;
        _refreshMode = refreshMode;
    }

    /// <inheritdoc />
    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_mappings.ToModelsDevProviderId(model.ProviderKey) is not { } providerId)
            return null;
        var snapshot = await _catalog.GetSnapshotAsync(_refreshMode, cancellationToken).ConfigureAwait(false);
        if (!snapshot.Database.Providers.TryGetValue(providerId, out var provider))
            return null;
        if (!provider.Models.TryGetValue(model.ModelName, out var entry) &&
            !(string.Equals(providerId, "amazon-bedrock", StringComparison.OrdinalIgnoreCase) &&
              ModelsDevStore.TryStripBedrockPrefix(model.ModelName, out var stripped) &&
              provider.Models.TryGetValue(stripped, out entry)))
            return null;
        return ToDescriptor(model, entry!, snapshot.RetrievedAt);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var snapshot = await _catalog.GetSnapshotAsync(_refreshMode, cancellationToken).ConfigureAwait(false);
        // Every listed model carries the queried backend, so the backend needs no further filtering.
        var filter = query with { BackendKey = null };
        foreach (var (providerId, provider) in snapshot.Database.Providers.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (_mappings.ToHpdProviderKey(providerId) is not { } providerKey)
                continue;
            if (query.ProviderKey is not null &&
                !string.Equals(query.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var (modelName, entry) in provider.Models.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var descriptor = ToDescriptor(
                    new ModelKey(providerKey, query.BackendKey ?? AnyBackend, modelName), entry, snapshot.RetrievedAt);
                if (filter.Matches(descriptor))
                    yield return descriptor;
            }
        }
    }

    /// <summary>Translates one models.dev entry. Only values models.dev states are set.</summary>
    internal static ModelDescriptor ToDescriptor(ModelKey key, ModelsDevModel model, DateTimeOffset retrievedAt) =>
        new ModelDescriptor
        {
            Key = key,
            DisplayName = model.Name,
            Limits = model.Limit is { } limit && (limit.Context ?? limit.Input ?? limit.Output) is not null
                ? new ModelLimits(limit.Context, limit.Input, limit.Output)
                : null,
            Capabilities = new ModelCapabilities
            {
                Tools = model.ToolCall,
                Reasoning = model.Reasoning,
                Temperature = model.Temperature,
                Attachments = model.Attachment,
                InputModalities = model.Modalities?.Input,
                OutputModalities = model.Modalities?.Output
            },
            Pricing = model.Cost is { } cost ? ToPricing(cost) : null,
            Lifecycle = new ModelLifecycle(model.Family, model.ReleaseDate, model.Status, model.OpenWeights)
        }.Attribute(SourceId, ModelFieldConfidence.Cataloged, retrievedAt);

    private static ModelPricing ToPricing(ModelsDevCost cost) => new()
    {
        Currency = "USD",
        InputPerMillion = cost.Input,
        OutputPerMillion = cost.Output,
        ReasoningPerMillion = cost.Reasoning,
        CacheReadPerMillion = cost.CacheRead,
        CacheWritePerMillion = cost.CacheWrite,
        InputAudioPerMillion = cost.InputAudio,
        OutputAudioPerMillion = cost.OutputAudio,
        Tiers = cost.Tiers.Count == 0
            ? null
            : cost.Tiers.Select(static tier => new ModelPricingTier
            {
                Kind = tier.Tier.Type,
                Threshold = tier.Tier.Size,
                InputPerMillion = tier.Input,
                OutputPerMillion = tier.Output,
                ReasoningPerMillion = tier.Reasoning,
                CacheReadPerMillion = tier.CacheRead,
                CacheWritePerMillion = tier.CacheWrite,
                InputAudioPerMillion = tier.InputAudio,
                OutputAudioPerMillion = tier.OutputAudio
            }).ToArray()
    };
}
