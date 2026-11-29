using HPD.Agent.Providers;
using HPD.Agent.Providers.MiniMax;
using System;

namespace HPD.Agent;

public static class MiniMaxAgentBuilderExtensions
{
    public static AgentBuilder WithMiniMax(
        this AgentBuilder builder,
        string model = MiniMaxProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMiniMax(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new MiniMaxProvider());
        return builder;
    }
    /// <summary>Configures MiniMax with a literal runtime-only API key.</summary>
    public static AgentBuilder WithMiniMax(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithMiniMax(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
