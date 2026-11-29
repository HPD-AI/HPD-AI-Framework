using HPD.Agent.Providers;
using HPD.Agent.Providers.Nscale;
using System;

namespace HPD.Agent;

public static class NscaleAgentBuilderExtensions
{
    public static AgentBuilder WithNscale(
        this AgentBuilder builder,
        string model = NscaleProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithNscale(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new NscaleProvider());
        return builder;
    }
    /// <summary>Configures Nscale with a literal runtime-only API key.</summary>
    public static AgentBuilder WithNscale(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithNscale(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
