using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>Permission settings that belong to one agent definition.</summary>
public sealed class AgentPermissionsConfig
{
    private List<PermissionOverride> _overrides = [];

    /// <summary>
    /// Gets or sets per-function permission decisions that replace the functions' declared requirement for
    /// this agent. The permission middleware reads them from the calling agent's definition; a run's
    /// <see cref="AgentSecurityRunConfig.PermissionOverrides"/> take precedence.
    /// </summary>
    public List<PermissionOverride> Overrides
    {
        get => _overrides;
        set => _overrides = value ?? [];
    }

    /// <summary>Sets the decision for one selector, replacing an existing decision for the same selector.</summary>
    /// <param name="selector">The function, action, or authority the decision applies to.</param>
    /// <param name="requiresPermission">Whether calls matching the selector require permission.</param>
    public void Set(PermissionOverrideSelector selector, bool requiresPermission)
    {
        ArgumentNullException.ThrowIfNull(selector);
        selector.Validate();
        Clear(selector);
        _overrides.Add(new PermissionOverride(selector, requiresPermission));
    }

    /// <summary>Removes the decision for one selector, restoring the declared requirement.</summary>
    /// <param name="selector">The selector whose decision is removed.</param>
    public void Clear(PermissionOverrideSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        _overrides.RemoveAll(value => value.Selector == selector);
    }
}
