using FluentAssertions;
using HPD.Events;
using HPD.Events.Core;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Tests.SubAgents;

public class SubAgentRuntimeTests
{
    private static AgentConfig MinimalConfig() => new()
    {
        Name = "SubAgentUnderTest",
        SystemInstructions = "Test sub-agent.",
        EnableParentCommunication = true,
        Clients = new AgentClientsConfig { Chat = new ChatClientConfig { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" }, ModelName = "test-model" } }
    };

    [Fact]
    public async Task InvokeAsync_BackgroundOnly_WithoutRuntime_ReturnsUnavailableReceipt()
    {
        var subAgent = SubAgent.FromConfig(
            "test/reviewer",
            "Reviewer",
            "Reviews in the background.",
            MinimalConfig(),
            contextPolicy: SubAgentContextPolicy.Handoff,
            invocationModePolicy: AgentInvocationModePolicy.BackgroundOnly,
            operationNotification: null);

        var result = await SubAgentRuntime.InvokeAsync(
            new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = subAgent,
                Input = "review this",
                CapabilityId = CapabilityId.Create("test:reviewer"),
                ParentContext = null
            },
            CancellationToken.None);

        result.Mode.Should().Be(AgentInvocationMode.Synchronous);
        result.Operation.Should().BeNull();
        result.Text.Should().StartWith("background_unavailable:");
    }

    [Fact]
    public async Task InvokeAsync_UsesCapabilityIdentityWithoutModelAuthoredTaskName()
    {
        var subAgent = SubAgent.FromConfig(
            "test/reviewer",
            "Reviewer",
            "Reviews in the background.",
            MinimalConfig(),
            contextPolicy: SubAgentContextPolicy.Handoff,
            invocationModePolicy: AgentInvocationModePolicy.BackgroundOnly,
            operationNotification: null);

        var result = await SubAgentRuntime.InvokeAsync(
            new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = subAgent,
                Input = "review this",
                CapabilityId = CapabilityId.Create("test:reviewer"),
                ParentContext = null
            },
            CancellationToken.None);

        result.Text.Should().StartWith("background_unavailable:");
    }

    [Fact]
    public async Task InvokeAsync_DoesNotValidateRemovedTaskNameVocabulary()
    {
        var subAgent = SubAgent.FromConfig(
            "test/reviewer",
            "Reviewer",
            "Reviews in the background.",
            MinimalConfig(),
            contextPolicy: SubAgentContextPolicy.Handoff,
            invocationModePolicy: AgentInvocationModePolicy.BackgroundOnly,
            operationNotification: null);

        var result = await SubAgentRuntime.InvokeAsync(
            new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = subAgent,
                Input = "review this",
                CapabilityId = CapabilityId.Create("test:reviewer"),
                ParentContext = null
            },
            CancellationToken.None);

