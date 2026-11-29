using HPD.Agent;

/// <summary>Configures permission enforcement for every agent of a runtime.</summary>
public static class AgentRuntimeBuilderPermissionExtensions
{
    /// <summary>
    /// Adds the permission middleware shared by every agent of the runtime. Permission requests are emitted as events
    /// the application handles. The middleware reads the calling agent's identity and its per-function overrides
    /// (<see cref="AgentConfig.Permissions"/>) from that agent's definition. Reusable approvals persist as
    /// session-scoped middleware state.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="authorizationMode">Whether decisions are enforced or only evaluated.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithPermissions(
        this AgentRuntimeBuilder builder,
        HPD.Agent.Permissions.AuthorizationMode authorizationMode = HPD.Agent.Permissions.AuthorizationMode.Enforce)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var existing = builder.Middlewares.OfType<HPD.Agent.Permissions.PermissionMiddleware>().SingleOrDefault();
        if (existing is not null)
        {
            if (existing.Mode != authorizationMode)
                throw new InvalidOperationException("Conflicting construction-time authorization modes.");
            return builder;
        }
        return builder.WithMiddleware(new HPD.Agent.Permissions.PermissionMiddleware(authorizationMode: authorizationMode));
    }
}
