namespace HPD.Agent.Sandbox;

using HPD.Environment.Contracts;

/// <summary>Attaches an Environment-backed sandbox to every agent of a runtime.</summary>
public static class AgentRuntimeBuilderSandboxExtensions
{
    /// <summary>
    /// Provisions one sandbox for every agent of the runtime with one shared <see cref="EnvironmentSandboxMiddleware"/>,
    /// replacing any configured earlier.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="provider">The provisioning provider.</param>
    /// <param name="request">The sandbox request.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithSandbox(
        this AgentRuntimeBuilder builder,
        ISandboxProvisioningProvider provider,
        SandboxSessionRequest request)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.ReplaceMiddleware<EnvironmentSandboxMiddleware>(new EnvironmentSandboxMiddleware(provider, request));
    }
}
