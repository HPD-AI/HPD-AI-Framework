using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use OpenAI as the chat provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenAI(
        this AgentConfig config,
        string model,
        ProviderAuthentication? authentication,
        Action<OpenAIProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for OpenAI provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "openai",
                Backend = "platform",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" }
            },
            ModelName = model
        };

        var providerConfig = new OpenAIProviderConfig();
        configure?.Invoke(providerConfig);
        chatConfig = chatConfig with { ProviderConfig = providerConfig };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures OpenAI using its canonical <c>openai:ApiKey</c> secret reference.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The OpenAI model identifier.</param>
    /// <param name="configure">Optional provider configuration.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenAI(
        this AgentConfig config,
        string model,
        Action<OpenAIProviderConfig>? configure = null) =>
        config.WithOpenAI(model, authentication: null, configure);

    /// <summary>
    /// Selects the ChatGPT/Codex OAuth backend using a host-owned account reference.
    /// </summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The Codex model identifier.</param>
    /// <param name="accountId">The host-defined durable account label.</param>
    /// <param name="storeKey">The protected authorization-store registration key, or the explicit default.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// This method only authors the portable account selection. It never opens a browser or
    /// embeds credentials. Account connection is performed through the host account-management
    /// API. The backend fails closed until a reviewed OpenAI OAuth protocol profile is installed.
    /// </remarks>
    public static AgentConfig WithOpenAICodex(
        this AgentConfig config,
        string model,
        string accountId,
        string? storeKey = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        config = config.WithChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "openai",
                Backend = "codex",
                Authentication = new OAuthProviderAuthentication
                {
                    AccountId = accountId,
                    StoreKey = storeKey
                }
            },
            ModelName = model
        });
        return config;
    }


    /// <summary>
    /// Configures the agent to use traditional Azure OpenAI endpoints.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAzureOpenAI(
        this AgentConfig config,
        string endpoint,
        string model,
        ProviderAuthentication? authentication,
        Action<AzureOpenAIProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("Endpoint is required for Azure OpenAI provider.", nameof(endpoint));

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Azure OpenAI provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "azure-openai",
                Backend = "azure",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "azure-openai:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        var providerConfig = new AzureOpenAIProviderConfig();
        configure?.Invoke(providerConfig);
        chatConfig = chatConfig with { ProviderConfig = providerConfig };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures Azure OpenAI using its canonical API-key secret reference.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="endpoint">The Azure OpenAI endpoint.</param>
    /// <param name="model">The deployment or model identifier.</param>
    /// <param name="configure">Optional provider configuration.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAzureOpenAI(
        this AgentConfig config,
        string endpoint,
        string model,
        Action<AzureOpenAIProviderConfig>? configure = null) =>
        config.WithAzureOpenAI(endpoint, model, authentication: null, configure);

    /// <summary>Configures OpenAI with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="model">The OpenAI model identifier.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <param name="configure">Optional provider configuration.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>The literal is represented only by a non-serializable runtime registration.</remarks>
    public static AgentConfig WithOpenAI(
        this AgentConfig config,
        string model,
        ReadOnlySpan<char> apiKey,
        Action<OpenAIProviderConfig>? configure = null) =>
        config.WithOpenAI(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);

    /// <summary>Configures Azure OpenAI with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="endpoint">The Azure OpenAI endpoint.</param>
    /// <param name="model">The deployment or model identifier.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <param name="configure">Optional provider configuration.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithAzureOpenAI(
        this AgentConfig config,
        string endpoint,
        string model,
        ReadOnlySpan<char> apiKey,
        Action<AzureOpenAIProviderConfig>? configure = null) =>
        config.WithAzureOpenAI(endpoint, model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);
}
