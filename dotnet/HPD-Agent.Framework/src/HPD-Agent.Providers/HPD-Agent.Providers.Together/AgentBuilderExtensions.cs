using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Together;

/// <summary>
/// Extension methods for AgentBuilder to configure Together AI.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Together AI as the chat provider.
    /// </summary>
    public static AgentBuilder WithTogether(
        this AgentBuilder builder,
        string model = "meta-llama/Llama-3.3-70B-Instruct-Turbo",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithTogether(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new TogetherProvider());
        return builder;
    }
    /// <summary>Configures Together chat with a literal runtime-only API key.</summary>
    public static AgentBuilder WithTogether(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithTogether(model, builder.RegisterExplicitApiKey(apiKey), endpoint);

    /// <summary>
    /// Adds Together-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithTogetherChatRequestOptions(
        this AgentBuilder builder,
        TogetherChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithTogetherChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds Together-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithTogetherChatRequestOptions(
        this AgentBuilder builder,
        Action<TogetherChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithTogetherChatRequestOptions(configure);
        return builder;
    }

    /// <summary>
    /// Configures the agent to use Together AI as the embedding provider.
    /// </summary>
    public static AgentBuilder WithTogetherEmbeddings(
        this AgentBuilder builder,
        string model = "BAAI/bge-base-en-v1.5",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithTogetherEmbeddings(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new TogetherProvider());
        return builder;
    }
    /// <summary>Configures Together embeddings with a literal runtime-only API key.</summary>
    public static AgentBuilder WithTogetherEmbeddings(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithTogetherEmbeddings(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
