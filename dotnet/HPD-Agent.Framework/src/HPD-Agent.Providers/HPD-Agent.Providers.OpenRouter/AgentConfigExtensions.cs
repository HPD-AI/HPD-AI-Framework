using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OpenRouter;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Configures OpenRouter chat with a canonical authentication selection.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The OpenRouter model identifier.</param>
    /// <param name="authentication">The authentication selection, or the canonical secret reference when omitted.</param>
    /// <param name="endpoint">An optional OpenRouter-compatible endpoint.</param>
    /// <param name="configure">Optional OpenRouter client configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOpenRouter(
        this AgentConfig config,
        string model,
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        Action<OpenRouterProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        var providerConfig = new OpenRouterProviderConfig();
        configure?.Invoke(providerConfig);
        config.SetChatClientConfig(new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "openrouter",
                Backend = "platform",
                Authentication = authentication ?? new ApiKeyProviderAuthentication
                {
                    SecretKey = "openrouter:ApiKey"
                }
            },
            Endpoint = endpoint,
            ModelName = model,
            ProviderConfig = providerConfig
        });
        return config;
    }

    /// <summary>Configures OpenRouter with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="model">The OpenRouter model identifier.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <param name="endpoint">An optional OpenRouter-compatible endpoint.</param>
    /// <param name="configure">Optional OpenRouter client configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOpenRouter(
        this AgentConfig config,
        string model,
        ReadOnlySpan<char> apiKey,
        string? endpoint = null,
        Action<OpenRouterProviderConfig>? configure = null) =>
        config.WithOpenRouter(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint, configure);
}
