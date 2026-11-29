using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Cohere;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Cohere as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithCohere(
        this AgentConfig config,
        string model = "command-r-plus",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Cohere provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "cohere",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "cohere:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Cohere-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithCohereChatRequestOptions(
        this AgentConfig config,
        CohereChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        var chatConfig = config.EnsureChatClientConfig();
        options.ApplyTo(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Cohere-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithCohereChatRequestOptions(
        this AgentConfig config,
        Action<CohereChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new CohereChatRequestOptions();
        configure(options);
        return config.WithCohereChatRequestOptions(options);
    }

    /// <summary>
    /// Configures the agent to use Cohere as the embedding provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithCohereEmbeddings(
        this AgentConfig config,
        string model = "embed-english-v3.0",
        ProviderAuthentication? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Cohere embeddings.", nameof(model));

        var embeddingConfig = new EmbeddingsClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "cohere",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "cohere:ApiKey" }
            },
            ModelName = model
        };

        config.SetClientConfig(ProviderClientFamily.Embeddings, embeddingConfig);
        return config;
    }

    /// <summary>Configures Cohere chat with a literal runtime-only API key.</summary>
    public static AgentConfig WithCohere(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        config.WithCohere(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);

    /// <summary>Configures Cohere embeddings with a literal runtime-only API key.</summary>
    public static AgentConfig WithCohereEmbeddings(this AgentConfig config, string model, ReadOnlySpan<char> apiKey) =>
        config.WithCohereEmbeddings(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey));
}
