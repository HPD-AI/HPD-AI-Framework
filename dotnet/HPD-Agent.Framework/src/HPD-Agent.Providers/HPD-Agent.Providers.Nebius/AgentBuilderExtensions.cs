using HPD.Agent.Providers;
using HPD.Agent.Providers.Nebius;
using System;

namespace HPD.Agent;

public static class NebiusAgentBuilderExtensions
{
    public static AgentBuilder WithNebius(
        this AgentBuilder builder,
        string model = NebiusProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithNebius(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new NebiusProvider());
        return builder;
    }
    /// <summary>Configures Nebius with a literal runtime-only API key.</summary>
    public static AgentBuilder WithNebius(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithNebius(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
