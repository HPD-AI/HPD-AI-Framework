namespace HPD.Environment.Sandboxing;

using HPD.Environment.Contracts;

internal static class SandboxPlanActivation
{
    public static SandboxActivationKey CreateActivationKey(this SandboxIsolationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return new SandboxActivationKey(string.Join(
            '\u001f',
            plan.Network.Mode,
            string.Join('\u001e', plan.Network.AllowedDomainPatterns()),
            string.Join('\u001e', plan.Network.DeniedDomainPatterns()),
            plan.Network.ParentProxy?.ProxyUri?.ToString() ?? string.Empty,
            plan.Network.ParentProxy?.AllowEnvironmentProxy.ToString() ?? string.Empty,
            plan.Tls.Mode,
            plan.Tls.InjectTrustEnvironmentVariables.ToString(),
            plan.UnixSockets.AllowAll.ToString(),
            string.Join('\u001e', plan.UnixSockets.AllowedUnixSocketPaths()),
            plan.Interactive.AllowPty.ToString(),
            plan.Interactive.AllowLocalBinding.ToString(),
            string.Join('\u001e', plan.Interactive.AllowedMachLookups),
            string.Join('\u001e', plan.Interactive.OwnMachNames),
            plan.Interactive.Apps.ToString(),
            string.Join('\u001e', plan.Interactive.OwnPorts)), plan.Network.RequestFilter, plan.Network.ParentProxy?.Credential);
    }
}

/// <summary>What must be equal for two commands to share what enforces their rules.</summary>
internal readonly record struct SandboxActivationKey(string Rules, RequestFilterPolicy? RequestFilter, CredentialRef? ParentProxyCredential);
