using System;
using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.DashScope;

/// <summary>
/// Extension methods for AgentBuilder to configure DashScope as the AI provider.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use DashScope as the chat provider.
    /// </summary>
    public static AgentBuilder WithDashScope(
        this AgentBuilder builder,
        string model = "qwen-plus",
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        Action<DashScopeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithDashScope(model, authentication, endpoint, configure);
        builder.ProviderRegistry.Register(new DashScopeProvider());
        return builder;
    }
    /// <summary>Configures DashScope chat with a literal runtime-only API key.</summary>
    public static AgentBuilder WithDashScope(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, Action<DashScopeProviderConfig>? configure = null) => builder.WithDashScope(model, builder.RegisterExplicitApiKey(apiKey), endpoint, configure);

    /// <summary>
    /// Configures the agent to use DashScope as the embedding provider.
    /// </summary>
    public static AgentBuilder WithDashScopeEmbeddings(
        this AgentBuilder builder,
        string model = "text-embedding-v4",
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        int? dimensions = null,
        Action<DashScopeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithDashScopeEmbeddings(model, authentication, endpoint, dimensions, configure);
        builder.ProviderRegistry.Register(new DashScopeProvider());
        return builder;
    }
    /// <summary>Configures DashScope embeddings with a literal runtime-only API key.</summary>
    public static AgentBuilder WithDashScopeEmbeddings(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, int? dimensions = null, Action<DashScopeProviderConfig>? configure = null) => builder.WithDashScopeEmbeddings(model, builder.RegisterExplicitApiKey(apiKey), endpoint, dimensions, configure);

    /// <summary>
    /// Adds DashScope-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithDashScopeChatRequestOptions(
        this AgentBuilder builder,
        DashScopeChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithDashScopeChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds DashScope-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithDashScopeChatRequestOptions(
        this AgentBuilder builder,
        Action<DashScopeChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithDashScopeChatRequestOptions(configure);
        return builder;
    }
}
