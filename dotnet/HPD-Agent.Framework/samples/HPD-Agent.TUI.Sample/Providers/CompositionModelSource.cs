using HPD.Agent.Hosting.Lifecycle;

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

    public Task<IReadOnlyList<ModelChoice>> GetModelsAsync(string providerKey, CancellationToken cancellationToken = default)
    {
        var provider = composition.ListProviders()
            .FirstOrDefault(provider => string.Equals(provider.Key, providerKey, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<ModelChoice> models = provider is null
            ? []
            : provider.Models
                .Select(static model => new ModelChoice(
                    model.Id,
                    model.DisplayName ?? model.Id,
                    IsStable: model.Status is null || string.Equals(model.Status, "stable", StringComparison.OrdinalIgnoreCase),
                    IsFree: false,
                    SupportsTools: model.SupportsToolCalls,
                    ContextWindow: model.ContextWindow))
                .OrderByDescending(static model => model.IsStable)
                .ThenBy(static model => model.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        return Task.FromResult(models);
    }

    private IEnumerable<HPD.Agent.Hosting.Data.ProviderDescriptorDto> ChatProviders()
        => composition.ListProviders()
            .Where(static provider => provider.Families.Contains("Chat", StringComparer.OrdinalIgnoreCase));
}
