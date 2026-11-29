using HPD.Agent.Providers;
using HPD.Agent.Providers.SiliconFlow;
using System;

namespace HPD.Agent;

public static class SiliconFlowAgentBuilderExtensions
{
    public static AgentBuilder WithSiliconFlow(
        this AgentBuilder builder,
        string model = SiliconFlowProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithSiliconFlow(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new SiliconFlowProvider());
        return builder;
    }
    /// <summary>Configures SiliconFlow with a literal runtime-only API key.</summary>
    public static AgentBuilder WithSiliconFlow(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithSiliconFlow(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
