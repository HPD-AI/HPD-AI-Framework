using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Groq;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Groq as the chat provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithGroq(
        this AgentConfig config,
        string model = "llama-3.3-70b-versatile",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Groq provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "groq",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "groq:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Groq with a literal runtime-only API key.</summary>
    public static AgentConfig WithGroq(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        config.WithGroq(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
