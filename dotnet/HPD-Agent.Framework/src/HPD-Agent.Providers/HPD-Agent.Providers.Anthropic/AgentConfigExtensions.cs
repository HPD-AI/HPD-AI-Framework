using System;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Anthropic;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Anthropic (Claude) as the AI provider.
    /// </summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The model to use (e.g., "claude-sonnet-4-5-20250929")</param>
    /// <param name="authentication">Optional provider authentication. Defaults to the portable <c>anthropic:ApiKey</c> reference.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The generated provider manifest selects the portable <c>anthropic:ApiKey</c> secret reference.
    /// Hosts resolve that reference through their configured secret resolver chain.
    /// </remarks>
    /// <example>
    /// <code>
    /// // Resolve anthropic:ApiKey from ANTHROPIC_API_KEY or another host secret source.
    /// var assistant = new AgentConfig()
    ///     .WithAnthropic("claude-sonnet-4-5-20250929");
    ///
    /// // Configure Anthropic-specific request options as chat defaults.
    /// var configured = new AgentConfig()
    ///     .WithAnthropic("claude-sonnet-4-5-20250929")
    ///     .WithAnthropicChatRequestOptions(opts =>
    ///     {
    ///         opts.ServiceTier = AnthropicServiceTier.Auto;
    ///         opts.ThinkingBudgetTokens = 4096;
    ///         opts.CacheControl = new AnthropicCacheControlConfig
    ///         {
    ///             SystemMessages = AnthropicCacheTtl.OneHour,
    ///             LastUserMessage = AnthropicCacheTtl.FiveMinutes
    ///         };
    ///     });
    /// </code>
    /// </example>
    public static AgentConfig WithAnthropic(
        this AgentConfig config,
        string model,
        ProviderAuthentication? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Anthropic provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "anthropic",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "anthropic:ApiKey" }
            },
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Anthropic-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAnthropicChatRequestOptions(
        this AgentConfig config,
        AnthropicChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        config = config.WithChatClientConfig(chat => options.ApplyTo(chat));

        return config;
    }

    /// <summary>
    /// Adds Anthropic-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAnthropicChatRequestOptions(
        this AgentConfig config,
        Action<AnthropicChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AnthropicChatRequestOptions();
        configure(options);
        return config.WithAnthropicChatRequestOptions(options);
    }

    /// <summary>Configures Anthropic with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="model">The Anthropic model identifier.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAnthropic(
        this AgentConfig config,
        string model,
        ReadOnlySpan<char> apiKey) =>
        config.WithAnthropic(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey));
}
