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
            metadata: null,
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
            metadata: null,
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
            metadata: null,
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
        var childClient = new FakeChatClient();
        childClient.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?>
            {
                ["action"] = "complete",
                ["report"] = "Review complete."
            }
        });
        var result = await InvokeThroughParentAsync(childClient);

        result.Text.Should().Be("Review complete.");
    }

    [Fact]
    public async Task BuildAsync_PersistsGeneratedSubAgentDeclarations()
    {
        var directory = Directory.CreateTempSubdirectory("hpd-subagent-definitions-");
        try
        {
            var client = new FakeChatClient();
            var config = MinimalConfig();
            config.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(
                client, "test", "local", "test.adapter");
            await using var agent = await new AgentBuilder(config, new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition)
                .WithAgentStore(new JsonAgentStore(directory.FullName), persistOnBuild: false)
                .WithHostAutoApproval()
                .WithToolHarness<TestIntegrationSubAgents>()
                .BuildAsync();

            var reopened = new JsonAgentStore(directory.FullName);
            var definition = await reopened.LoadAsync("test/weather-expert");
            definition.Should().NotBeNull();
            definition!.Config.Name.Should().Be("Weather Expert");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BuiltAgent_AdmitsStableDeclaredTargetsBeforeInvocation()
    {
        await using var agent = await new AgentBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .WithToolHarness<TestIntegrationSubAgents>()
            .BuildAsync();
        var catalog = agent.SubAgentDeclarationCatalog;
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
        var childClient = new FakeChatClient();
        childClient.EnqueueToolCall("ReadSubAgentSetting", "settings-1");
        childClient.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?>
            {
                ["action"] = "complete",
                ["report"] = "Review complete."
            }
        });
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var childConfig = MinimalConfig();
        childConfig.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(
            childClient, "test", "local", "test.adapter");
        await using var child = await new AgentBuilder(childConfig, new TestProviderRegistry(childClient))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(store)
            .WithToolHarness<SubAgentConfiguredHarness>(options => options.Configure(
                new SubAgentHarnessSettings { MaxItems = 20 }))
            .BuildAsync();
        await child.StartAsync();

        using var services = new ServiceCollection()
            .AddSingleton<IAgentRuntimeResolver>(new FixedAgentRuntimeResolver(child))
            .BuildServiceProvider();
        AgentInvocationResult? result = null;
        var definition = SubAgent.FromConfig(
            "test/configured", "ConfiguredReviewer", "Reviews configured work.", MinimalConfig());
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
        var parentClient = new FakeChatClient();
        parentClient.EnqueueToolCall("invoke_configured_reviewer", "invoke-1",
            new Dictionary<string, object?>());
        parentClient.EnqueueTextResponse("Parent finished.");
        var parentConfig = MinimalConfig();
        parentConfig.Name = "ParentAgent";
        parentConfig.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(
            parentClient, "test", "local", "test.adapter");
        var parentBuilder = new AgentBuilder(parentConfig, new TestProviderRegistry(parentClient));
        parentBuilder.RuntimeOptions.ServerConfiguredTools = [invoke];
        await using var parent = await parentBuilder
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(store)
            .WithServiceProvider(services)
            .BuildAsync();
        await parent.CreateSessionAsync("parent-session");
        await parent.StartAsync();
        var childRun = new SubAgentRunConfig();
        childRun.Harnesses.For<SubAgentConfiguredHarness>().Override(
            new SubAgentHarnessSettingsOverrides { MaxItems = 5 });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Review work.")],
            SessionId = "parent-session",
            ThreadId = "main",
            SubAgentRunConfigs = [childRun]
        }, timeout.Token);

        result.Should().NotBeNull();
        childClient.CapturedRequests[1]
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Single(content => content.CallId == "settings-1")
            .Result
            .Should().Be("5");
    }

    [Fact]
    public async Task InvokeAsync_WithoutExplicitReport_StopsWithoutResult()
    {
        var childClient = new FakeChatClient();
        childClient.EnqueueTextResponse("Ordinary assistant prose is not a submitted result.");
        var result = await InvokeThroughParentAsync(childClient);
        var operation = result.ToolResult.Should().BeOfType<SubAgentOperationResult>().Subject;

        operation.Status.Should().Be(SubAgentOperationStatus.StoppedWithoutResult);
        operation.Output.Should().BeNull();
        result.Text.Should().BeNull();
    }

    private static async Task<AgentInvocationResult> InvokeThroughParentAsync(FakeChatClient childClient)
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        await using var child = await BuildAgentAsync(store, childClient);
        await child.StartAsync();
        using var services = new ServiceCollection()
            .AddSingleton<IAgentRuntimeResolver>(new FixedAgentRuntimeResolver(child))
            .BuildServiceProvider();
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
        var parentClient = new FakeChatClient();
        parentClient.EnqueueToolCall("invoke_reviewer", "invoke-1", new Dictionary<string, object?>());
        parentClient.EnqueueTextResponse("Parent finished.");
        var config = MinimalConfig();
        config.Name = "ParentAgent";
        config.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(
            parentClient, "test", "local", "test.adapter");
        var builder = new AgentBuilder(config, new TestProviderRegistry(parentClient));
        builder.RuntimeOptions.ServerConfiguredTools = [invoke];
        await using var parent = await builder
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(store)
            .WithServiceProvider(services)
            .BuildAsync();
        await parent.CreateSessionAsync("parent-session");
        await parent.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Review work.")],
            SessionId = "parent-session",
            ThreadId = "main"
        }, timeout.Token);
        return Assert.IsType<AgentInvocationResult>(result);
    }

    [Fact]
    public async Task DefaultPolicy_HandsOffText_WithSubAgentMetadata()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var agent = await BuildAgentAsync(store);
        await agent.CreateSessionAsync("parent-session");

        var parentThread = (await store.ProjectThreadAsync("parent-session", "main", ThreadProjectionPurpose.ThreadHistory))!;
        parentThread.AddMessage(new ChatMessage(ChatRole.User, "Parent context"));
        parentThread.AddMessage(new ChatMessage(ChatRole.Assistant, "Parent answer"));
        await AppendMessagesAsync(store, parentThread);

        var context = await CreateFunctionContextAsync(store, "parent-session", "main");
        var subAgent = SubAgent.FromConfig(
            "test/reviewer",
            "Reviewer",
            "Reviews the current thread.",
            MinimalConfig(),
            contextPolicy: SubAgentContextPolicy.Handoff,
            metadata: new Dictionary<string, object> { ["purpose"] = "review-current-thread" });

        var route = await SubAgentRuntime.ResolveInvocationRouteAsync(
            agent, subAgent, context, "review-storage", CancellationToken.None);

        route.SessionId.Should().Be("parent-session");
        route.ThreadId.Should().StartWith("subagent/reviewer/review-storage/");

        var childThread = await store.ProjectThreadAsync(route.SessionId, route.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        childThread.Should().NotBeNull();
        childThread!.Messages.Should().ContainSingle();
        childThread.Messages[0].Text.Should().Contain("Parent context").And.Contain("Parent answer");
        childThread.ForkedFrom.Should().BeNull();
        childThread.MiddlewareState.Should().BeEmpty();
        childThread.Kind.Should().Be(ThreadKind.SubAgent);
        childThread.SubAgentName.Should().Be("Reviewer");
        childThread.ParentSessionId.Should().Be("parent-session");
        childThread.ParentThreadId.Should().Be("main");
        childThread.Visibility.Should().Be(ThreadVisibility.Hidden);
        childThread.Metadata["purpose"].Should().Be("review-current-thread");
        childThread.Metadata.Should().NotContainKey("kind");
        childThread.Metadata.Should().NotContainKey("parentThreadId");

        var descriptor = await store.GetThreadAsync(new ThreadKey(route.SessionId, route.ThreadId));
        descriptor!.RuntimeChild!.SubAgentName.Should().Be("Reviewer");

        await store.AppendThreadEventsAsync(
            new ThreadKey(route.SessionId, route.ThreadId),
            [Scope(route, new ThreadExecutionStartedEvent("child-run", "Reviewer", DateTimeOffset.UtcNow))]);
        descriptor = await store.GetThreadAsync(new ThreadKey(route.SessionId, route.ThreadId));
        descriptor!.RuntimeChild!.Status.Should().Be(ThreadExecutionStatus.Active);

        await store.AppendThreadEventsAsync(
            new ThreadKey(route.SessionId, route.ThreadId),
            [Scope(route, new ThreadExecutionFinishedEvent(
                "child-run",
                "Reviewer",
                ThreadExecutionOutcome.Failed,
                DateTimeOffset.UtcNow,
                new ThreadExecutionError("TestFailure", "Test failure.")))]);
        descriptor = await store.GetThreadAsync(new ThreadKey(route.SessionId, route.ThreadId));
        descriptor!.RuntimeChild!.Status.Should().Be(ThreadExecutionStatus.Failed);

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
        await agent.CreateSessionAsync("parent-session");

        var parentThread = (await store.ProjectThreadAsync("parent-session", "main", ThreadProjectionPurpose.ThreadHistory))!;
        parentThread.AddMessage(new ChatMessage(ChatRole.User, "This should not be copied"));
        await AppendMessagesAsync(store, parentThread);

        var context = await CreateFunctionContextAsync(store, "parent-session", "main");
        var subAgent = SubAgent.FromConfig(
            "test/researcher",
            "Researcher",
            "Starts without parent conversation history.",
            MinimalConfig(),
            SubAgentContextPolicy.Fresh);

        var route = await SubAgentRuntime.ResolveInvocationRouteAsync(
            agent, subAgent, context, "fresh-research", CancellationToken.None);

        route.SessionId.Should().Be("parent-session");
        route.ThreadId.Should().StartWith("subagent/researcher/fresh-research/");

        var childThread = await store.ProjectThreadAsync(route.SessionId, route.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        childThread.Should().NotBeNull();
        childThread!.Messages.Should().BeEmpty();
        childThread.Kind.Should().Be(ThreadKind.SubAgent);
        childThread.Metadata.Should().NotContainKey("kind");
    }

    [Fact]
    public async Task IsolatedChildReservation_CanBeOpenedByFileSessionStore()
    {
        var directory = Directory.CreateTempSubdirectory("hpd-isolated-subagent-");
        try
        {
            var store = new FileSessionStore(directory.FullName, TestEventApplication.Codec);
            var parent = await store.CreateSessionAsync("parent-session");
            var parentThread = await store.CreateThreadAsync(parent.Id, "parent-agent", "main");
            var key = new SubAgentCreationKey(
                new ThreadKey(parent.Id, parentThread.Id), "call", CapabilityId.Create("test:explore"));
            var request = new SubAgentCreationRequest
            {
                RoleName = "explore",
                ChildAgentId = "coding/explorer",
                Context = SubAgentCreationContext.Isolated,
                InputFingerprint = "test-input",
                ExecutionPolicy = SubAgentExecutionPolicy.Create(null, MinimalConfig().Clients,
                    new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
                    {
                        [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.ControllerResolved
                    },
                    new AgentSecurityRunConfig(), new NoSubAgentClientPropagation())
            };
            var reservation = await new JournalSubAgentCreationStore(store)
                .TryReserveSubAgentCreationAsync(key, request);
            var route = reservation.Record.ChildThread;
            route.SessionId.Should().NotBe(parent.Id);
            await store.CreateSessionAsync(route.SessionId);
            await store.CreateThreadAsync(route.SessionId, request.ChildAgentId, route.ThreadId);

            var reopened = new FileSessionStore(directory.FullName, TestEventApplication.Codec);
            (await reopened.GetThreadAsync(route)).Should().NotBeNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<Agent> BuildAgentAsync(
        InMemorySessionStore store,
        params IAgentMiddleware[] middlewares)
        => await BuildAgentAsync(store, new FakeChatClient(), middlewares);

    private static async Task<Agent> BuildAgentAsync(
        InMemorySessionStore store,
        FakeChatClient client,
        params IAgentMiddleware[] middlewares)
    {
        var config = MinimalConfig();
        config.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat");
        var builder = new AgentBuilder(config, new TestProviderRegistry(client))
            .WithSessionStore(store);

        foreach (var middleware in middlewares)
            builder.WithMiddleware(middleware);

        return await builder.BuildAsync(CancellationToken.None);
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
        var state = AgentLoopState.InitialSafe([], "run-1", "conversation-1", "ParentAgent");
        var session = (await store.LoadSessionAsync(sessionId))!;
        session.Store = store;
        var thread = (await store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory))!;
        var agentContext = new AgentContext(
            "ParentAgent",
            "conversation-1",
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

        return new FunctionExecutionContext(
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
    [HarnessRunSetting]
    public int MaxItems { get; init; } = 10;
}

public sealed class SubAgentConfiguredHarness(IHarnessConfig<SubAgentHarnessSettings> settings)
{
    [AIFunction]
    public string ReadSubAgentSetting(FunctionExecutionContext context)
        => settings.For(context).MaxItems.ToString();
}
