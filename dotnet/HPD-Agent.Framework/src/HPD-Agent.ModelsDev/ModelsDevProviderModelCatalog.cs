using HPD.Agent.Providers;

namespace HPD.Agent.ModelsDev;

/// <summary>
/// Supplies a runtime's provider models from the models.dev catalog: each HPD provider key is mapped to its models.dev
/// provider (<see cref="ModelsDevProviderMappings"/>) and every model of that provider is described.
/// </summary>
public sealed class ModelsDevProviderModelCatalog : IProviderModelCatalog
{
    private readonly IModelsDevCatalog _catalog;
    private readonly ModelsDevProviderMappings _mappings;
    private readonly ModelsDevRefreshMode _refreshMode;

    /// <summary>Creates a provider model catalog over a models.dev catalog.</summary>
    /// <param name="catalog">The models.dev catalog, such as a <see cref="ModelsDevStore"/>.</param>
    /// <param name="mappings">The provider key mappings; <see cref="ModelsDevProviderMappings.Default"/> when omitted.</param>
    /// <param name="refreshMode">How the catalog snapshot is read; <see cref="ModelsDevRefreshMode.IfStale"/> by default.</param>
    public ModelsDevProviderModelCatalog(
        IModelsDevCatalog catalog,
        ModelsDevProviderMappings? mappings = null,
        ModelsDevRefreshMode refreshMode = ModelsDevRefreshMode.IfStale)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _mappings = mappings ?? ModelsDevProviderMappings.Default;
        _refreshMode = refreshMode;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> GetModelsAsync(
        IReadOnlyList<string> providerKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerKeys);
        var result = new Dictionary<string, IReadOnlyList<ProviderModelDescriptor>>(StringComparer.OrdinalIgnoreCase);
        if (providerKeys.Count == 0)
            return result;

        var database = (await _catalog.GetSnapshotAsync(_refreshMode, cancellationToken).ConfigureAwait(false)).Database;
        foreach (var providerKey in providerKeys)
        {
            if (_mappings.ToModelsDevProviderId(providerKey) is not { } providerId ||
                !database.Providers.TryGetValue(providerId, out var provider))
                continue;
            result[providerKey] = provider.Models
                .OrderBy(static model => model.Key, StringComparer.Ordinal)
                .Select(static model => Describe(model.Key, model.Value))
                .ToArray();
        }
        return result;
    }

    private static ProviderModelDescriptor Describe(string id, ModelsDevModel model) => new(id)
    {
        DisplayName = model.Name,
        ModelFamily = model.Family,
        ContextWindow = model.Limit?.Context,
        MaxInputTokens = model.Limit?.Input,
        MaxOutputTokens = model.Limit?.Output,
        InputModalities = model.Modalities?.Input.ToArray() ?? [],
        OutputModalities = model.Modalities?.Output.ToArray() ?? [],
        SupportsReasoning = model.Reasoning,
        SupportsToolCalls = model.ToolCall,
        SupportsAttachments = model.Attachment,
        ReleaseDate = model.ReleaseDate,
        Status = model.Status
    };
}

/// <summary>Builds runtimes whose providers list their models.dev models.</summary>
public static class AgentRuntimeBuilderModelsDevExtensions
{
    /// <summary>
    /// Lists each provider's models from the models.dev catalog in the runtime's composition
    /// (<see cref="ProviderDescriptor.Models"/>). The catalog is read once, when the runtime is built.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="catalog">The models.dev catalog, such as a <see cref="ModelsDevStore"/>.</param>
    /// <param name="mappings">The provider key mappings; <see cref="ModelsDevProviderMappings.Default"/> when omitted.</param>
    /// <param name="refreshMode">How the catalog snapshot is read; <see cref="ModelsDevRefreshMode.IfStale"/> by default.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithModelsDev(
        this AgentRuntimeBuilder builder,
        IModelsDevCatalog catalog,
        ModelsDevProviderMappings? mappings = null,
        ModelsDevRefreshMode refreshMode = ModelsDevRefreshMode.IfStale)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithProviderModelCatalog(new ModelsDevProviderModelCatalog(catalog, mappings, refreshMode));
    }
}
