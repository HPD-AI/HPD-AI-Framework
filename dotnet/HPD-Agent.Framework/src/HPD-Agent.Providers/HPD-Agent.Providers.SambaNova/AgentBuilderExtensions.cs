using HPD.Agent.Providers;
using HPD.Agent.Providers.SambaNova;
using System;

namespace HPD.Agent;

public static class SambaNovaAgentBuilderExtensions
{
    public static AgentBuilder WithSambaNova(
        this AgentBuilder builder,
        string model = SambaNovaProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithSambaNova(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new SambaNovaProvider());
        return builder;
    }
    /// <summary>Configures SambaNova with a literal runtime-only API key.</summary>
    public static AgentBuilder WithSambaNova(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithSambaNova(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
