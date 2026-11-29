using HPD.Agent.Providers;
using HPD.Agent.Providers.Cerebras;
using System;

namespace HPD.Agent;

public static class CerebrasAgentBuilderExtensions
{
    public static AgentBuilder WithCerebras(
        this AgentBuilder builder,
        string model = CerebrasProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithCerebras(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new CerebrasProvider());
        return builder;
    }

    /// <summary>Configures Cerebras with a literal runtime-only API key.</summary>
    public static AgentBuilder WithCerebras(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        builder.WithCerebras(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
