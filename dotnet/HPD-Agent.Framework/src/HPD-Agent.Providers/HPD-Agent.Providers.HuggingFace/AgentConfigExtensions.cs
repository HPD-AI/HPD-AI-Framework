using System;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.HuggingFace;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use HuggingFace Serverless Inference API as the AI provider.
    /// </summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The model repository ID (e.g., "meta-llama/Meta-Llama-3-8B-Instruct", "mistralai/Mistral-7B-Instruct-v0.2")</param>
    /// <param name="endpoint">Optional Hugging Face-compatible endpoint override.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>The canonical <c>huggingface:ApiKey</c> secret reference is resolved at acquisition time.</remarks>
    /// <example>
    /// <code>
    /// var assistant = new AgentConfig()
    ///     .WithHuggingFace(model: "meta-llama/Meta-Llama-3-8B-Instruct");
    ///
    /// var configured = new AgentConfig()
    ///     .WithHuggingFace(model: "mistralai/Mistral-7B-Instruct-v0.2")
    ///     .WithHuggingFaceChatRequestOptions(options => options.Logprobs = true);
    /// </code>
    /// </example>
    public static AgentConfig WithHuggingFace(
        this AgentConfig config,
        string model,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model repository ID is required for HuggingFace provider.", nameof(model));

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "huggingface",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "huggingface:ApiKey" }
            },
            ModelName = model,
            Endpoint = endpoint
        };

        config = config.WithChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Selects Hugging Face chat authenticated through the user's Hugging Face OAuth authorization.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The Hugging Face model identifier.</param>
    /// <param name="accountId">The host-defined durable account label.</param>
    /// <param name="storeKey">The protected authorization-store registration key, or the explicit default.</param>
    /// <param name="endpoint">An optional inference endpoint.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The OAuth strategy that performs the authorization is a runtime-wide registration
    /// (<c>AddProviderAuthenticationStrategy</c>); the builder's <c>WithHuggingFaceOAuth</c> registers it.
    /// </remarks>
    public static AgentConfig WithHuggingFaceOAuth(
        this AgentConfig config,
        string model,
        string accountId,
        string? storeKey = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        config = config.WithChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "huggingface",
                Backend = "platform",
                Authentication = new OAuthProviderAuthentication
                {
                    AccountId = accountId,
                    StoreKey = storeKey,
                    Scopes = ["inference-api"]
                }
            },
            ModelName = model,
            Endpoint = endpoint
        });
        return config;
    }

    /// <summary>
    /// Adds Hugging Face-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithHuggingFaceChatRequestOptions(
        this AgentConfig config,
        HuggingFaceChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        config = config.WithChatClientConfig(chat => options.ApplyTo(chat));

        return config;
    }

    /// <summary>
    /// Adds Hugging Face-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithHuggingFaceChatRequestOptions(
        this AgentConfig config,
        Action<HuggingFaceChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new HuggingFaceChatRequestOptions();
        configure(options);
        return config.WithHuggingFaceChatRequestOptions(options);
    }

    /// <summary>Configures Hugging Face with a literal runtime-only API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="model">The model repository identifier.</param>
    /// <param name="apiKey">The API key copied immediately into the definition as a process-local credential.</param>
    /// <param name="endpoint">An optional inference endpoint override.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithHuggingFace(
        this AgentConfig config,
        string model,
        ReadOnlySpan<char> apiKey,
        string? endpoint = null) =>
        config.WithHuggingFace(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
