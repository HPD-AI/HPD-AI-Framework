using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Fireworks;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Fireworks AI for chat.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithFireworks(
        this AgentConfig config,
        string model = "accounts/fireworks/models/llama-v3p1-8b-instruct",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Fireworks AI provider.", nameof(model));

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "fireworks",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "fireworks:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Fireworks with a literal runtime-only API key.</summary>
    public static AgentConfig WithFireworks(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        config.WithFireworks(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
