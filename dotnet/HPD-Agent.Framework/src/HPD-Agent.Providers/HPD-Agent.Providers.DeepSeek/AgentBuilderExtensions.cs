using HPD.Agent.Providers;
using HPD.Agent.Providers.DeepSeek;
using System;

namespace HPD.Agent;

public static class DeepSeekAgentBuilderExtensions
{
    public static AgentBuilder WithDeepSeek(
        this AgentBuilder builder,
        string model = DeepSeekProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithDeepSeek(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new DeepSeekProvider());
        return builder;
    }

    /// <summary>Configures DeepSeek with a literal runtime-only API key.</summary>
    public static AgentBuilder WithDeepSeek(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        builder.WithDeepSeek(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