        result.Text.Should().StartWith("background_unavailable:");
    }

    [Fact]
    public async Task InvokeAsync_ReturnsTheExplicitParentReport()
    {
        var result = await InvokeThroughParentAsync(client => client.EnqueueToolCall(
            "Parent", "report-1", new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "complete",
                    ["report"] = "Review complete."
                }
            }));

        result.Text.Should().Be("Review complete.");
    }

    [Fact]
    public async Task BuiltAgent_AdmitsStableDeclaredTargetsBeforeInvocation()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", new AgentConfig()
                .WithToolHarness<TestIntegrationSubAgents>())
            .BuildAsync();
        var catalog = (await agent.GetAgentAsync()).SubAgentDeclarationCatalog;
        catalog.Should().NotBeNull();
        var target = SubAgentTarget.Declared<TestIntegrationSubAgents>(
            nameof(TestIntegrationSubAgents.WeatherExpert));
        var normalized = SubAgentRunConfigurations.Normalize(
            [
                new SubAgentRunConfig { Target = SubAgentTarget.All },
                new SubAgentRunConfig
                {
                    Target = target,
                    SystemInstructions = new() { Append = "weather-only" }
                }
            ],
            ProviderComposition.Create([]),
            catalog);
        var declaration = SubAgentRunConfigurations.ResolveExact(target, catalog);

        normalized.Should().HaveCount(2);
        declaration.Should().NotBeNull();
        declaration!.Definition.AgentId.Should().Be("test/weather-expert");
        declaration.DeclarationIdentity!.MemberName.Should().Be(
            nameof(TestIntegrationSubAgents.WeatherExpert));
        declaration.CapabilityId.Value.Should().StartWith("subagent:");
    }

    [Fact]
    public async Task ExplicitSubAgentRunOverride_IsVisibleToChildHarness()
    {
        // Parent and child share one scripted client; the runtime builds the child from its definition.
        var client = new FakeChatClient();
        client.EnqueueToolCall("invoke_configured_reviewer", "invoke-1", new Dictionary<string, object?>());
        client.EnqueueToolCall("ReadSubAgentSetting", "settings-1");
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?>
            {
                ["action"] = "complete",
                ["report"] = "Review complete."
            }
        });
        client.EnqueueTextResponse("Parent finished.");
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var childConfig = MinimalConfig();
        childConfig = childConfig with { ToolHarnesses = childConfig.ToolHarnesses.Add(new ToolHarnessReference
        {
            Name = new AgentConfig().WithToolHarness<SubAgentConfiguredHarness>().ToolHarnesses[0].Name,
            Config = System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["maxItems"] = 20 })
        }) };

        AgentInvocationResult? result = null;
        var definition = SubAgent.FromConfig(
            "test/configured", "ConfiguredReviewer", "Reviews configured work.", childConfig);
        var invoke = HPDAIFunctionFactory.Create(async (_, context, ct) =>
        {
            result = await SubAgentRuntime.InvokeAsync(new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = definition,
                Input = "Review this input.",
                CapabilityId = CapabilityId.Create("test:configured"),
                ParentContext = context
            }, ct);
            return result.Text;
        }, new HPDAIFunctionFactoryOptions { Name = "invoke_configured_reviewer" });
        var parentConfig = MinimalConfig();
        parentConfig = parentConfig with { Name = "ParentAgent" };
        var parentBuilder = parentConfig;
        var parentBuilderRuntime = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client));
        parentBuilder = parentBuilder with { Functions = [(AIFunction)invoke] };
        await using var parent = await parentBuilderRuntime.WithEventComposition(TestEventApplication.Composition).WithSessionStore(store).AddAgent(parentBuilder.Name, parentBuilder).BuildAsync();
        var first = (await parent.CreateSessionAsync("parent-session")).Key;
        var childRun = new SubAgentRunConfig();
        childRun.Harnesses.For<SubAgentConfiguredHarness>().Override(
            new SubAgentHarnessSettingsOverrides { MaxItems = 5 });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Review work.")],
            SessionId = "parent-session",
            ThreadId = first.ThreadId,
            SubAgentRunConfigs = [childRun]
        }, timeout.Token);

        result.Should().NotBeNull();
        client.CapturedRequests
            .SelectMany(static request => request)
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .First(content => content.CallId == "settings-1")
            .Result
            .Should().Be("5");
    }

    [Fact]
    public async Task SubAgentToolGraphSetting_IsIgnoredForAChildWithoutToolGraph()
    {
        // A ToolGraph run setting reaches every matching child; one that does not use ToolGraph runs without it
        // instead of failing with toolgraph_not_configured.
        var client = new FakeChatClient();
        client.EnqueueToolCall("invoke_reviewer", "invoke-1", new Dictionary<string, object?>());
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "Review complete." }
        });
        client.EnqueueTextResponse("Parent finished.");
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        AgentInvocationResult? result = null;
        var definition = SubAgent.FromConfig("test/reviewer", "Reviewer", "Reviews work.", MinimalConfig());
        var invoke = HPDAIFunctionFactory.Create(async (_, context, ct) =>
        {
            result = await SubAgentRuntime.InvokeAsync(new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = definition,
                Input = "Review this input.",
                CapabilityId = CapabilityId.Create("test:reviewer"),
                ParentContext = context
            }, ct);
            return result.Text;
        }, new HPDAIFunctionFactoryOptions { Name = "invoke_reviewer" });
        var parentConfig = MinimalConfig();
        parentConfig = parentConfig with { Name = "ParentAgent" };
        parentConfig = parentConfig with { Functions = [(AIFunction)invoke] };
        await using var parent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition).WithSessionStore(store)
            .AddAgent(parentConfig.Name, parentConfig).BuildAsync();
        var first = (await parent.CreateSessionAsync("parent-session")).Key;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Review work.")],
            SessionId = "parent-session",
            ThreadId = first.ThreadId,
            SubAgentRunConfigs = [new SubAgentRunConfig { ToolGraph = new ToolGraphConfigOverrides { MaxSteps = 8 } }]
        }, timeout.Token);

        result.Should().NotBeNull();
        result!.ToolResult.Should().BeOfType<SubAgentOperationResult>()
            .Which.Status.Should().Be(SubAgentOperationStatus.Completed);
    }

    [Fact]
    public async Task InvokeAsync_WithoutExplicitReport_StopsWithoutResult()
    {
        var result = await InvokeThroughParentAsync(client =>
            client.EnqueueTextResponse("Ordinary assistant prose is not a submitted result."));
        var operation = result.ToolResult.Should().BeOfType<SubAgentOperationResult>().Subject;

        operation.Status.Should().Be(SubAgentOperationStatus.StoppedWithoutResult);
        operation.Output.Should().BeNull();
        result.Text.Should().BeNull();
    }

    /// <summary>
    /// Runs a parent whose tool invokes "test/reviewer"; the runtime builds the child from that code
    /// definition. Parent and child share one scripted client: the parent's tool call, then
    /// <paramref name="scriptChild"/>, then the parent's final text.
    /// </summary>
    private static async Task<AgentInvocationResult> InvokeThroughParentAsync(Action<FakeChatClient> scriptChild)
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var client = new FakeChatClient();
        client.EnqueueToolCall("invoke_reviewer", "invoke-1", new Dictionary<string, object?>());
        scriptChild(client);
        client.EnqueueTextResponse("Parent finished.");
        AgentInvocationResult? result = null;
        var definition = SubAgent.FromConfig("test/reviewer", "Reviewer", "Reviews work.", MinimalConfig());
        var invoke = HPDAIFunctionFactory.Create(async (_, context, ct) =>
        {
            result = await SubAgentRuntime.InvokeAsync(new SubAgentRuntime.SubAgentInvocationRequest
            {
                Definition = definition,
                Input = "Review this input.",
                CapabilityId = CapabilityId.Create("test:reviewer"),
                ParentContext = context
            }, ct);
            return result.Text;
        }, new HPDAIFunctionFactoryOptions { Name = "invoke_reviewer" });
        var config = MinimalConfig();
        config = config with { Name = "ParentAgent" };
        var builder = config;
        var builderRuntime = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client));
        builder = builder with { Functions = [(AIFunction)invoke] };
        await using var parent = await builderRuntime.WithEventComposition(TestEventApplication.Composition).WithSessionStore(store).AddAgent(builder.Name, builder).BuildAsync();
        var first = (await parent.CreateSessionAsync("parent-session")).Key;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Review work.")],
            SessionId = "parent-session",
            ThreadId = first.ThreadId
        }, timeout.Token);
        return Assert.IsType<AgentInvocationResult>(result);
    }

    [Fact]
    public async Task DefaultPolicy_HandsOffText_WithSubAgentMetadata()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var agent = await BuildAgentAsync(store);
        var first = (await agent.CreateSessionAsync("parent-session")).Key;

        var parentThread = (await store.ProjectThreadAsync(first.SessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory))!;
        parentThread.AddMessage(new ChatMessage(ChatRole.User, "Parent context"));
        parentThread.AddMessage(new ChatMessage(ChatRole.Assistant, "Parent answer"));
        await AppendMessagesAsync(store, parentThread);

        var context = await CreateFunctionContextAsync(store, first.SessionId, first.ThreadId);
        var subAgent = SubAgent.FromConfig(
            "test/reviewer",
            "Reviewer",
            "Reviews the current thread.",
            MinimalConfig(),
            contextPolicy: SubAgentContextPolicy.Handoff);

        var route = await SubAgentRuntime.ResolveInvocationRouteAsync(
            await agent.GetAgentAsync(), subAgent, context, "review-storage", CancellationToken.None);

        route.SessionId.Should().Be("parent-session");
        route.ThreadId.Should().StartWith("subagent/reviewer/review-storage/");

        var childThread = await store.ProjectThreadAsync(route.SessionId, route.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        childThread.Should().NotBeNull();
        childThread!.Messages.Should().ContainSingle();
        childThread.Messages[0].Text.Should().Contain("Parent context").And.Contain("Parent answer");
        childThread.ForkedFrom.Should().BeNull();
        childThread.MiddlewareState.Should().BeEmpty();
        childThread.ParentThread.Should().Be(first);
        childThread.Metadata.Should().BeEmpty();

        var descriptor = await store.GetThreadAsync(new ThreadKey(route.SessionId, route.ThreadId));
        descriptor!.Parent.Should().Be(first);

        context.ResultMetadata.TryGet<string>("subAgentStatus", out var status).Should().BeTrue();
        status.Should().Be("started");
        context.ResultMetadata.TryGet<string>("subAgentThreadId", out var resultThreadId).Should().BeTrue();
        resultThreadId.Should().Be(route.ThreadId);
    }

    [Fact]
    public async Task FreshThread_CreatesEmptyThreadInParentSession()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var agent = await BuildAgentAsync(store);
        var first = (await agent.CreateSessionAsync("parent-session")).Key;

        var parentThread = (await store.ProjectThreadAsync(first.SessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory))!;
        parentThread.AddMessage(new ChatMessage(ChatRole.User, "This should not be copied"));
        await AppendMessagesAsync(store, parentThread);

        var context = await CreateFunctionContextAsync(store, first.SessionId, first.ThreadId);
        var subAgent = SubAgent.FromConfig(
            "test/researcher",
            "Researcher",
            "Starts without parent conversation history.",
            MinimalConfig(),
            SubAgentContextPolicy.Fresh);

        var route = await SubAgentRuntime.ResolveInvocationRouteAsync(
            await agent.GetAgentAsync(), subAgent, context, "fresh-research", CancellationToken.None);

        route.SessionId.Should().Be("parent-session");
        route.ThreadId.Should().StartWith("subagent/researcher/fresh-research/");

        var childThread = await store.ProjectThreadAsync(route.SessionId, route.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        childThread.Should().NotBeNull();
        childThread!.Messages.Should().BeEmpty();
        childThread.ParentThread!.Value.ThreadId.Should().Be(first.ThreadId);
        childThread.Metadata.Should().BeEmpty();
    }

    private static async Task<AgentRuntime> BuildAgentAsync(
        InMemorySessionStore store,
        params IAgentMiddleware[] middlewares)
        => await BuildAgentAsync(store, new FakeChatClient(), middlewares);

    private static async Task<AgentRuntime> BuildAgentAsync(
        InMemorySessionStore store,
        FakeChatClient client,
        params IAgentMiddleware[] middlewares)
    {
        var config = MinimalConfig();
        config = config.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat") });
        var builder = new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(client))
            .WithSessionStore(store);

        foreach (var middleware in middlewares)
            builder.WithMiddleware(middleware);

        return await builder.AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
    }

    private static async Task<FunctionExecutionContext> CreateFunctionContextAsync(
        InMemorySessionStore store,
        string sessionId,
        string threadId,
        IServiceProvider? services = null)
    {
        var function = AIFunctionFactory.Create(
            (string query) => query,
            new AIFunctionFactoryOptions { Name = "call_subagent", Description = "Calls a subagent." });
        var state = AgentLoopState.InitialSafe([], "run-1", "ParentAgent");
        var session = (await store.LoadSessionAsync(sessionId))!;
        session.Store = store;
        var thread = (await store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory))!;
        var agentContext = new AgentContext(
            "ParentAgent",
            state,
            new EventCoordinator(),
            session,
            thread,
            CancellationToken.None,
            services: services);
        var beforeContext = agentContext.AsBeforeFunction(
            function,
            "tool-call-1",
            new Dictionary<string, object?>(),
            new AgentRunConfig(),
            toolharnessName: null,
            skillName: null);

        return FunctionExecutionContext.CreateChild(
            beforeContext,
            new FunctionRequest
            {
                Function = function,
                CallId = "tool-call-1",
                Arguments = new Dictionary<string, object?>(),
                State = state,
                ResultMetadata = new ToolResultMetadata(),
                EventCoordinator = agentContext.EventCoordinator
            });
    }

    private static async Task AppendMessagesAsync(InMemorySessionStore store, HPD.Agent.Thread thread)
    {
        var events = thread.Messages
            .Select(message => ThreadEventFactory.ContentAdded(
                thread.SessionId,
                thread.Id,
                message,
                message.Contents[0]))
            .ToList();
        await store.AppendThreadEventsAsync(
            new ThreadKey(thread.SessionId, thread.Id),
            events,
            ThreadAppendCondition.Any);
    }

    private static AgentEvent Scope(SubAgentRuntime.SubAgentInvocationRoute route, AgentEvent evt)
        => evt with
        {
            EventId = Guid.NewGuid().ToString("N"),
            SessionId = route.SessionId,
            ThreadId = route.ThreadId
        };

    private sealed class FixedAgentRuntimeResolver(Agent agent) : IAgentRuntimeResolver
    {
        public Task<IAgentRuntimeLease> GetOrBuildAsync(
            string agentId,
            string sessionId,
            string threadId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IAgentRuntimeLease>(new Lease(agent));

        private sealed class Lease(Agent agent) : IAgentRuntimeLease
        {
            public Agent Agent { get; } = agent;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

}

public sealed record SubAgentHarnessSettings
{
    [RunOverridable]
    public int MaxItems { get; init; } = 10;
}

public sealed class SubAgentConfiguredHarness(IConfig<SubAgentHarnessSettings> settings)
{
    [AIFunction]
    public string ReadSubAgentSetting(FunctionExecutionContext context)
        => settings.For(context).MaxItems.ToString();
}
