using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Ollama;

/// <summary>
/// Extension methods for AgentBuilder to configure Ollama.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Ollama as the chat provider.
    /// </summary>
    public static AgentBuilder WithOllama(
        this AgentBuilder builder,
        string model,
        string? endpoint = null,
        Action<OllamaProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOllama(model, endpoint, configure);
        builder.ProviderRegistry.Register(new OllamaProvider());
        return builder;
    }

    /// <summary>
    /// Adds Ollama-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithOllamaChatRequestOptions(
        this AgentBuilder builder,
        OllamaChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOllamaChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds Ollama-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithOllamaChatRequestOptions(
        this AgentBuilder builder,
        Action<OllamaChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOllamaChatRequestOptions(configure);
        return builder;
    }
}
