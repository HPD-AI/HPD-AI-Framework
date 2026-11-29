using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Extension methods for AgentBuilder to configure Google AI.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Google AI as the chat provider.
    /// </summary>
    public static AgentBuilder WithGoogleAI(
        this AgentBuilder builder,
        string model = "gemini-2.0-flash",
        ProviderAuthentication? authentication = null,
        Action<GoogleAIProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithGoogleAI(model, authentication, configure);
        builder.ProviderRegistry.Register(new GoogleAIProvider());
        return builder;
    }

    /// <summary>Configures Google AI with a literal runtime-only API key.</summary>
    public static AgentBuilder WithGoogleAI(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, Action<GoogleAIProviderConfig>? configure = null) =>
        builder.WithGoogleAI(model, builder.RegisterExplicitApiKey(apiKey), configure);
}
