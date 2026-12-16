// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent.Middleware.Image;

/// <summary>Methods that write how an agent processes images (<see cref="AgentConfig.ImageHandling"/>).</summary>
/// <remarks>When the agent is built, its image middleware is derived from the definition.</remarks>
public static class AgentConfigImageExtensions
{
    /// <summary>Processes images with the default options (pass-through).</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithImageHandling(this AgentConfig config)
        => config.WithImageHandling(new ImageMiddlewareOptions());

    /// <summary>Processes images with the strategy named by <paramref name="options"/>.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="options">The image processing options.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="ArgumentException">The named strategy is not supported.</exception>
    public static AgentConfig WithImageHandling(this AgentConfig config, ImageMiddlewareOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        _ = ImageHandlingConfig.CreateNamedStrategy(options);
        config = config with { ImageHandling = new ImageHandlingConfig { Options = options } };
        return config;
    }

    /// <summary>Processes images with a code-supplied strategy.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="strategy">The image strategy. It is a process-local part of the definition.</param>
    /// <param name="options">Optional image processing options.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithImageHandling(this AgentConfig config, IImageStrategy strategy, ImageMiddlewareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(strategy);
        config = config with { ImageHandling = new ImageHandlingConfig
        {
            Options = options ?? new ImageMiddlewareOptions(),
            Strategy = strategy
        } };
        return config;
    }
}
