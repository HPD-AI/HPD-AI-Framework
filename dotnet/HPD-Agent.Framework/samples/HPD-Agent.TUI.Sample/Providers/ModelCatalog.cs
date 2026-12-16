using HPD.Agent.ModelsDev;
using HPD.Agent.Providers;

namespace HPD.Agent.TUI.Sample.Providers;

/// <summary>
/// Providers and their models. Providers come from a model catalog client (models.dev, which caches on disk). A
/// provider with its secrets set lists its own live models (<paramref name="listNative"/>, merged over models.dev as
/// the runtime merges them); with no secrets, or when the provider's catalog fails or has none, the models are
/// models.dev's.
/// </summary>
internal sealed class ModelCatalog(
    IModelCatalogClient catalog,
    IModelsDevProviderState state,
    Func<IReadOnlyList<string>> providerKeys,
    string origin = "models.dev",
    Func<string, CancellationToken, Task<ModelListing>>? listNative = null) : IModelSource
{
    public IReadOnlyList<string> ProviderKeys => providerKeys();

    public string Origin => origin;

    /// <summary>The providers the catalog lists that this app can use, with whether each is ready to call.</summary>
    public async Task<IReadOnlyList<ProviderChoice>> GetProvidersAsync(CancellationToken cancellationToken = default)
    {
        var usable = providerKeys().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in catalog.ListModelsAsync(new ModelQuery(), cancellationToken).ConfigureAwait(false))
            if (usable.Contains(model.Key.ProviderKey))
                listed.Add(model.Key.ProviderKey);

        var providers = new List<ProviderChoice>();
        foreach (var providerKey in listed)
        {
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
    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default)
    {
        if (await TryListNativeAsync(providerKey, cancellationToken).ConfigureAwait(false) is { } native)
            return ModelPresentation.Order(native);
        var models = new List<ModelDescriptor>();
        await foreach (var model in catalog.ListModelsAsync(new ModelQuery { ProviderKey = providerKey }, cancellationToken).ConfigureAwait(false))
            models.Add(model);
        return ModelPresentation.Order(models);
    }

    // A failure here is never fatal and never shown with detail: the user still gets models.dev's list.
    private async Task<IReadOnlyList<ModelDescriptor>?> TryListNativeAsync(string providerKey, CancellationToken cancellationToken)
    {
        if (listNative is null)
            return null;
        try
        {
            var status = await state.GetStatusAsync(providerKey, cancellationToken).ConfigureAwait(false);
            if (!status.IsRegistered || !status.IsAuthenticated)
                return null;
            var listing = await listNative(providerKey, cancellationToken).ConfigureAwait(false);
            return listing.UsedNativeCatalog && listing.Models.Count > 0 ? listing.Models : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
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

    Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default);
}

/// <summary>A provider for the model picker.</summary>
/// <param name="Key">The provider key, such as <c>openrouter</c>.</param>
/// <param name="Name">The display name.</param>
/// <param name="IsReady">Whether its secrets are set.</param>
internal sealed record ProviderChoice(string Key, string Name, bool IsReady);

/// <summary>How the model picker orders and words <see cref="ModelDescriptor"/>s.</summary>
internal static class ModelPresentation
{
    /// <summary>The model name the user sees: the display name, else the id.</summary>
    public static string Name(ModelDescriptor model) => model.DisplayName ?? model.Key.ModelName;

    /// <summary>Stable models first (a model with no stated status counts as stable), then free ones, then by name.</summary>
    public static IReadOnlyList<ModelDescriptor> Order(IEnumerable<ModelDescriptor> models)
        => models
            .OrderByDescending(IsStable)
            .ThenByDescending(IsFree)
            .ThenBy(Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static bool IsStable(ModelDescriptor model)
        => model.Lifecycle?.Status is null || string.Equals(model.Lifecycle.Status, "stable", StringComparison.OrdinalIgnoreCase);

    public static bool IsFree(ModelDescriptor model)
        => model.Pricing is { InputPerMillion: 0m, OutputPerMillion: 0m };

    /// <summary>One line for a list: the id, then what is worth knowing before picking it.</summary>
    public static string Describe(ModelDescriptor model)
    {
        var notes = new List<string>();
        if (IsFree(model)) notes.Add("free");
        if (model.Capabilities?.Tools == false) notes.Add("no tools");
        if ((model.Limits?.ContextWindow ?? model.Limits?.InputTokens) is { } context) notes.Add($"{context / 1000:N0}k context");
        return notes.Count == 0 ? model.Key.ModelName : $"{model.Key.ModelName}  ({string.Join(", ", notes)})";
    }
}
