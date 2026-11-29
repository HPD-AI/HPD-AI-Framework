using HPD.Agent.Providers;
using HPD.Agent.Providers.Scaleway;
using System;

namespace HPD.Agent;

public static class ScalewayAgentBuilderExtensions
{
    public static AgentBuilder WithScaleway(
        this AgentBuilder builder,
        string model = ScalewayProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithScaleway(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new ScalewayProvider());
        return builder;
    }
    /// <summary>Configures Scaleway with a literal runtime-only API key.</summary>
    public static AgentBuilder WithScaleway(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithScaleway(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
