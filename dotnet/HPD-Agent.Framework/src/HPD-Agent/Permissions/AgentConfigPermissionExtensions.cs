using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>Methods that write an agent definition's per-function permission decisions (<see cref="AgentConfig.Security"/>).</summary>
/// <remarks>
/// The decisions are definition data read by the permission middleware from the calling agent's definition, so they
/// apply to this agent only. A run's <see cref="AgentSecuritySettings.PermissionOverrides"/> must keep them and can add to them.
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
        config.Security = config.Security.WithPermission(new PermissionOverrideSelector(functionName), requiresPermission: true);
        return config;
    }

    /// <summary>Removes the permission requirement for a function, overriding its <c>[RequiresPermission]</c> declaration.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The name of the function to disable permission for.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig DisablePermissionFor(this AgentConfig config, string functionName)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Security = config.Security.WithPermission(new PermissionOverrideSelector(functionName), requiresPermission: false);
        return config;
    }

    /// <summary>
    /// Lets a policy of yours decide in place of the one that was declared, for what a function asks before it runs (<c>"function/WriteFile"</c>, or its own authority) and for what it asks
    /// while it runs (<c>"browser/sending"</c>, as named by <see cref="AsksPermissionAttribute"/>).
    /// </summary>
    /// <typeparam name="TPolicy">The policy. It has <see cref="PermissionPolicyDefinitionAttribute"/>, by which it is found.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="authority">What the policy decides about.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig UsePermissionPolicy<TPolicy>(this AgentConfig config, string authority) where TPolicy : class, IPermissionPolicy
    {
        ArgumentNullException.ThrowIfNull(config);
        var id = Attribute.GetCustomAttribute(typeof(TPolicy), typeof(PermissionPolicyDefinitionAttribute)) is PermissionPolicyDefinitionAttribute definition ? definition.Id
            : throw new InvalidOperationException($"'{typeof(TPolicy).Name}' needs [PermissionPolicyDefinition(\"its.stable.id\")].");
        var selector = new PermissionOverrideSelector(Authority: authority);
        config.Security = config.Security.WithPermission(selector, requiresPermission: true, id);
        return config;
    }

    /// <summary>Removes the permission decision for a function, restoring its declared requirement.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The name of the function whose decision is removed.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig ClearPermissionOverride(this AgentConfig config, string functionName)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Security = config.Security.WithoutPermission(new PermissionOverrideSelector(functionName));
        return config;
    }
}
