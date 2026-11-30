using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Agent.Workflows.Config;
using Microsoft.Extensions.AI;
using Moq;

namespace HPD.Agent.Workflows.Tests;

/// <summary>
/// Tests for chat client inheritance in multi-agent workflows.
/// Ensures that agents without their own provider correctly inherit from parent.
/// </summary>
public class ChatClientInheritanceTests
{
    #region ConfigAgentFactory Tests

    [Fact]
    public void ConfigAgentFactory_WithoutProvider_CreatesDefinitionForRuntimeSelection()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            SystemInstructions = "You are a test agent",
        };
        var factory = new ConfigAgentFactory(config);

        // Act
        var definition = factory.CreateDefinition();

        // Assert
        definition.Should().NotBeNull();
        definition.Name.Should().Be("TestAgent");
        definition.Clients.Chat.Should().BeNull("no provider is configured; the run selects one");
    }

    [Fact]
    public void ConfigAgentFactory_CreatesAnIndependentCopyEachTime()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            SystemInstructions = "You are a test agent",
        };
        var factory = new ConfigAgentFactory(config);

        // Act
        var first = factory.CreateDefinition();
        var second = factory.CreateDefinition();
        first.Name = "Changed";

        // Assert
        second.Name.Should().Be("TestAgent");
        config.Name.Should().Be("TestAgent");
        factory.GetConfig().Should().BeSameAs(config);
    }

    #endregion

    #region InlineAgentFactory Tests

    [Fact]
    public void InlineAgentFactory_WritesTheDefinitionWithItsChatClient()
    {
        // Arrange
        var mockChatClient = new Mock<IChatClient>();
        var factory = new InlineAgentFactory(definition => definition
            .WithName("InlineAgent")
            .WithChatClient(mockChatClient.Object));

        // Act
        var definition = factory.CreateDefinition();

        // Assert
        definition.Name.Should().Be("InlineAgent");
        definition.Clients.Chat!.Override!.Client.Should().BeSameAs(mockChatClient.Object);
        factory.GetConfig().Should().BeNull("an inline definition cannot be exported");
    }

    [Fact]
    public void InlineAgentFactory_WritesAFreshDefinitionForEachCreation()
    {
        var mockChatClient = new Mock<IChatClient>();
        var factory = new InlineAgentFactory(definition => definition.WithChatClient(mockChatClient.Object));

        factory.CreateDefinition().Should().NotBeSameAs(factory.CreateDefinition());
    }

    #endregion

    #region Deferred Provider Tests

    [Fact]
    public async Task Runtime_WithoutProvider_ThrowsWhenRunWithoutRuntimeModel()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "RuntimeConfiguredAgent",
            SystemInstructions = "Test",
        };

        var agent = await new AgentRuntimeBuilder()
            .AddAgent(config.Name, config)
            .BuildAsync(CancellationToken.None);

        // Act
        var act = async () => await agent.RunAsync("hello", cancellationToken: CancellationToken.None);

        // Assert
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "*Provider client resolution requires a generated provider composition*");
    }

    [Fact]
    public async Task Runtime_WithChatClient_BuildsWithThatClient()
    {
        // Arrange
        var mockChatClient = new Mock<IChatClient>();
        var config = new AgentConfig
        {
            Name = "ClientAgent",
            SystemInstructions = "Test"
        };

        // Act
        var agent = await new AgentRuntimeBuilder()
            .AddAgent(config.Name, config
                .WithChatClient(mockChatClient.Object))
            .BuildAsync(CancellationToken.None);

        // Assert
        agent.Should().NotBeNull();
        (await agent.Agents.GetAsync("ClientAgent"))!.Config.Name.Should().Be("ClientAgent");
    }

    #endregion

    #region Workflow Agent Inheritance Tests

    [Fact]
    public async Task AgentWorkflow_AgentsWithoutProvider_CanBuild()
    {
        // Arrange
        var solverConfig = new AgentConfig
        {
            Name = "Solver",
            SystemInstructions = "Solve problems",
        };

        var verifierConfig = new AgentConfig
        {
            Name = "Verifier",
            SystemInstructions = "Verify solutions",
        };

        // Build workflow with configs (deferred building)
        var workflow = AgentWorkflow.Create()
            .WithName("TestWorkflow")
            .AddAgent("solver", solverConfig)
            .AddAgent("verifier", verifierConfig)
            .From("START").To("solver")
            .From("solver").To("verifier")
            .From("verifier").To("END");

        // Act
        var instance = await workflow.BuildAsync(CancellationToken.None);

        // Assert
        instance.Should().NotBeNull();
        instance.WorkflowName.Should().Be("TestWorkflow");
    }

    [Fact]
    public async Task AgentWorkflow_WithCodeSuppliedChatClients_WorksCorrectly()
    {
        // Arrange
        var mockChatClient = new Mock<IChatClient>();

        var solver = new AgentConfig
        {
            Name = "Solver",
            SystemInstructions = "Solve problems"
        }.WithChatClient(mockChatClient.Object);

        var verifier = new AgentConfig
        {
            Name = "Verifier",
            SystemInstructions = "Verify solutions"
        }.WithChatClient(mockChatClient.Object);

        // Build workflow with definitions that carry their chat clients
        var workflow = AgentWorkflow.Create()
            .WithName("PrebuiltWorkflow")
            .AddAgent("solver", solver)
            .AddAgent("verifier", verifier)
            .From("START").To("solver")
            .From("solver").To("verifier")
            .From("verifier").To("END");

        // Act
        await using var instance = await workflow.BuildAsync(CancellationToken.None);

        // Assert
        instance.Should().NotBeNull();
        instance.WorkflowName.Should().Be("PrebuiltWorkflow");
    }

    #endregion
}
