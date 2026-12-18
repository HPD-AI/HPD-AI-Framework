using HPD.Agent.Providers;
using HPD.Agent.Providers.Nebius;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithNebius(
        this AgentConfig config,
        string model = NebiusProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for Nebius Token Factory provider.", nameof(model));
        }

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "nebius",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "nebius:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Nebius with a literal runtime-only API key.</summary>
    public static AgentConfig WithNebius(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithNebius(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
