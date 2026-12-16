using System.Collections.Immutable;
using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>Permission settings that belong to one agent definition.</summary>
public sealed record AgentPermissionsConfig
{
    private ImmutableArray<PermissionOverride> _overrides = [];

    /// <summary>
    /// Gets per-function permission decisions that replace the functions' declared requirement for
    /// this agent. The permission middleware reads them from the calling agent's definition; a run's
    /// <see cref="AgentSecuritySettings.PermissionOverrides"/> take precedence.
    /// </summary>
    public ImmutableArray<PermissionOverride> Overrides
    {
        get => _overrides;
        init => _overrides = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Returns permission settings with the decision for one selector set, replacing an existing decision for the
    /// same selector.
    /// </summary>
    /// <param name="selector">The function, action, or authority the decision applies to.</param>
    /// <param name="requiresPermission">Whether calls matching the selector require permission.</param>
    public AgentPermissionsConfig With(PermissionOverrideSelector selector, bool requiresPermission)
    {
        ArgumentNullException.ThrowIfNull(selector);
        selector.Validate();
        return new() { Overrides = Without(selector).Overrides.Add(new PermissionOverride(selector, requiresPermission)) };
    }

    /// <summary>Returns permission settings without the decision for one selector, restoring the declared requirement.</summary>
    /// <param name="selector">The selector whose decision is removed.</param>
    public AgentPermissionsConfig Without(PermissionOverrideSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new() { Overrides = [.. _overrides.Where(value => value.Selector != selector)] };
    }
}
