using HPD.Agent.Providers;
using HPD.Agent.Providers.Hyperbolic;
using System;

namespace HPD.Agent;

public static class HyperbolicAgentBuilderExtensions
{
    public static AgentBuilder WithHyperbolic(
        this AgentBuilder builder,
        string model = HyperbolicProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithHyperbolic(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new HyperbolicProvider());
        return builder;
    }
    /// <summary>Configures Hyperbolic with a literal runtime-only API key.</summary>
    public static AgentBuilder WithHyperbolic(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithHyperbolic(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
