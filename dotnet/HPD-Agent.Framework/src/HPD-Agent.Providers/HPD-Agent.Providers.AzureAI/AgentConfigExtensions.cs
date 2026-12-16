using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.AzureAI;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Configures Azure AI chat with an atomic authentication selection.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="endpoint">The Azure AI Projects or Azure OpenAI endpoint.</param>
    /// <param name="model">The Azure deployment name.</param>
    /// <param name="authentication">The API-key secret reference or registered external identity.</param>
    /// <param name="configure">An optional Azure SDK configuration callback.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAzureAI(
        this AgentConfig config,
        string endpoint,
        string model,
        ProviderAuthentication authentication,
        Action<AzureAIProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("Endpoint is required for Azure AI.", nameof(endpoint));
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out _))
            throw new ArgumentException("Endpoint must be an absolute URI.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Azure AI.", nameof(model));
        ArgumentNullException.ThrowIfNull(authentication);

        var providerConfig = new AzureAIProviderConfig();
        configure?.Invoke(providerConfig);
        config = config.WithChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "azure-ai",
                Backend = "azure",
                Authentication = authentication
            },
            Endpoint = endpoint,
            ModelName = model,
            ProviderConfig = providerConfig
        });
        return config;
    }

    /// <summary>Configures Azure AI with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="endpoint">The Azure AI endpoint.</param>
    /// <param name="model">The Azure deployment name.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <param name="configure">An optional Azure SDK configuration callback.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAzureAI(
        this AgentConfig config,
        string endpoint,
        string model,
        ReadOnlySpan<char> apiKey,
        Action<AzureAIProviderConfig>? configure = null) =>
        config.WithAzureAI(endpoint, model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);
}
