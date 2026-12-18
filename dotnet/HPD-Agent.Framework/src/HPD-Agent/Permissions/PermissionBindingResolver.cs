using Microsoft.Extensions.AI;
using HPD.Agent.ClientTools;

namespace HPD.Agent.Permissions;

/// <summary>Resolves static and host overrides before middleware admission.</summary>
internal static class PermissionBindingResolver
{
    internal static bool IsPermissionExemptContainer(AIFunction? function)
    {
        if (function?.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey,
                out var typedValue) == true &&
            typedValue is HPDCapabilityMetadata metadata)
        {
            return metadata.Kind is
                HPDCapabilityKind.FunctionActivation or
                HPDCapabilityKind.ToolHarnessActivation or
                HPDCapabilityKind.SkillActivation;
        }

        return function?.AdditionalProperties?.TryGetValue("IsContainer", out var value) == true &&
            value is true;
    }

    internal static ResolvedFunction Resolve(AIFunction function, ResolvedFunctionInvocation? invocation, AgentRunConfig runConfig, AgentSecuritySettings? definitionSecurity)
    {
        if (function is not HPDAIFunctionFactory.HPDAIFunction hpd)
            throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: register a normalized function.");
        var declaration = ResolveDeclaration(hpd, invocation?.Action);
        var authority = declaration?.Authority ?? $"function/{Uri.EscapeDataString(hpd.Name)}";
        var selector = new PermissionOverrideSelector(hpd.Name, invocation?.Action, authority);
        // One decision list: the definition's decisions with the run's layered over them (a run keeps every definition decision and may add
        // more). A decision the definition already holds is the agent's; any other is the run's.
        var effective = RunSections.Security.Resolve(definitionSecurity, runConfig).PermissionOverrides;
        var match = PermissionOverrideRegistry.ResolveMatch(effective, selector);
        var fromRun = match is not null && !(definitionSecurity?.PermissionOverrides.Contains(match) ?? false);
        var required = match?.RequiresPermission ?? declaration?.RequiresPermission == true;
        var source = fromRun ? PermissionBindingSource.RunOverride : match is not null
            ? PermissionBindingSource.Builder : invocation?.Action is null ? PermissionBindingSource.Function : PermissionBindingSource.Action;
        return new(hpd, required ? new AIFunctionPermissionBinding(
            declaration?.Authority ?? $"function/{Uri.EscapeDataString(hpd.Name)}",
            declaration?.PolicyDescriptorId ?? PermissionMiddleware.DefaultPolicyId, source) : null);
    }

    internal static AIFunctionPermissionDeclaration? ResolveDeclaration(AIFunction function, string? action)
    {
        if (function is not HPDAIFunctionFactory.HPDAIFunction hpd) return null;
        if (action is not null && hpd.AdditionalProperties?.TryGetValue("ClientToolDefinition", out var metadata) == true &&
            metadata is ClientToolDefinition tool && tool.OperationContract?.Actions.TryGetValue(action, out var clientPolicy) == true)
            return ClientToolPolicy.Resolve(tool.DefaultPolicy, clientPolicy).Permission;
        return action is not null && hpd.HPDOptions.OperationContract?.Actions.TryGetValue(action, out var policy) == true
            ? policy.Permission : hpd.HPDOptions.FunctionPermission;
    }
}
