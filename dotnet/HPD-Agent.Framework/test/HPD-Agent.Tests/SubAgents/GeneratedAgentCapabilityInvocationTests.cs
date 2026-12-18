using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Providers;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

public sealed class GeneratedAgentCapabilityInvocationTests
{
    [Fact]
    public async Task ParentModelTurn_InvokesGeneratedShapeSubAgentAndWorkflowTools()
    {
        var parentClient = new FakeChatClient();
        parentClient.EnqueueToolCall(
            "GeneratedReviewer",
            "call-subagent",
            new Dictionary<string, object?> { ["input"] = "review this fixture" });
        parentClient.EnqueueToolCall(
            "GeneratedWorkflow",
            "call-multiagent",
            new Dictionary<string, object?> { ["input"] = "coordinate this fixture" });
        parentClient.EnqueueTextResponse("generated capabilities completed");

        var subAgentFunction = CreateGeneratedShapeSubAgentFunction();
        var workflowFunction = CreateGeneratedShapeWorkflowFunction();
        var config = DefaultConfig();
        config.Clients = config.Clients with { Chat = config.Clients.Chat with { Override = ClientOverride<IChatClient>.Borrow(parentClient, "test", "local", "test.chat") } };
        var builder = config;
        var builderRuntime = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(parentClient));
        builder.Functions = [(AIFunction)subAgentFunction, (AIFunction)workflowFunction];
        await using var agent = await builderRuntime.WithHostAutoApproval().AddAgent(builder.Name, builder).BuildAsync(CancellationToken.None);
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();

        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });

        var sessionId = (await agent.CreateSessionAsync(cancellationToken: CancellationToken.None)).SessionId;
        await agent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Use the generated capabilities.")],
            SessionId = sessionId
        }, CancellationToken.None);

        await WaitUntilAsync(() =>
            events.OfType<ToolCallResultEvent>().Count() >= 2 &&
            events.OfType<TextDeltaEvent>().Any(delta =>
                delta.Text.Contains("generated capabilities completed", StringComparison.Ordinal)));

        var toolResults = events.OfType<ToolCallResultEvent>().ToArray();
        Assert.Contains(toolResults, result =>
            result.CallId == "call-subagent" &&
            result.Name == "GeneratedReviewer" &&
            result.Result.Text == "generated subagent saw: review this fixture");
        Assert.Contains(toolResults, result =>
            result.CallId == "call-multiagent" &&
            result.Name == "GeneratedWorkflow" &&
            result.Result.Text == "generated workflow child completed");
        Assert.Contains(events.OfType<TextDeltaEvent>(), delta =>
            delta.Text.Contains("generated capabilities completed", StringComparison.Ordinal));
    }

    private static AIFunction CreateGeneratedShapeSubAgentFunction() =>
        HPDAIFunctionFactory.Create(
            static (arguments, _, cancellationToken) =>
            {
                var input = ReadArgument(arguments, "input");
                return Task.FromResult<object?>($"generated subagent saw: {input}");
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "GeneratedReviewer",
                Description = "Generated-shape thread-native subagent wrapper",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("GeneratedReviewer"),
                AdditionalProperties = new Dictionary<string, object>
                {
                    ["IsSubAgent"] = true,
                    ["ExecutionModel"] = "ThreadNative",
                    ["ParentToolHarness"] = "GeneratedAgentHarness",
                },
            });

    private static AIFunction CreateGeneratedShapeWorkflowFunction() =>
        HPDAIFunctionFactory.Create(
            static async (arguments, functionContext, cancellationToken) =>
            {
                var input = ReadArgument(arguments, "input");
                var childClient = new FakeChatClient();
                childClient.EnqueueTextResponse("generated workflow child completed");
                var childAgent = new AgentConfig
                {
                    Name = "child",
                    MaxAgenticIterations = 50,
                    Clients = new ClientsSettings
                    {
                        Chat = new ChatClientSettings
                        {
                            Override = ClientOverride<IChatClient>.Borrow(childClient, "test", "local", "test.chat")
                        }
                    }
                };
                await using var runtime = await new AgentRuntimeBuilder()
                    .AddAgent("child", childAgent, isDefault: true)
                    .AddWorkflow("generated", AgentWorkflow.Create("generated")
                        .AddAgent("child", "child")
                        .Start("child"))
                    .BuildAsync(cancellationToken);

                var run = await runtime.RunWorkflowAsync("generated", input, cancellationToken: cancellationToken)
                    .Completion;
                return run.Output ?? run.Error ?? string.Empty;
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "GeneratedWorkflow",
                Description = "Generated-shape workflow wrapper",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("GeneratedWorkflow"),
                AdditionalProperties = new Dictionary<string, object>
                {
                    ["CapabilityType"] = "Workflow",
                    ["IsWorkflow"] = true,
                    ["IsContainer"] = false,
                    ["ParentToolHarness"] = "GeneratedAgentHarness",
                    ["StreamEvents"] = true,
                    ["TimeoutSeconds"] = 300,
                },
            });

    private static string ReadArgument(AIFunctionArguments arguments, string name)
    {
        foreach (var (key, value) in arguments)
        {
            if (string.Equals(key, name, StringComparison.Ordinal))
                return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        return string.Empty;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(10);

        Assert.True(condition(), "Expected generated capability events were not published within one second.");
    }

    private static AgentConfig DefaultConfig() => new()
    {
        Name = "GeneratedCapabilityParent",
        MaxAgenticIterations = 10,
        Clients = new ClientsSettings
        {
            Chat = new ChatClientSettings
            {
                Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                ModelName = "test-model",
            },
        },
        AgenticLoop = new AgenticLoopConfig
        {
            MaxTurnDuration = TimeSpan.FromSeconds(20),
        },
    };
}
