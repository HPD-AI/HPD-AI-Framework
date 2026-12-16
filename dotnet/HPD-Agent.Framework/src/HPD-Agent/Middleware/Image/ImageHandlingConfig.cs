// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;

namespace HPD.Agent.Middleware.Image;

/// <summary>How an agent processes images in user input (<see cref="AgentConfig.ImageHandling"/>).</summary>
/// <remarks>
/// When the agent is built, its <see cref="ImageMiddleware"/> is derived from this configuration. Without it, images
/// pass through to the model unchanged.
/// </remarks>
public sealed record ImageHandlingConfig
{
    /// <summary>Gets or sets the image processing options, including the named processing strategy.</summary>
    public ImageMiddlewareOptions Options { get; init; } = new();

    /// <summary>
    /// Gets or sets a code-supplied image strategy, used instead of the strategy named by
    /// <see cref="ImageMiddlewareOptions.ProcessingStrategy"/>.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public IImageStrategy? Strategy { get; init; }

    /// <summary>Creates the strategy this configuration selects.</summary>
    /// <exception cref="ArgumentException">The named strategy is not supported.</exception>
    internal IImageStrategy CreateStrategy() => Strategy ?? CreateNamedStrategy(Options);

    internal static IImageStrategy CreateNamedStrategy(ImageMiddlewareOptions options) => options.ProcessingStrategy switch
    {
        ImageProcessingStrategy.PassThrough => new PassThroughImageStrategy(),
        _ => throw new ArgumentException(
            $"Unsupported image processing strategy: {options.ProcessingStrategy}. " +
            $"Use {ImageProcessingStrategy.PassThrough} or supply a custom IImageStrategy.",
            nameof(options))
    };
}
