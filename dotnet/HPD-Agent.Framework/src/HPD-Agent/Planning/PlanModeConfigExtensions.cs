// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent.Planning;

/// <summary>Methods that write an agent definition's plan mode (<see cref="AgentConfig.PlanMode"/>).</summary>
public static class PlanModeConfigExtensions
{
    /// <summary>
    /// Enables plan mode. When the agent is built, its plan harness and plan middleware are derived from the definition.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Optional updates to the plan mode configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithPlanMode(this AgentConfig config, Action<PlanModeConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var planMode = config.PlanMode ?? new PlanModeConfig();
        planMode.Enabled = true;
        configure?.Invoke(planMode);
        config.PlanMode = planMode;
        return config;
    }
}
