using HPD.Agent.ModelsDev;

namespace HPD.Agent.TUI.Sample.Providers;

/// <summary>Providers and their models, from the models.dev catalog (downloaded once, then cached on disk).</summary>
internal sealed class ModelCatalog(
    ModelsDevStore store,
    IModelsDevProviderState state,
    ModelsDevProviderMappings mappings,
    Func<IReadOnlyList<string>> providerKeys) : IModelSource
{
    public IReadOnlyList<string> ProviderKeys => providerKeys();

    public string Origin => "models.dev";

    /// <summary>The providers models.dev knows that this app can use, with whether each is ready to call.</summary>
    public async Task<IReadOnlyList<ProviderChoice>> GetProvidersAsync(CancellationToken cancellationToken = default)
    {
        var database = (await store.GetSnapshotAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Database;
        var providers = new List<ProviderChoice>();
        foreach (var (modelsDevId, providerKey) in mappings.ModelsDevToHpd)
        {
            if (!database.Providers.ContainsKey(modelsDevId))
                continue;
            var status = await state.GetStatusAsync(providerKey, cancellationToken).ConfigureAwait(false);
            if (status.IsRegistered)
                providers.Add(new ProviderChoice(providerKey, DisplayName(providerKey), status.IsAuthenticated));
        }

        return providers
            .OrderByDescending(static provider => provider.IsReady)
            .ThenBy(static provider => provider.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The provider's models: stable ones first, then free ones, then by name.</summary>
    public async Task<IReadOnlyList<ModelChoice>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default)
    {
        if (mappings.ToModelsDevProviderId(providerKey) is not { } modelsDevId)
            return [];
        var database = (await store.GetSnapshotAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Database;
        if (!database.Providers.TryGetValue(modelsDevId, out var provider))
            return [];

        return provider.Models
            .Select(pair => new ModelChoice(
                pair.Key,
                pair.Value.Name ?? pair.Key,
                IsStable: string.Equals(pair.Value.Status, "stable", StringComparison.OrdinalIgnoreCase),
                IsFree: pair.Value.Cost?.Input == 0m && pair.Value.Cost?.Output == 0m,
                SupportsTools: pair.Value.ToolCall,
                ContextWindow: pair.Value.Limit?.Context))
            .OrderByDescending(static model => model.IsStable)
            .ThenByDescending(static model => model.IsFree)
            .ThenBy(static model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string DisplayName(string providerKey) => providerKey switch
    {
        "google-ai" => "Google AI",
        "openrouter" => "OpenRouter",
        "huggingface" => "Hugging Face",
        "bedrock" => "Amazon Bedrock",
        "openai" => "OpenAI",
        _ => string.Join(' ', providerKey.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(static part => char.ToUpperInvariant(part[0]) + part[1..]))
    };
}

/// <summary>Where /model gets its providers and models: the models.dev catalog, or a server's composition.</summary>
internal interface IModelSource
{
    /// <summary>Names the source in error notices.</summary>
    string Origin { get; }

    /// <summary>The provider keys that can be picked, for argument completion.</summary>
    IReadOnlyList<string> ProviderKeys { get; }

    Task<IReadOnlyList<ProviderChoice>> GetProvidersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModelChoice>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default);
}

/// <summary>A provider for the model picker.</summary>
/// <param name="Key">The provider key, such as <c>openrouter</c>.</param>
/// <param name="Name">The display name.</param>
/// <param name="IsReady">Whether its secrets are set.</param>
internal sealed record ProviderChoice(string Key, string Name, bool IsReady);

/// <summary>A model for the model picker.</summary>
internal sealed record ModelChoice(
    string Id,
    string Name,
    bool IsStable,
    bool IsFree,
    bool SupportsTools,
    long? ContextWindow)
{
    /// <summary>One line for a list: the id, then what is worth knowing before picking it.</summary>
    public string Describe()
    {
        var notes = new List<string>();
        if (IsFree) notes.Add("free");
        if (!SupportsTools) notes.Add("no tools");
        if (ContextWindow is { } context) notes.Add($"{context / 1000:N0}k context");
        return notes.Count == 0 ? Id : $"{Id}  ({string.Join(", ", notes)})";
    }
}
