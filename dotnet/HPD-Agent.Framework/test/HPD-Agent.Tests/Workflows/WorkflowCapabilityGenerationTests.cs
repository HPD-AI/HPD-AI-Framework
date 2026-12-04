using FluentAssertions;
using HPD.Agent.SourceGenerator.Capabilities;
using Xunit;

namespace HPD.Agent.Tests.Workflows;

public class WorkflowCapabilityGenerationTests
{
    private static ToolHarnessInfo MakeToolHarness() => new()
    {
        ClassName = "MyToolHarness",
        Namespace = "Test.Namespace"
    };

    private static WorkflowCapability MakeCapability() => new()
    {
        Name = "ResearchWorkflow",
        MethodName = "CreateResearchWorkflow",
        Description = "A test workflow",
        ParentToolHarnessName = "MyToolHarness",
        IsStatic = true,
        RequiresPermission = true
    };

    [Fact]
    public void GeneratedCode_HandsTheDefinitionToTheWorkflowsPackage()
    {
        var code = MakeCapability().GenerateRegistrationCode(MakeToolHarness());

        code.Should().Contain("global::HPD.Agent.Workflows.WorkflowTools.InvokeAsync");
        code.Should().Contain("typeof(global::Test.Namespace.MyToolHarness)");
        code.Should().Contain("\"CreateResearchWorkflow\"");
        code.Should().Contain("global::HPD.Agent.AgentInvocationModePolicy.SynchronousOnly");
        code.Should().Contain("() => global::System.Threading.Tasks.Task.FromResult(MyToolHarness.CreateResearchWorkflow())");
        code.Should().Contain("global::System.Threading.Timeout.InfiniteTimeSpan");
        code.Should().Contain("[\"IsWorkflow\"] = true");
    }

    [Fact]
    public void GeneratedCode_PassesATimeoutThatIsSet()
    {
        var capability = MakeCapability();
        capability.TimeoutSeconds = 45;

        capability.GenerateRegistrationCode(MakeToolHarness())
            .Should().Contain("global::System.TimeSpan.FromSeconds(45)");
    }

    [Fact]
    public void GeneratedCode_PreservesInvocationModePolicy()
    {
        var capability = MakeCapability();
        capability.InvocationModePolicy = "ModelChoice";

        var code = capability.GenerateRegistrationCode(MakeToolHarness());

        code.Should().Contain("global::HPD.Agent.AgentInvocationModePolicy.ModelChoice");
        code.Should().Contain("InvocationModeHandling = global::HPD.Agent.AgentInvocationModeHandling.ToolBody");
    }
}
