using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Providers;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

public sealed class GeneratedAgentCapabilityInvocationTests
{
    [Fact]
    public async Task ParentModelTurn_InvokesGeneratedShapeSubAgentAndMultiAgentTools()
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
        var multiAgentFunction = CreateGeneratedShapeMultiAgentFunction();
        var config = DefaultConfig();
        config.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(parentClient, "test", "local", "test.chat");
        var builder = config;
        var builderRuntime = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(parentClient));
        builder.Functions = [(AIFunction)subAgentFunction, (AIFunction)multiAgentFunction];
        await using var agent = await builderRuntime.WithHostAutoApproval().AddAgent(builder.Name, builder).BuildAsync(CancellationToken.None);
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();

        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });

        var sessionId = await agent.CreateSessionAsync(cancellationToken: CancellationToken.None);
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

    private static AIFunction CreateGeneratedShapeMultiAgentFunction() =>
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
                    Clients = new AgentClientsConfig
                    {
                        Chat = new ChatClientConfig
                        {
                            Override = ClientOverride<IChatClient>.Borrow(childClient, "test", "local", "test.chat")
                        }
                    }
                };
                await using var workflow = await AgentWorkflow.Create()
                    .WithName("GeneratedWorkflow")
                    .AddAgent("child", childAgent)
                    .From("START").To("child")
                    .From("child").To("END")
                    .BuildAsync();

                var text = new System.Text.StringBuilder();
                await foreach (var evt in ((IMultiAgentWorkflow)workflow).ExecuteStreamingAsync(
                                   input,
                                   functionContext,
                                   cancellationToken))
                {
                    if (evt is TextDeltaEvent delta)
                        text.Append(delta.Text);
                }

                return text.ToString();
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "GeneratedWorkflow",
                Description = "Generated-shape multi-agent workflow wrapper",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("GeneratedWorkflow"),
                AdditionalProperties = new Dictionary<string, object>
                {
                    ["CapabilityType"] = "MultiAgent",
                    ["IsMultiAgent"] = true,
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
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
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
