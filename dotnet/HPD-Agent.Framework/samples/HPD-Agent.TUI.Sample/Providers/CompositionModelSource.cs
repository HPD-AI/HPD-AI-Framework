using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;

namespace HPD.Agent.TUI.Sample.Providers;

/// <summary>
/// The providers and models a server offers, read through <see cref="IAgentCompositionService"/> (the server's
/// <c>/composition/providers</c>). Used in <c>connect</c> mode, where this machine's secrets and provider composition say
/// nothing about what the server can run.
/// </summary>
internal sealed class CompositionModelSource(IAgentCompositionService composition) : IModelSource
{
    public string Origin => "the server";

    public IReadOnlyList<string> ProviderKeys => ChatProviders().Select(static provider => provider.Key).ToArray();

    // Whether the server has a provider's secrets is not something it reports (GetSecretSourceAsync is server-only), so
    // every provider reads as ready; a message that fails there says why.
    public Task<IReadOnlyList<ProviderChoice>> GetProvidersAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ProviderChoice>>(ChatProviders()
            .Select(static provider => new ProviderChoice(provider.Key, provider.DisplayName, IsReady: true))
            .OrderBy(static provider => provider.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray());

    public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default)
    {
        var provider = composition.ListProviders()
            .FirstOrDefault(provider => string.Equals(provider.Key, providerKey, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<ModelDescriptor> models = provider is null
            ? []
            : ModelPresentation.Order(provider.Models.Select(model => new ModelDescriptor
            {
                Key = new ModelKey(provider.Key, "", model.Id),
                DisplayName = model.DisplayName,
                Limits = model.ContextWindow is null ? null : new ModelLimits(model.ContextWindow, null, null),
                Capabilities = new ModelCapabilities { Tools = model.SupportsToolCalls },
                Lifecycle = model.Status is null ? null : new ModelLifecycle(null, null, model.Status, null)
            }));
        return Task.FromResult(models);
    }

    private IEnumerable<HPD.Agent.Hosting.Data.ProviderDescriptorDto> ChatProviders()
        => composition.ListProviders()
            .Where(static provider => provider.Families.Contains("Chat", StringComparer.OrdinalIgnoreCase));
}
