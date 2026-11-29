using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Cohere;

/// <summary>
/// Extension methods for AgentBuilder to configure Cohere as the AI provider.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Cohere as the chat provider.
    /// </summary>
    public static AgentBuilder WithCohere(
        this AgentBuilder builder,
        string model = "command-r-plus",
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithCohere(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new CohereProvider());
        return builder;
    }

    /// <summary>Configures Cohere chat with a literal runtime-only API key.</summary>
    public static AgentBuilder WithCohere(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        builder.WithCohere(model, builder.RegisterExplicitApiKey(apiKey), endpoint);

    /// <summary>
    /// Adds Cohere-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithCohereChatRequestOptions(
        this AgentBuilder builder,
        CohereChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithCohereChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds Cohere-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithCohereChatRequestOptions(
        this AgentBuilder builder,
        Action<CohereChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithCohereChatRequestOptions(configure);
        return builder;
    }

    /// <summary>
    /// Configures the agent to use Cohere as the embedding provider.
    /// </summary>
    public static AgentBuilder WithCohereEmbeddings(
        this AgentBuilder builder,
        string model = "embed-english-v3.0",
        ProviderAuthentication? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithCohereEmbeddings(model, authentication);
        builder.ProviderRegistry.Register(new CohereProvider());
        return builder;
    }

    /// <summary>Configures Cohere embeddings with a literal runtime-only API key.</summary>
    public static AgentBuilder WithCohereEmbeddings(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey) =>
        builder.WithCohereEmbeddings(model, builder.RegisterExplicitApiKey(apiKey));
}
