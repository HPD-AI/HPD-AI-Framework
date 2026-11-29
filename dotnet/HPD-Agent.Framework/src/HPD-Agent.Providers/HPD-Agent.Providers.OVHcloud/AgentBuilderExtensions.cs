using HPD.Agent.Providers;
using HPD.Agent.Providers.OVHcloud;
using System;

namespace HPD.Agent;

public static class OVHcloudAgentBuilderExtensions
{
    public static AgentBuilder WithOVHcloud(
        this AgentBuilder builder,
        string model = OVHcloudProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOVHcloud(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new OVHcloudProvider());
        return builder;
    }
    /// <summary>Configures OVHcloud with a literal runtime-only API key.</summary>
    public static AgentBuilder WithOVHcloud(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithOVHcloud(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
