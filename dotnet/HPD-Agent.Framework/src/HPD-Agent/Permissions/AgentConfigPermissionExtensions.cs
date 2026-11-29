using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>Methods that write an agent definition's per-function permission decisions (<see cref="AgentConfig.Permissions"/>).</summary>
/// <remarks>
/// The decisions are definition data read by the permission middleware from the calling agent's definition, so they
/// apply to this agent only. A run's <see cref="AgentSecurityRunConfig.PermissionOverrides"/> take precedence.
/// </remarks>
public static class AgentConfigPermissionExtensions
{
    /// <summary>
    /// Requires permission for a function, overriding its <c>[RequiresPermission]</c> declaration. Useful for
    /// third-party harnesses without permission checks on sensitive functions.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The name of the function to require permission for.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig RequirePermissionFor(this AgentConfig config, string functionName)
    {
        ArgumentNullException.ThrowIfNull(config);
        (config.Permissions ??= new AgentPermissionsConfig())
            .Set(new PermissionOverrideSelector(functionName), requiresPermission: true);
        return config;
    }

    /// <summary>Removes the permission requirement for a function, overriding its <c>[RequiresPermission]</c> declaration.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The name of the function to disable permission for.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig DisablePermissionFor(this AgentConfig config, string functionName)
    {
        ArgumentNullException.ThrowIfNull(config);
        (config.Permissions ??= new AgentPermissionsConfig())
            .Set(new PermissionOverrideSelector(functionName), requiresPermission: false);
        return config;
    }

    /// <summary>Removes the permission decision for a function, restoring its declared requirement.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The name of the function whose decision is removed.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig ClearPermissionOverride(this AgentConfig config, string functionName)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Permissions?.Clear(new PermissionOverrideSelector(functionName));
        return config;
    }
}
