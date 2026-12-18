namespace HPD.Agent.Tests.SubAgents;

public sealed class SubAgentBoundaryInheritanceTests
{
    private static AgentRunConfig Parent() => new()
    {
        Workspace = new AgentWorkspaceReference("review"),
        Security = new AgentSecuritySettings
        {
            Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny }
        }
    };

    [Fact]
    public void UnconfiguredChild_TakesTheParentsWorkspaceAndSecurity()
    {
        var parent = Parent();
        var child = new AgentRunConfig();

        SubAgentRuntime.InheritControllerBoundary(child, parent);

        Assert.Equal(parent.Workspace, child.Workspace);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, child.Security.Sandbox.Escape);
    }

    [Fact]
    public void ExplicitChildSettings_LayerOverTheParents()
    {
        var child = new AgentRunConfig
        {
            Workspace = new AgentWorkspaceReference("build"),
            Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
        };

        SubAgentRuntime.InheritControllerBoundary(child, Parent());

        Assert.Equal("build", child.Workspace!.Id);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, child.Security.Approval);                 // a replaced member: the child's choice wins
        Assert.Equal(AgentSandboxEscapePolicy.Deny, child.Security.Sandbox.Escape);             // a member the child leaves alone: the parent's stays
    }

    [Fact]
    public void AChildCannotWidenWhatTheParentNarrowed()
    {
        var child = new AgentRunConfig
        {
            Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Ask } }
        };

        var error = Assert.Throws<AgentRunConfigurationException>(() => SubAgentRuntime.InheritControllerBoundary(child, Parent()));

        Assert.Equal("override_narrow_violation", error.Code);
        child = new AgentRunConfig
        {
            Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } }
        };
        SubAgentRuntime.InheritControllerBoundary(child, Parent());   // restating the denial is fine
        Assert.Equal(AgentSandboxEscapePolicy.Deny, child.Security.Sandbox.Escape);
    }

    [Fact]
    public void AChildCannotResetAwayWhatTheParentNarrowed()
    {
        var child = new AgentRunConfig { Resets = ["/security/sandbox/escape"] };

        var error = Assert.Throws<AgentRunConfigurationException>(() => SubAgentRuntime.InheritControllerBoundary(child, Parent()));

        Assert.Equal("override_narrow_violation", error.Code);
    }
}
