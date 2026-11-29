using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Together;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Together AI as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithTogether(
        this AgentConfig config,
        string model = "meta-llama/Llama-3.3-70B-Instruct-Turbo",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Together AI provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "together",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "together:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Together-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithTogetherChatRequestOptions(
        this AgentConfig config,
        TogetherChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        var chatConfig = config.EnsureChatClientConfig();
        options.ApplyTo(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Together-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithTogetherChatRequestOptions(
        this AgentConfig config,
        Action<TogetherChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new TogetherChatRequestOptions();
        configure(options);
        return config.WithTogetherChatRequestOptions(options);
    }

    /// <summary>
    /// Configures the agent to use Together AI as the embedding provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithTogetherEmbeddings(
        this AgentConfig config,
        string model = "BAAI/bge-base-en-v1.5",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Together AI embeddings.", nameof(model));

        var embeddingConfig = new EmbeddingsClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "together",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "together:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetClientConfig(ProviderClientFamily.Embeddings, embeddingConfig);
        return config;
    }

    /// <summary>Configures Together chat with a literal runtime-only API key.</summary>
    public static AgentConfig WithTogether(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithTogether(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);

    /// <summary>Configures Together embeddings with a literal runtime-only API key.</summary>
    public static AgentConfig WithTogetherEmbeddings(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithTogetherEmbeddings(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
