using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>
/// Independent security controls. One type serves the agent definition (<see cref="AgentConfig.Security"/>), a run
/// (<see cref="AgentRunConfig.Security"/>) and sub-agent defaults. A member a run leaves unset inherits the layer beneath.
/// </summary>
/// <remarks>
/// <para>
/// <b>What a run may change, and how.</b> <see cref="Approval"/> is combined by replacement: a layer may tighten or restate it. Whether a run
/// that comes from outside the host may loosen it is decided where the run enters (the host's <see cref="IRunSecurityLooseningAuthorizer"/>),
/// not by layering. <see cref="Sandbox"/> escape and <see cref="PermissionOverrides"/> only narrow: a layer cannot turn a denial back into a
/// question, cannot drop a permission decision a lower layer set, and cannot waive a permission check a lower layer requires.
/// </para>
/// </remarks>
[AgentConfig(Section = "security")]
[JsonConverter(typeof(SettingsJsonConverter<AgentSecuritySettings>))]
public sealed partial record AgentSecuritySettings : ISettingsLayering<AgentSecuritySettings>
{
    /// <summary>Gets the protected-operation approval policy.</summary>
    [RunConfig(Combine.Replace)] public partial AgentApprovalPolicy Approval { get; init; } = AgentApprovalPolicy.ReviewProtectedActions;

    /// <summary>Gets how this agent or run treats the host sandbox boundary.</summary>
    public partial AgentSandboxSettings Sandbox { get; init; } = new();

    /// <summary>
    /// Gets the per-tool permission decisions that replace the functions' declared requirement. A run that sets them must keep every decision
    /// the layer beneath it set (<see cref="Combine.Narrow"/>), so it states the full list; it cannot drop one, and it cannot switch off a
    /// permission check the layer beneath requires (a decision with <c>requiresPermission: false</c> is refused when the layer beneath
    /// decides that selector as <c>true</c>). A run can add decisions that require permission, and decisions for selectors the layer beneath does not decide.
    /// </summary>
    [RunConfig(Combine.Narrow)] public partial ImmutableArray<PermissionOverride> PermissionOverrides { get; init; }

    /// <summary>Sets the decision for one selector, replacing an existing decision for the same selector.</summary>
    /// <param name="selector">The function, action, or authority the decision applies to.</param>
    /// <param name="requiresPermission">Whether calls matching the selector require permission.</param>
    /// <returns>The settings with the decision.</returns>
    public AgentSecuritySettings WithPermission(PermissionOverrideSelector selector, bool requiresPermission) => WithPermission(selector, requiresPermission, null);

    internal AgentSecuritySettings WithPermission(PermissionOverrideSelector selector, bool requiresPermission, string? policy)
    {
        ArgumentNullException.ThrowIfNull(selector);
        selector.Validate();
        return this with { PermissionOverrides = [.. PermissionOverrides.Where(value => value.Selector != selector), new PermissionOverride(selector, requiresPermission, policy)] };
    }

    /// <summary>Removes the decision for one selector, restoring the declared requirement.</summary>
    /// <param name="selector">The selector whose decision is removed.</param>
    /// <returns>The settings without the decision.</returns>
    public AgentSecuritySettings WithoutPermission(PermissionOverrideSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return this with { PermissionOverrides = [.. PermissionOverrides.Where(value => value.Selector != selector)] };
    }

    /// <summary>
    /// Refuses a layer that switches off a permission check the layer beneath requires: a decision that waives the check
    /// (<see cref="PermissionOverride.RequiresPermission"/> false) for a selector whose decision beneath is "requires" would widen what was
    /// narrowed, even though the list keeps every lower item. Anything else continues with member-by-member combination.
    /// </summary>
    AgentSecuritySettings? ISettingsLayering<AgentSecuritySettings>.LayerOver(AgentSecuritySettings lower, string path)
    {
        if (!Settings.IsSet(this, "permissionOverrides")) return null;
        foreach (var decision in PermissionOverrides)
        {
            // A policy of the run's own could allow what the agent's asks about.
            if (decision.PolicyDescriptorId is not null && !lower.PermissionOverrides.Contains(decision))
                throw Settings.Error("override_narrow_violation", path + ".permissionOverrides",
                    $"{path}.permissionOverrides names a policy for '{decision.Selector.FunctionName ?? decision.Selector.Authority}'; only the agent's definition can.");
            if (decision.RequiresPermission || PermissionOverrideRegistry.Resolve(lower.PermissionOverrides, decision.Selector) is not true) continue;
            throw Settings.Error("override_narrow_violation", path + ".permissionOverrides",
                $"{path}.permissionOverrides would switch off the permission check for '{decision.Selector.FunctionName ?? decision.Selector.Authority}', which a lower layer requires; a run cannot widen what the agent narrowed.");
        }
        return null;
    }
}

/// <summary>How the sandbox boundary is treated. The host decides what the sandbox allows.</summary>
[AgentConfig]
public sealed partial record AgentSandboxSettings
{
    /// <summary>
    /// Gets the behavior when an operation needs more than the sandbox allows. Declared from loosest to strictest, so a run can deny an
    /// escape the definition or a lower layer asks about and can never turn a denial back into a question.
    /// </summary>
    [RunConfig(Combine.Narrow)] public partial AgentSandboxEscapePolicy Escape { get; init; } = AgentSandboxEscapePolicy.Ask;
}
