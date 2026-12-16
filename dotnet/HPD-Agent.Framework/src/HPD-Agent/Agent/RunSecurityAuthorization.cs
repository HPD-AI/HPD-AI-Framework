using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>One run setting that makes security looser than the default.</summary>
/// <param name="Path">Where the setting is, for example <c>runConfig.security.approval</c>.</param>
/// <param name="Setting">What the setting does, in words.</param>
public sealed record RunSecurityLoosening(string Path, string Setting);

/// <summary>Run settings from outside the host that would make security looser, with where they came from.</summary>
public sealed record RunSecurityLooseningContext
{
    /// <summary>Where the run settings came from, for example <see cref="ProviderSelectionSource.Hosting"/>.</summary>
    public required ProviderSelectionSource Source { get; init; }

    /// <summary>The settings that loosen security. Never empty.</summary>
    public required IReadOnlyList<RunSecurityLoosening> Loosenings { get; init; }

    /// <summary>The agent the run is for, when the input names one.</summary>
    public string? AgentId { get; init; }

    /// <summary>The workflow the run is for, when it starts a workflow.</summary>
    public string? WorkflowId { get; init; }
}

/// <summary>
/// Lets a host accept run settings from outside it (an HTTP caller, for example) that make security looser:
/// auto-approval or permission overrides that switch a tool's permission check off. Without one registered, such
/// settings are refused. Throw to refuse them; return to accept them.
/// </summary>
public interface IRunSecurityLooseningAuthorizer
{
    /// <summary>Accepts the loosening settings by returning, or refuses them by throwing.</summary>
    ValueTask AuthorizeAsync(RunSecurityLooseningContext context, CancellationToken cancellationToken = default);
}

/// <summary>Finds the run settings that make security looser than the default.</summary>
public static class RunSecurityLoosenings
{
    /// <summary>The refusal code for loosening settings from outside the host.</summary>
    public const string NotAllowedCode = "RunSecurityLooseningNotAllowed";

    /// <summary>
    /// Finds the settings that loosen security in a run configuration and its subagent run configurations: an
    /// approval policy other than <see cref="AgentApprovalPolicy.ReviewProtectedActions"/>, and permission overrides
    /// with <see cref="Permissions.PermissionOverride.RequiresPermission"/> false, at the run, subagent, and descendant
    /// default levels. Settings that only make security stricter are not reported.
    /// </summary>
    public static IReadOnlyList<RunSecurityLoosening> Find(
        AgentRunConfig? runConfig,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs = null,
        string runConfigPath = "runConfig",
        string subAgentRunConfigsPath = "subAgentRunConfigs")
    {
        var found = new List<RunSecurityLoosening>();
        if (runConfig is not null)
            AddSecurity(runConfig.Security, $"{runConfigPath}.security", found);
        if (subAgentRunConfigs is not null)
        {
            for (var index = 0; index < subAgentRunConfigs.Count; index++)
            {
                var entry = subAgentRunConfigs[index];
                if (entry is null)
                    continue;
                AddSecurity(entry.Security, $"{subAgentRunConfigsPath}[{index}].security", found);
                if (entry.DescendantDefaults is { } defaults)
                    AddSecurity(defaults.Security, $"{subAgentRunConfigsPath}[{index}].descendantDefaults.security", found);
            }
        }
        return found;
    }

    private static void AddSecurity(AgentSecuritySettingsOverrides? security, string path, List<RunSecurityLoosening> found)
    {
        if (security is null)
            return;
        if (security.Approval.IsSpecified && security.Approval.Value != AgentApprovalPolicy.ReviewProtectedActions)
            found.Add(new($"{path}.approval", $"approval policy '{security.Approval.Value}'"));
        if (security.PermissionOverrides.IsSpecified && !security.PermissionOverrides.Value.IsDefaultOrEmpty)
        {
            var overrides = security.PermissionOverrides.Value;
            for (var index = 0; index < overrides.Length; index++)
            {
                if (overrides[index] is { RequiresPermission: false } value)
                    found.Add(new(
                        $"{path}.permissionOverrides[{index}]",
                        $"a permission override that switches off the permission check for '{value.Selector.FunctionName ?? value.Selector.Authority}'"));
            }
        }
    }

    internal static AgentRunConfigurationException Refusal(RunSecurityLooseningContext context)
    {
        var first = context.Loosenings[0];
        return new AgentRunConfigurationException(
            NotAllowedCode,
            first.Path,
            $"Run settings from {context.Source} cannot make security looser: {first.Path} sets {first.Setting}. " +
            "Callers outside the host may only make security stricter. A host that lets them loosen it registers an " +
            $"{nameof(IRunSecurityLooseningAuthorizer)}.");
    }
}

/// <summary>The rules of <see cref="AgentSecuritySettings"/> that relate its members, checked on an effective value.</summary>
internal static class RunSecurityRules
{
    /// <summary>The problems with these settings, each naming its member under <paramref name="path"/>.</summary>
    internal static IReadOnlyList<string> Validate(AgentSecuritySettings security, string path)
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(security.Approval))
            errors.Add($"{path}.Approval is not a known approval policy.");
        if (!Enum.IsDefined(security.Sandbox.Escape))
            errors.Add($"{path}.Sandbox.Escape is not a known sandbox escape policy.");
        for (var index = 0; index < security.PermissionOverrides.Length; index++)
        {
            try { security.PermissionOverrides[index].Selector.Validate(); }
            catch (ArgumentException exception) { errors.Add($"{path}.PermissionOverrides[{index}]: {exception.Message}"); }
        }
        return errors;
    }
}
