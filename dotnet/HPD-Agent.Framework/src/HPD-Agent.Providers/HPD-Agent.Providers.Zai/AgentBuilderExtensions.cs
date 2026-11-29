using HPD.Agent.Providers;
using HPD.Agent.Providers.Zai;
using System;

namespace HPD.Agent;

public static class ZaiAgentBuilderExtensions
{
    public static AgentBuilder WithZai(
        this AgentBuilder builder,
        string model = ZaiProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithZai(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new ZaiProvider());
        return builder;
    }
    /// <summary>Configures Z.ai with a literal runtime-only API key.</summary>
    public static AgentBuilder WithZai(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithZai(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
