using HPD.Agent.Providers;
using HPD.Agent.Providers.Perplexity;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithPerplexity(
        this AgentConfig config,
        string model = PerplexityProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for Perplexity provider.", nameof(model));
        }

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "perplexity",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "perplexity:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Perplexity with a literal runtime-only API key.</summary>
    public static AgentConfig WithPerplexity(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithPerplexity(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
