using HPD.Agent;
using HPD.Agent.Providers;
using System;

namespace HPD.Agent.Providers.Mistral;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Mistral AI as the AI provider.
    /// </summary>
    /// <param name="agentConfig">The agent definition.</param>
    /// <param name="model">The model ID to use (e.g., "mistral-large-latest", "mistral-small-latest", "open-mixtral-8x7b")</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// <para>
    /// The Mistral provider targets net10.0 because the generated Mistral SDK package targets net10.0.
    /// </para>
    /// <para>
    /// API Key Resolution (in priority order):
    /// 1. Explicit apiKey parameter
    /// 2. Environment variable: MISTRAL_API_KEY
    /// 3. appsettings.json: "mistral:ApiKey" or "Mistral:ApiKey"
    /// </para>
    /// <para>
    /// Runtime chat behavior is configured through <see cref="AgentConfig.Clients"/>
    /// and per-run <see cref="AgentRunConfig.Clients"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// // Option 1: Simple configuration with API key
    /// var assistant = new AgentConfig()
    ///     .WithMistral(
    ///         model: "mistral-large-latest",
    ///         apiKey: "your-api-key");
    ///
    /// // Option 2: Auto-resolve API key from environment
    /// // Set MISTRAL_API_KEY environment variable first
    /// var autoConfigured = new AgentConfig()
    ///     .WithMistral(model: "mistral-large-latest");
    /// </code>
    /// </example>
    public static AgentConfig WithMistral(
        this AgentConfig agentConfig,
        string model,
        ProviderAuthentication? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(agentConfig);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Mistral provider.", nameof(model));

        // Build provider config
        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "mistral",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "mistral:ApiKey" }
            },
            ModelName = model
        };

        agentConfig = agentConfig.WithChatClientConfig(chatConfig);

        return agentConfig;
    }

    /// <summary>
    /// Applies Mistral-specific per-request defaults to the configured chat client.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMistralChatRequestOptions(
        this AgentConfig config,
        MistralChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        config = config.WithChatClientConfig(chat => options.ApplyTo(chat));
        return config;
    }

    /// <summary>
    /// Applies Mistral-specific per-request defaults to the configured chat client.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMistralChatRequestOptions(
        this AgentConfig config,
        Action<MistralChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new MistralChatRequestOptions();
        configure(options);
        return config.WithMistralChatRequestOptions(options);
    }

    /// <summary>Configures Mistral with a literal runtime-only API key.</summary>
    public static AgentConfig WithMistral(this AgentConfig config, string model, ReadOnlySpan<char> apiKey) =>
        config.WithMistral(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey));
}
