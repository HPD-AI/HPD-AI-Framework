// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent.Planning;

/// <summary>Configures plan mode through the builder's agent configuration.</summary>
public static class PlanModeBuilderExtensions
{
    /// <summary>
    /// Enables plan mode for the agent by setting <see cref="AgentConfig.PlanMode"/>.
    /// Plans are persisted with the thread and restored on later runs.
    /// Plan mode adds plan-tracking tools and does not restrict the agent from executing work.
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="configure">Optional updates to the plan mode configuration.</param>
    /// <returns>The same builder.</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithPlanMode()
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithPlanMode(this AgentBuilder builder, Action<PlanModeConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var config = builder.Config.PlanMode ?? new PlanModeConfig();
        config.Enabled = true;
        configure?.Invoke(config);
        builder.Config.PlanMode = config;
        return builder;
    }
}
