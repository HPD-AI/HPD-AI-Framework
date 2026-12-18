using HPD.Agent.Providers;
using HPD.Agent.Providers.LMStudio;
using System;

namespace HPD.Agent;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    public static AgentConfig WithLMStudio(
        this AgentConfig config,
        string model = LMStudioProvider.DefaultChatModel,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model is required for LM Studio provider.", nameof(model));
        }

        var chatConfig = new ChatClientSettings
        {
            Provider = new ProviderReference
            {
                Key = "lmstudio",
                Authentication = new AnonymousProviderAuthentication()
            },
            Endpoint = endpoint,
            ModelName = model
        };

        config.SetChatClientConfig(chatConfig);

        return config;
    }


}
