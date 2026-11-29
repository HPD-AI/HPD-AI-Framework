using HPD.Agent;

namespace HPD.Agent.Providers.Moonshot;

/// <summary>
/// Extension methods for AgentBuilder to configure Moonshot as the AI provider.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Moonshot/Kimi as the chat provider.
    /// </summary>
    public static AgentBuilder WithMoonshot(
        this AgentBuilder builder,
        string model = MoonshotProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMoonshot(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new MoonshotProvider());
        return builder;
    }
    /// <summary>Configures Moonshot with a literal runtime-only API key.</summary>
    public static AgentBuilder WithMoonshot(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithMoonshot(model, builder.RegisterExplicitApiKey(apiKey), endpoint);

    /// <summary>
    /// Adds Moonshot/Kimi-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithMoonshotChatRequestOptions(
        this AgentBuilder builder,
        MoonshotChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMoonshotChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds Moonshot/Kimi-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithMoonshotChatRequestOptions(
        this AgentBuilder builder,
        Action<MoonshotChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMoonshotChatRequestOptions(configure);
        return builder;
    }
}
