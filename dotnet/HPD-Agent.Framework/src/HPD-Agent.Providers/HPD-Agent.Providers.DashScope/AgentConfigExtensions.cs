using System;
using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.DashScope;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use DashScope as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithDashScope(
        this AgentConfig config,
        string model = "qwen-plus",
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        Action<DashScopeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for DashScope provider.", nameof(model));

        var providerConfig = new DashScopeProviderConfig();
        configure?.Invoke(providerConfig);
        ValidateProviderConfig(providerConfig, configure);

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "dashscope",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "dashscope:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);
        chatConfig = chatConfig with { ProviderConfig = providerConfig };

        return config;
    }

    /// <summary>
    /// Configures the agent to use DashScope as the embedding provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithDashScopeEmbeddings(
        this AgentConfig config,
        string model = "text-embedding-v4",
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        int? dimensions = null,
        Action<DashScopeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for DashScope embeddings.", nameof(model));

        if (dimensions is <= 0)
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Dimensions must be greater than zero.");

        var providerConfig = new DashScopeProviderConfig();
        configure?.Invoke(providerConfig);
        ValidateProviderConfig(providerConfig, configure);

        var embeddingConfig = new EmbeddingsClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "dashscope",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "dashscope:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model,
            Dimensions = dimensions
        };

        config.SetClientConfig(ProviderClientFamily.Embeddings, embeddingConfig);
        embeddingConfig = embeddingConfig with { ProviderConfig = providerConfig };

        return config;
    }

    /// <summary>
    /// Adds DashScope-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithDashScopeChatRequestOptions(
        this AgentConfig config,
        DashScopeChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        config.UpdateChatClientConfig(chat => options.ApplyTo(chat));

        return config;
    }

    /// <summary>
    /// Adds DashScope-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithDashScopeChatRequestOptions(
        this AgentConfig config,
        Action<DashScopeChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new DashScopeChatRequestOptions();
        configure(options);
        return config.WithDashScopeChatRequestOptions(options);
    }

    private static void ValidateProviderConfig(DashScopeProviderConfig config, Action<DashScopeProviderConfig>? configure)
    {
        var errors = new List<ProviderValidationIssue>();
        DashScopeProvider.ValidateProviderOptions(config, errors);

        if (errors.Count > 0)
            throw new ArgumentException(string.Join("; ", errors.Select(static issue => issue.Message)), nameof(configure));
    }

    /// <summary>Configures DashScope chat with a literal runtime-only API key.</summary>
    public static AgentConfig WithDashScope(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, Action<DashScopeProviderConfig>? configure = null) => config.WithDashScope(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint, configure);

    /// <summary>Configures DashScope embeddings with a literal runtime-only API key.</summary>
    public static AgentConfig WithDashScopeEmbeddings(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, int? dimensions = null, Action<DashScopeProviderConfig>? configure = null) => config.WithDashScopeEmbeddings(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint, dimensions, configure);
}
