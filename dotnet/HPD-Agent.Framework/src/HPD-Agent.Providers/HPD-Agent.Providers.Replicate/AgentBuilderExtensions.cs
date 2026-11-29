using System;
using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Replicate;

/// <summary>
/// Extension methods for AgentBuilder to configure Replicate.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use Replicate as the image generation provider.
    /// </summary>
    public static AgentBuilder WithReplicateImageGeneration(
        this AgentBuilder builder,
        string model = ReplicateProvider.DefaultModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        string? mediaType = null,
        Action<ReplicateProviderConfig>? configureClient = null,
        Action<ReplicateImageOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithReplicateImageGeneration(model, authentication, endpoint, mediaType, configureClient, configureOptions);
        builder.ProviderRegistry.Register(new ReplicateProvider());
        return builder;
    }

    /// <summary>Configures Replicate image generation with a literal runtime-only API key.</summary>
    public static AgentBuilder WithReplicateImageGeneration(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, string? mediaType = null, Action<ReplicateProviderConfig>? configureClient = null, Action<ReplicateImageOptions>? configureOptions = null) =>
        builder.WithReplicateImageGeneration(model, builder.RegisterExplicitApiKey(apiKey), endpoint, mediaType, configureClient, configureOptions);
}
