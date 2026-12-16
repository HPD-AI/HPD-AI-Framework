using HPD.Agent.Middleware;

namespace HPD.Agent;

/// <summary>Uses real enforcement with the standard host AutoApprove run policy.</summary>
internal static class HostApprovalTestSetup
{
    internal static AgentRuntimeBuilder WithHostAutoApproval(this AgentRuntimeBuilder builder) =>
        builder.WithPermissions().WithMiddleware(new ConfigureHostApproval());

    private sealed class ConfigureHostApproval : IAgentMiddleware
    {
        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            context.RunConfig.Security = (context.RunConfig.Security ?? new AgentSecuritySettingsOverrides()) with { Approval = AgentApprovalPolicy.AutoApprove };
            return Task.CompletedTask;
        }
    }
}
