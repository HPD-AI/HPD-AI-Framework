using HPD.Agent;

namespace HPD.Agent.Providers.Moonshot;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Moonshot/Kimi as the chat provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMoonshot(
        this AgentConfig config,
        string model = MoonshotProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Moonshot provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "moonshot",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "moonshot:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Moonshot/Kimi-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMoonshotChatRequestOptions(
        this AgentConfig config,
        MoonshotChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        config = config.WithChatClientConfig(chat => options.ApplyTo(chat));

        return config;
    }

    /// <summary>
    /// Adds Moonshot/Kimi-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMoonshotChatRequestOptions(
        this AgentConfig config,
        Action<MoonshotChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new MoonshotChatRequestOptions();
        configure(options);
        return config.WithMoonshotChatRequestOptions(options);
    }

    /// <summary>Configures Moonshot with a literal runtime-only API key.</summary>
    public static AgentConfig WithMoonshot(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithMoonshot(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
