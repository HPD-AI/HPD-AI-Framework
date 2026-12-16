using System;
using System.Collections.Generic;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Replicate;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use Replicate as the image generation provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithReplicateImageGeneration(
        this AgentConfig config,
        string model = ReplicateProvider.DefaultModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null,
        string? mediaType = null,
        Action<ReplicateProviderConfig>? configureClient = null,
        Action<ReplicateImageOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for Replicate image generation.", nameof(model));

        var providerConfig = new ReplicateProviderConfig();
        configureClient?.Invoke(providerConfig);
        var providerOptions = new ReplicateImageOptions();
        configureOptions?.Invoke(providerOptions);
        ValidateProviderOptions(providerOptions, configureOptions);

        var imageConfig = new ImageGenerationClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "replicate",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "replicate:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model,
            MediaType = mediaType,
            ProviderConfig = providerConfig,
            ProviderOptions = providerOptions
        };

        config = config.WithClientConfig(ProviderClientFamily.ImageGeneration, imageConfig);
        return config;
    }

    private static void ValidateProviderOptions(ReplicateImageOptions config, Action<ReplicateImageOptions>? configure)
    {
        var errors = new List<ProviderValidationIssue>();
        ReplicateProvider.ValidateProviderOptions(config, errors);

        if (errors.Count > 0)
            throw new ArgumentException(string.Join("; ", errors.Select(static issue => issue.Message)), nameof(configure));
    }

    /// <summary>Configures Replicate image generation with a literal runtime-only API key.</summary>
    public static AgentConfig WithReplicateImageGeneration(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null, string? mediaType = null, Action<ReplicateProviderConfig>? configureClient = null, Action<ReplicateImageOptions>? configureOptions = null) =>
        config.WithReplicateImageGeneration(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint, mediaType, configureClient, configureOptions);
}
