using HPD.Agent.Providers;
using HPD.Agent.Providers.Hyperbolic;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithHyperbolic(
        this AgentConfig config,
        string model = HyperbolicProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for Hyperbolic provider.", nameof(model));
        }

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "hyperbolic",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "hyperbolic:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Hyperbolic with a literal runtime-only API key.</summary>
    public static AgentConfig WithHyperbolic(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithHyperbolic(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
