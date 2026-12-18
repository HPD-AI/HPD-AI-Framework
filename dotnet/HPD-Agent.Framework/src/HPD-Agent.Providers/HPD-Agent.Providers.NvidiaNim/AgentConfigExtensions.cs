using HPD.Agent.Providers;
using HPD.Agent.Providers.NvidiaNim;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithNvidiaNim(
        this AgentConfig config,
        string model = NvidiaNimProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for NVIDIA NIM provider.", nameof(model));
        }

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "nvidia-nim",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "nvidia-nim:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }

    /// <summary>Configures NVIDIA NIM with a literal runtime-only API key.</summary>
    public static AgentConfig WithNvidiaNim(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => config.WithNvidiaNim(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
