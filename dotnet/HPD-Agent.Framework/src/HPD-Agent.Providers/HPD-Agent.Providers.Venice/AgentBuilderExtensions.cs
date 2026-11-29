using HPD.Agent.Providers;
using HPD.Agent.Providers.Venice;
using System;

namespace HPD.Agent;

public static class VeniceAgentBuilderExtensions
{
    public static AgentBuilder WithVenice(
        this AgentBuilder builder,
        string model = VeniceProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithVenice(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new VeniceProvider());
        return builder;
    }
    /// <summary>Configures Venice with a literal runtime-only API key.</summary>
    public static AgentBuilder WithVenice(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithVenice(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
