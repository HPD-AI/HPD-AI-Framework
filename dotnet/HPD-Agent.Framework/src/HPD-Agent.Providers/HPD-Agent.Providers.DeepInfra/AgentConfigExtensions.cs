using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.DeepInfra;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use DeepInfra as the chat provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithDeepInfra(
        this AgentConfig config,
        string model = DeepInfraProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for DeepInfra provider.", nameof(model));

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "deepinfra",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "deepinfra:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures DeepInfra with a literal runtime-only API key.</summary>
    public static AgentConfig WithDeepInfra(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        config.WithDeepInfra(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
