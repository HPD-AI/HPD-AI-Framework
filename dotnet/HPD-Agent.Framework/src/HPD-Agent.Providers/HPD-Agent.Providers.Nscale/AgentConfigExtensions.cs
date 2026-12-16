using HPD.Agent.Providers;
using HPD.Agent.Providers.Nscale;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithNscale(
        this AgentConfig config,
        string model = NscaleProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for Nscale provider.", nameof(model));
        }

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "nscale",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "nscale:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Nscale with a literal runtime-only API key.</summary>
    public static AgentConfig WithNscale(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithNscale(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
