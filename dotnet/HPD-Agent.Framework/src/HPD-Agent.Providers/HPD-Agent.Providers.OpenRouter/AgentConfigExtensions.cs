using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OpenRouter;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Configures OpenRouter chat with a canonical authentication selection.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The OpenRouter model identifier.</param>
    /// <param name="authentication">The authentication selection, or the canonical secret reference when omitted.</param>
    /// <param name="endpoint">An optional OpenRouter-compatible endpoint.</param>
    /// <param name="configure">Optional OpenRouter client configuration.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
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
        config = config.WithChatClientConfig(new ChatClientConfig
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
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenRouter(
        this AgentConfig config,
        string model,
        ReadOnlySpan<char> apiKey,
        string? endpoint = null,
        Action<OpenRouterProviderConfig>? configure = null) =>
        config.WithOpenRouter(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint, configure);
}
