using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Ollama;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Ollama as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOllama(
        this AgentConfig config,
        string model,
        string? endpoint = null,
        Action<OllamaProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model name is required for Ollama provider.", nameof(model));

        var providerConfig = new OllamaProviderConfig();
        configure?.Invoke(providerConfig);

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "ollama",
                Authentication = new AnonymousProviderAuthentication()
            },
            Endpoint = ResolveEndpoint(endpoint),
            ModelName = model
        };
        chatConfig.ProviderConfig = providerConfig;

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Ollama-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOllamaChatRequestOptions(
        this AgentConfig config,
        OllamaChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        var chatConfig = config.EnsureChatClientConfig();
        options.ApplyTo(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds Ollama-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOllamaChatRequestOptions(
        this AgentConfig config,
        Action<OllamaChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new OllamaChatRequestOptions();
        configure(options);
        return config.WithOllamaChatRequestOptions(options);
    }

    private static string ResolveEndpoint(string? explicitEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(explicitEndpoint))
            return explicitEndpoint;

        return System.Environment.GetEnvironmentVariable("OLLAMA_ENDPOINT")
            ?? System.Environment.GetEnvironmentVariable("OLLAMA_HOST")
            ?? "http://localhost:11434";
    }


}
