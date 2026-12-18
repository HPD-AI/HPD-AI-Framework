using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Google AI as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithGoogleAI(
        this AgentConfig config,
        string model = "gemini-2.0-flash",
        ProviderAuthentication? authentication = null,
        Action<GoogleAIProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Google AI provider.", nameof(model));

        var providerConfig = new GoogleAIProviderConfig();
        configure?.Invoke(providerConfig);

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "google-ai",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "google-ai:ApiKey" }
            },
            ModelName = model
        };
        chatConfig = chatConfig with { ProviderConfig = providerConfig };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Google AI with a literal runtime-only API key.</summary>
    public static AgentConfig WithGoogleAI(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, Action<GoogleAIProviderConfig>? configure = null) =>
        config.WithGoogleAI(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);
}
