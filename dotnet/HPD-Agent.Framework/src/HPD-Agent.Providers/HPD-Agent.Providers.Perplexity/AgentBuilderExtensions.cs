using HPD.Agent.Providers;
using HPD.Agent.Providers.Perplexity;
using System;

namespace HPD.Agent;

public static class PerplexityAgentBuilderExtensions
{
    public static AgentBuilder WithPerplexity(
        this AgentBuilder builder,
        string model = PerplexityProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithPerplexity(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new PerplexityProvider());
        return builder;
    }
    /// <summary>Configures Perplexity with a literal runtime-only API key.</summary>
    public static AgentBuilder WithPerplexity(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithPerplexity(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
