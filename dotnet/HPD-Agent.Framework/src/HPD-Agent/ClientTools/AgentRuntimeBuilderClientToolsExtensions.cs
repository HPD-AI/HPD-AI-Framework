// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent.ClientTools;

/// <summary>Configures client tools for every agent of a runtime.</summary>
/// <remarks>Client tool providers are runtime-wide: one shared <see cref="ClientToolMiddleware"/> serves every agent.</remarks>
public static class AgentRuntimeBuilderClientToolsExtensions
{
    /// <summary>Adds client tool support with the default configuration.</summary>
    /// <param name="builder">The runtime builder.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithClientTools(this AgentRuntimeBuilder builder) =>
        builder.WithClientTools(new ClientToolConfig());

    /// <summary>Adds client tool support with a configuration.</summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="config">Client tool configuration.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithClientTools(this AgentRuntimeBuilder builder, ClientToolConfig config)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);
        return builder.WithMiddleware(new ClientToolMiddleware(config));
    }

    /// <summary>Adds client tool support configured by <paramref name="configure"/>.</summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="configure">Sets the client tool configuration.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithClientTools(
        this AgentRuntimeBuilder builder,
        Action<ClientToolConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var config = new ClientToolConfig();
        configure(config);
        return builder.WithClientTools(config);
    }
}
