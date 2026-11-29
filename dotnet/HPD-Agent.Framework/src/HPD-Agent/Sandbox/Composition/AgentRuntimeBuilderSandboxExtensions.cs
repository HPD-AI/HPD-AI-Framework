namespace HPD.Agent.Sandbox;

using HPD.Environment.Contracts;

/// <summary>Attaches an Environment-backed sandbox to every agent of a runtime.</summary>
public static class AgentRuntimeBuilderSandboxExtensions
{
    /// <summary>
    /// Provisions sandboxes for every agent of the runtime with one shared <see cref="EnvironmentSandboxMiddleware"/>,
    /// replacing any configured earlier. A run's workspace selects its sandbox through
    /// <paramref name="resolveWorkspace"/>; otherwise <paramref name="request"/> is used.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="provider">The provisioning provider.</param>
    /// <param name="request">The default sandbox request.</param>
    /// <param name="resolveWorkspace">Resolves a run's selected workspace to a sandbox request.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithSandbox(
        this AgentRuntimeBuilder builder,
        ISandboxProvisioningProvider provider,
        SandboxSessionRequest? request = null,
        Func<AgentWorkspaceReference, CancellationToken, ValueTask<SandboxSessionRequest>>? resolveWorkspace = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (request is null && resolveWorkspace is null)
            throw new ArgumentException("Configure a default sandbox request or a workspace resolver.", nameof(request));
        return builder.ReplaceMiddleware<EnvironmentSandboxMiddleware>(
            new EnvironmentSandboxMiddleware(provider, request, resolveWorkspace));
    }
}
