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
    public void ExplicitChildSettings_ReplaceTheParents()
    {
        var child = new AgentRunConfig
        {
            Workspace = new AgentWorkspaceReference("build"),
            Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Ask } }
        };

        SubAgentRuntime.InheritControllerBoundary(child, Parent());

        Assert.Equal("build", child.Workspace!.Id);
        Assert.Equal(AgentSandboxEscapePolicy.Ask, child.Security.Sandbox.Escape);
    }
}
