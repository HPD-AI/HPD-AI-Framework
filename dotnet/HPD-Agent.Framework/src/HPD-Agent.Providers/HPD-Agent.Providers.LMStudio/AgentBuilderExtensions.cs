using HPD.Agent.Providers;
using HPD.Agent.Providers.LMStudio;
using System;

namespace HPD.Agent;

public static class LMStudioAgentBuilderExtensions
{
    public static AgentBuilder WithLMStudio(
        this AgentBuilder builder,
        string model = LMStudioProvider.DefaultChatModel,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithLMStudio(model, endpoint);
        builder.ProviderRegistry.Register(new LMStudioProvider());
        return builder;
    }
}
