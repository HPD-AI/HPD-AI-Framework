using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Tests.Infrastructure;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Hosting.Tests.Lifecycle;

public sealed class AgentStreamingServiceTests : IAsyncLifetime
{
    private readonly InMemorySessionStore _sessionStore = new(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
    private readonly InMemoryAgentStore _agentStore = new();
    private readonly FakeChatClient _chatClient = new();
    private readonly HPDAgentHost _sessionManager;
    private readonly AgentStreamingService _service;

    public AgentStreamingServiceTests()
    {
        _sessionManager = TestHosting.Create(_sessionStore, _agentStore, "agent-1", _chatClient);
        _service = new AgentStreamingService(_sessionManager);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _sessionManager.DisposeAsync();

    /// <summary>The hosted runtime's agent for <paramref name="agentId"/>, stored first when the runtime does not know it.</summary>
    private async Task<Agent> ExecutionAgentAsync(string agentId)
    {
        if (await _sessionManager.Runtime.Agents.GetAsync(agentId) is null)
            await _sessionManager.Runtime.Agents.CreateAsync(agentId, new AgentConfig { Name = agentId });
        return await _sessionManager.Runtime.GetAgentAsync(agentId);
    }

    private async Task<ThreadExecutionLease> AcquireExecutionAsync(Agent agent, string sessionId, string threadId)
    {
        var acquired = await ThreadExecutionControllerRegistry.For(_sessionStore).TryAcquireAsync(
            new ThreadExecutionStartRequest(new ThreadKey(sessionId, threadId), Guid.NewGuid().ToString("N"), agent));
        acquired.Acquired.Should().BeTrue();
        return acquired.Lease!;
    }

    [Fact]
    public void ApplyRouteScope_PreservesRunConfigContextProperties()
    {
        var workspaceOverride = new Dictionary<string, object>
        {
            ["version"] = 1,
            ["defaultRootId"] = "default"
        };
        var runConfig = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = "openrouter", Backend = "platform",
                    Authentication = new ApiKeyProviderAuthentication { SecretKey = "openrouter:ApiKey" }
                },
                ModelName = "model-1"
            }) },
            Context = new AgentContextSettingsOverrides
            {
                Properties = System.Collections.Immutable.ImmutableDictionary.CreateRange(new Dictionary<string, object>
                {
                    ["workspace"] = workspaceOverride
                })
            }
        };
        var input = new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "run tests")],
            ClientInputId = "client-input-1",
            AgentId = "client-agent",
            SessionId = "client-session",
            ThreadId = "client-thread",
            ThreadExecutionId = "client-run",
            RunConfig = runConfig
        };

        var scoped = _service.ApplyRouteScope(
            input,
            "route-session",
            "route-thread",
            "route-run");

        var messages = scoped.Should().BeOfType<UserMessagesInputEvent>().Subject;
        messages.AgentId.Should().Be("client-agent");
        messages.SessionId.Should().Be("route-session");
        messages.ThreadId.Should().Be("route-thread");
        messages.ThreadExecutionId.Should().Be("route-run");
        messages.ClientInputId.Should().Be("client-input-1");
        messages.RunConfig.Should().BeSameAs(runConfig);
        messages.RunConfig!.Context!.Properties.Value.Should().ContainKey("workspace");
        messages.RunConfig.Context.Properties.Value!["workspace"].Should().BeSameAs(workspaceOverride);
    }

    [Fact]
    public void ApplyRouteScope_PreservesOperationNotificationRunConfig()
    {
        var runConfig = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = "openrouter", Backend = "platform",
                    Authentication = new ApiKeyProviderAuthentication { SecretKey = "openrouter:ApiKey" }
                },
                ModelName = "model-1"
            }) }
        };
        var input = new AgentOperationNotificationInputEvent(
            [
                new AgentOperationNotification
                {
                    NotificationId = "notification-1",
                    OperationId = "operation-1",
                    Name = "compile",
                    ProviderStatus = "completed",
                    Summary = "Operation completed."
                }
            ])
        {
            ClientInputId = "client-input-1",
            AgentId = "client-agent",
            SessionId = "client-session",
            ThreadId = "client-thread",
            ThreadExecutionId = "client-run",
            RunConfig = runConfig
        };

        var scoped = _service.ApplyRouteScope(
            input,
            "route-session",
            "route-thread",
            "route-run");

        var notification = scoped.Should().BeOfType<AgentOperationNotificationInputEvent>().Subject;
        notification.AgentId.Should().Be("client-agent");
        notification.SessionId.Should().Be("route-session");
        notification.ThreadId.Should().Be("route-thread");
        notification.ThreadExecutionId.Should().Be("route-run");
        notification.ClientInputId.Should().Be("client-input-1");
        notification.RunConfig.Should().BeSameAs(runConfig);
    }

    [Fact]
    public async Task EstimateContextUsageAsync_ReturnsThreadUsageForScopedThread()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-usage");
        await _sessionStore.AppendThreadEventAsync(
            sessionId,
            threadId,
            ThreadEventFactory.ContentAdded(
                sessionId,
                threadId,
                "usage-message",
                new TextContent("12345678"),
                role: ChatRole.User.Value));

        var result = await _service.EstimateContextUsageAsync(
            sessionId,
            threadId,
            new AgentRunConfig());

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.SessionId.Should().Be(sessionId);
        result.Value.ThreadId.Should().Be(threadId);
        result.Value.EffectiveInputTokens.Should().Be(2);
        result.Value.UsageRatio.Should().BeNull();
    }

    [Fact]
    public async Task EstimateContextUsageAsync_MeasuresTheCompactedModelContext_NotTheRemovedHistory()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-usage-compacted");
        foreach (var id in new[] { "old-1", "old-2" })
            await _sessionStore.AppendThreadEventAsync(sessionId, threadId,
                ThreadEventFactory.ContentAdded(sessionId, threadId, id, new TextContent(new string('x', 4000)),
                    role: ChatRole.User.Value));
        await _sessionStore.AppendThreadEventAsync(sessionId, threadId,
            ThreadEventFactory.ThreadHistoryCompactionCheckpoint(sessionId, threadId,
                new ThreadHistoryCompactionCheckpointEvent(
                    "compaction-1",
                    new CompactionPointDescriptor("currentHead"),
                    new CompactionPreservationDescriptor("none"),
                    ["old-1", "old-2"], [], [], [],
                    [new ChatMessage(ChatRole.Assistant, "12345678") { MessageId = "summary-1" }],
                    new CompactionStrategyDescriptor("summarizing"),
                    DateTimeOffset.UtcNow)));

        var result = await _service.EstimateContextUsageAsync(sessionId, threadId, new AgentRunConfig());

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.EstimatedInputTokens.Should().Be(2, "the summary replaced 8000 characters of removed history");
    }

    [Fact]
    public async Task EstimateContextUsageAsync_DeclaredModelLimits_FillWindowAndRatio()
    {
        var store = new InMemorySessionStore(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
        var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithSessionStore(store)
            .WithAgentStore(new InMemoryAgentStore())
            .WithDeclaredModels(models => models.Add(new ModelDescriptor
            {
                Key = new ModelKey("test", "local", "test-model"),
                Limits = new ModelLimits(10_000, 1_000, 500)
            }))
            .AddAgent("agent-1", new AgentConfig { Name = "agent-1", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        await using var host = new HPDAgentHost(runtime);
        var (sessionId, threadId) = await host.CreateSessionAsync("session-usage-window");
        await store.AppendThreadEventAsync(sessionId, threadId,
            ThreadEventFactory.ContentAdded(sessionId, threadId, "m1", new TextContent(new string('x', 400)),
                role: ChatRole.User.Value));

        var result = await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig());

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.ProviderKey.Should().Be("test");
        result.Value.ModelId.Should().Be("test-model");
        result.Value.ContextWindow.Should().Be(10_000);
        result.Value.EffectiveInputTokens.Should().Be(100);
        result.Value.UsageRatio.Should().BeApproximately(0.1, 1e-9);
        result.Value.Source.Should().Be("rough-message-estimate+model-catalog");
    }

    private async Task<(HPDAgentHost Host, InMemorySessionStore Store, string SessionId, string ThreadId)> AnchoredHostAsync(string name, IChatClient? client = null)
    {
        var store = new InMemorySessionStore(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
        var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client ?? new FakeChatClient()))
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithSessionStore(store)
            .WithAgentStore(new InMemoryAgentStore())
            .WithDeclaredModels(models => models.Add(new ModelDescriptor
            {
                Key = new ModelKey("test", "local", "test-model"),
                Limits = new ModelLimits(1_000_000, 200_000, 500)
            }))
            .AddAgent("agent-1", new AgentConfig { Name = "agent-1", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        var (sessionId, threadId) = await host.CreateSessionAsync(name);
        return (host, store, sessionId, threadId);
    }

    private static async Task AppendMessageAsync(
        InMemorySessionStore store, string sessionId, string threadId, string id, int chars, string role) =>
        await store.AppendThreadEventAsync(sessionId, threadId,
            ThreadEventFactory.ContentAdded(sessionId, threadId, id, new TextContent(new string('x', chars)), role: role));

    private static async Task AppendCallAsync(
        InMemorySessionStore store, string sessionId, string threadId, long input, params string[] sentIds)
    {
        var sent = sentIds.Select(id => new ChatMessage(ChatRole.User, "x") { MessageId = id }).ToList();
        await store.AppendThreadEventAsync(sessionId, threadId,
            new AgentTurnFinishedEvent(
                "turn-1", 0, Guid.NewGuid().ToString("N"), null, 1, HPD.Agent.Providers.ProviderClientFamily.Chat,
                ProviderOperationOutcome.Succeeded, new UsageDetails { InputTokenCount = input, OutputTokenCount = 10 },
                "test", "test-model", "r1", ProviderAttemptKind.Initial,
                ContextAnchor.Create(sent, null, null, "test", "test-model"))
            { SessionId = sessionId, ThreadId = threadId });
    }

    private sealed class CountingChatClient(IChatRequestTokenCounter counter) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatRequestTokenCounter) ? counter : null;
        public void Dispose() { }
    }

    private sealed class PerMessageCounter : IChatRequestTokenCounter
    {
        public string CounterId => "per-message/v1";
        public ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<RequestTokenCount?>(new RequestTokenCount(request.Messages.Count * 100L));
    }

    [Fact]
    public async Task EstimateContextUsageAsync_WithAChatClientCounter_CountsTheMessages()
    {
        var (host, store, sessionId, threadId) = await AnchoredHostAsync("session-usage-counted", new CountingChatClient(new PerMessageCounter()));
        await using var _ = host;
        await AppendMessageAsync(store, sessionId, threadId, "m1", 40, ChatRole.User.Value);
        await AppendMessageAsync(store, sessionId, threadId, "m2", 40, ChatRole.Assistant.Value);

        var usage = (await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig())).Value!;

        usage.Confidence.Should().Be(ContextUsageConfidence.Counted);
        usage.EffectiveInputTokens.Should().Be(200);
        usage.EstimatedInputTokens.Should().NotBe(200);
        usage.Source.Should().StartWith("counted-request-tokens");
    }

    [Fact]
    public async Task EstimateContextUsageAsync_AnchoredWithACounter_CountsOnlyTheTail()
    {
        var (host, store, sessionId, threadId) = await AnchoredHostAsync("session-usage-counted-tail", new CountingChatClient(new PerMessageCounter()));
        await using var _ = host;
        await AppendMessageAsync(store, sessionId, threadId, "m1", 400, ChatRole.User.Value);
        await AppendCallAsync(store, sessionId, threadId, 10_000, "m1");
        await AppendMessageAsync(store, sessionId, threadId, "m2", 40, ChatRole.User.Value);

        var usage = (await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig())).Value!;

        usage.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        usage.AnchorInputTokens.Should().Be(10_000);
        usage.TailTokens.Should().Be(100, "the counter sizes the one message after the anchor");
        usage.EffectiveInputTokens.Should().Be(10_100);
    }

    [Fact]
    public async Task EstimateContextUsageAsync_AnchorsOnTheLastReportedInput_AndEstimatesOnlyTheTail()
    {
        var (host, store, sessionId, threadId) = await AnchoredHostAsync("session-usage-anchored");
        await using var _ = host;
        await AppendMessageAsync(store, sessionId, threadId, "m1", 400, ChatRole.User.Value);
        await AppendCallAsync(store, sessionId, threadId, 150_000, "m1");
        await AppendMessageAsync(store, sessionId, threadId, "m2", 8_000, ChatRole.Tool.Value); // 2,000 tokens

        var result = await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig());

        result.Status.Should().Be(AgentServiceStatus.Success);
        var usage = result.Value!;
        usage.LastObservedInputTokens.Should().Be(150_000);
        usage.AnchorInputTokens.Should().Be(150_000);
        usage.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        usage.EffectiveInputTokens.Should().BeInRange(150_000, 155_000);
        usage.TailTokens.Should().Be(usage.EffectiveInputTokens - 150_000);
        usage.IsEstimate.Should().BeTrue("the tail is estimated");
        usage.Source.Should().StartWith("anchored-provider-usage").And.EndWith("+model-catalog");
        usage.UsageRatio.Should().BeApproximately(usage.EffectiveInputTokens!.Value / 200_000d, 1e-9);
    }

    [Fact]
    public async Task EstimateContextUsageAsync_AnchorWithNoTail_IsNotAnEstimate()
    {
        var (host, store, sessionId, threadId) = await AnchoredHostAsync("session-usage-anchored-exact");
        await using var _ = host;
        await AppendMessageAsync(store, sessionId, threadId, "m1", 400, ChatRole.User.Value);
        await AppendCallAsync(store, sessionId, threadId, 12_345, "m1");

        var usage = (await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig())).Value!;

        usage.EffectiveInputTokens.Should().Be(12_345);
        usage.TailTokens.Should().Be(0);
        usage.IsEstimate.Should().BeFalse();
    }

    [Fact]
    public async Task EstimateContextUsageAsync_AfterCompaction_DoesNotUseThePreCompactionAnchor()
    {
        var (host, store, sessionId, threadId) = await AnchoredHostAsync("session-usage-anchor-compacted");
        await using var _ = host;
        foreach (var id in new[] { "old-1", "old-2" })
            await AppendMessageAsync(store, sessionId, threadId, id, 4_000, ChatRole.User.Value);
        await AppendCallAsync(store, sessionId, threadId, 150_000, "old-1", "old-2");
        await store.AppendThreadEventAsync(sessionId, threadId,
            ThreadEventFactory.ThreadHistoryCompactionCheckpoint(sessionId, threadId,
                new ThreadHistoryCompactionCheckpointEvent(
                    "compaction-1",
                    new CompactionPointDescriptor("currentHead"),
                    new CompactionPreservationDescriptor("none"),
                    ["old-1", "old-2"], [], [], [],
                    [new ChatMessage(ChatRole.Assistant, "12345678") { MessageId = "summary-1" }],
                    new CompactionStrategyDescriptor("summarizing"),
                    DateTimeOffset.UtcNow)));

        var usage = (await new AgentStreamingService(host).EstimateContextUsageAsync(
            sessionId, threadId, new AgentRunConfig())).Value!;

        usage.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        usage.AnchorInputTokens.Should().BeNull();
        usage.EffectiveInputTokens.Should().Be(2);
        usage.LastObservedInputTokens.Should().Be(150_000, "the provider's last report is still the last observation");
        usage.IsEstimate.Should().BeTrue();
        usage.Source.Should().StartWith("rough-message-estimate");
    }

    [Fact]
    public async Task EstimateContextUsageAsync_ModelLookupFailure_DoesNotFailTheEndpoint()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-usage-lookup");
        await _sessionStore.AppendThreadEventAsync(sessionId, threadId,
            ThreadEventFactory.ContentAdded(sessionId, threadId, "m1", new TextContent("12345678"),
                role: ChatRole.User.Value));
        // A chat client the run config names but the runtime cannot build.
        var run = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "no-such-provider", Backend = "platform" },
                ModelName = "model-1"
            }) }
        };

        var result = await _service.EstimateContextUsageAsync(sessionId, threadId, run);

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.EffectiveInputTokens.Should().Be(2);
        result.Value.ContextWindow.Should().BeNull();
        result.Value.UsageRatio.Should().BeNull();
        result.Value.Source.Should().StartWith("rough-message-estimate; ");
    }

    [Fact]
    public async Task GetThreadStateAsync_DoesNotReviveAnUnownedHistoricalRun()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-orphaned-run");
        await _sessionStore.AppendThreadEventAsync(
            sessionId,
            threadId,
            new ThreadExecutionStartedEvent("orphaned-run", "agent-1", DateTimeOffset.UtcNow)
            {
                SessionId = sessionId,
                ThreadId = threadId
            });

        var result = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.ActiveExecution.Should().BeNull();
        result.Value.ObservedCursor.Should().Be(new ThreadJournalCursor(3));

        var repeated = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));

        repeated.Value!.ObservedCursor.Should().Be(new ThreadJournalCursor(3),
            "recovery must not append a second terminal fact");
    }

    [Fact]
    public async Task GetThreadStateAsync_ReportsTheActiveExecutionOfWhicheverAgentRuns()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-other-agent");
        var otherAgent = await ExecutionAgentAsync("agent-2");
        var lease = await AcquireExecutionAsync(otherAgent, sessionId, threadId);

        var result = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.ActiveExecution.Should().NotBeNull(
            "a thread is busy while any agent runs on it, not only the default agent");
        result.Value.ActiveExecution!.AgentId.Should().Be("agent-2");

        await ThreadExecutionControllerRegistry.For(_sessionStore).ReleaseAsync(
            lease,
            new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
    }

    [Fact]
    public async Task GetThreadStateAsync_DoesNotFinalizeALiveControlledChildExecution()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-live-child");
        var route = new ThreadKey(sessionId, threadId);
var childAgent = await ExecutionAgentAsync("child-agent");
        var controller = ThreadExecutionControllerRegistry.For(_sessionStore);
        var acquired = await controller.TryAcquireAsync(
            new ThreadExecutionStartRequest(route, "child-run-1", childAgent));
        acquired.Acquired.Should().BeTrue();

        var before = await _sessionStore.CollectThreadEventsAsync(route);

        var result = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));
        result.Status.Should().Be(AgentServiceStatus.Success);
        var afterFirst = await _sessionStore.CollectThreadEventsAsync(route);
        afterFirst.Should().HaveSameCount(before,
            "a live child must not be finalized as HostExecutionLost by state reconciliation");
        afterFirst.OfType<ThreadExecutionFinishedEvent>().Should().BeEmpty();

        var repeated = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));
        repeated.Status.Should().Be(AgentServiceStatus.Success);
        var afterSecond = await _sessionStore.CollectThreadEventsAsync(route);
        afterSecond.Should().HaveSameCount(afterFirst,
            "repeated reconciliation while the child is live must not append a second terminal fact");

        await controller.ReleaseAsync(
            acquired.Lease!,
            new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
    }

    [Fact]
    public async Task GetThreadStateAsync_ProjectsPendingRequestsFromDurableJournal()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-pending-request");
        var stored = await _sessionManager.CreateDefinitionAsync(
            new AgentConfig
            {
                Name = "agent-1",
                MaxAgenticIterations = 1,
                Clients = new AgentClientsConfig
                {
                    Chat = new ChatClientConfig
                    {
                        Provider = TestAgentFactory.TestSelection(),
                        ModelName = "test-model"
                    }
                }
            });
        var executionAgent = await ExecutionAgentAsync(stored.Id);
        var execution = await AcquireExecutionAsync(executionAgent, sessionId, threadId);
        var request = new PermissionRequestEvent(
            "permission-1",
            "call-1",
            "test",
            HPD.Agent.Permissions.PermissionDomains.ToolExecution,
            null,
            null,
            null,
            null,
            null,
            [
                new HPD.Agent.Permissions.PermissionChoice(
                    "allow_once",
                    "Allow once",
                    HPD.Agent.Permissions.PermissionDecisionKind.Allow)
            ])
        {
            SessionId = sessionId,
            ThreadId = threadId,
            ThreadExecutionId = execution.ThreadExecutionId
        };
        await _sessionStore.AppendThreadEventsAsync(
            new ThreadKey(sessionId, threadId),
            [request]);

        var result = await _service.GetThreadStateAsync(new ThreadKey(sessionId, threadId));

        var pending = result.Value!.PendingRequests.Should().ContainSingle().Subject;
        pending.Request.Should().BeOfType<PermissionRequestEvent>();
        pending.Request.ThreadExecutionId.Should().Be(execution.ThreadExecutionId);
        pending.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        await ThreadExecutionControllerRegistry.For(_sessionStore).ReleaseAsync(
            execution, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Succeeded));
    }

    private static PermissionRequestEvent PermissionRequest(string requestId, ThreadKey thread, string threadExecutionId) =>
        new(
            requestId,
            "call-" + requestId,
            "test",
            HPD.Agent.Permissions.PermissionDomains.ToolExecution,
            null,
            null,
            null,
            null,
            null,
            [
                new HPD.Agent.Permissions.PermissionChoice(
                    "allow_once",
                    "Allow once",
                    HPD.Agent.Permissions.PermissionDecisionKind.Allow)
            ])
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            ThreadExecutionId = threadExecutionId
        };

    [Fact]
    public async Task GetThreadStateAsync_WithAHierarchy_RestoresEachObservedThreadsRequestWithItsThread()
    {
        var (sessionId, firstThreadId) = await _sessionManager.CreateSessionAsync("session-hierarchy-requests");
        var main = new ThreadKey(sessionId, firstThreadId);
        var runtime = _sessionManager.Runtime;
        var child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);
        var grandchild = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "grandchild", parent: child)).ThreadId);
        var sibling = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "sibling")).ThreadId);
        var agent = await ExecutionAgentAsync("agent-2");
        var leases = new List<ThreadExecutionLease>();
        foreach (var thread in new[] { main, child, grandchild, sibling })
        {
            var lease = await AcquireExecutionAsync(agent, thread.SessionId, thread.ThreadId);
            leases.Add(lease);
            await _sessionStore.AppendThreadEventsAsync(
                thread, [PermissionRequest("permission-" + thread.ThreadId, thread, lease.ThreadExecutionId)]);
        }

        try
        {
            var exact = await _service.GetThreadStateAsync(main);
            exact.Value!.PendingRequests.Should().ContainSingle().Which.Thread.Should().Be(main);

            var observed = await _service.GetThreadStateAsync(main, AgentEventHierarchy.ThreadAndDescendants);
            observed.Status.Should().Be(AgentServiceStatus.Success);
            observed.Value!.ActiveExecution!.ThreadExecutionId.Should().Be(leases[0].ThreadExecutionId,
                "the head and active execution stay the anchor's");
            observed.Value.PendingRequests
                .Select(pending => (pending.Thread, ((IAgentRequestEvent)pending.Request).RequestId))
                .Should().BeEquivalentTo(new[]
                {
                    (main, "permission-" + main.ThreadId),
                    (child, "permission-child"),
                    (grandchild, "permission-grandchild")
                }, "a sibling branch is not observed");

            var children = await _service.GetThreadStateAsync(main, AgentEventHierarchy.DirectChildren);
            children.Value!.PendingRequests.Select(pending => pending.Thread).Should().Equal(child);
        }
        finally
        {
            foreach (var lease in leases)
                await ThreadExecutionControllerRegistry.For(_sessionStore).ReleaseAsync(
                    lease, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
        }
    }

    [Fact]
    public async Task GetThreadStateAsync_RejectsUnknownHierarchyAndIncompleteKey()
    {
        (await _service.GetThreadStateAsync(new ThreadKey("session", "thread"), (AgentEventHierarchy)99))
            .ErrorCode.Should().Be("InvalidEventHierarchy");
        (await _service.GetThreadStateAsync(new ThreadKey("session", " ")))
            .ErrorCode.Should().Be("InvalidThreadKey");
    }

    [Fact]
    public async Task GetThreadStateAsync_OfAMissingThreadIsNotFound()
    {
        var (sessionId, _) = await _sessionManager.CreateSessionAsync("session-state-missing");

        (await _service.GetThreadStateAsync(new ThreadKey(sessionId, "missing"), AgentEventHierarchy.ThreadAndDescendants))
            .Status.Should().Be(AgentServiceStatus.NotFound);
    }

    [Fact]
    public async Task SubmitInputAsync_CancelNamingNoTarget_OnAnIdleThreadAnswersNoActiveExecution()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-cancel-idle");

        var result = await _service.SubmitInputAsync(sessionId, threadId, new CancelInputEvent { Reason = "stop" });

        result.Status.Should().Be(AgentServiceStatus.Success, result.ErrorMessage);
        result.Value!.Admission.Should().BeOfType<AgentAdmission.NoExecution>();
        result.Value.Result.Should().BeOfType<AgentInputResult.Control>()
            .Which.Disposition.Should().Be(AgentInputDisposition.NoActiveExecution);
    }

    [Fact]
    public async Task SubmitInputAsync_CancelNamingNoTarget_TargetsTheExecutionRunningWhenItFirstArrived()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-cancel-retry");
        var agent = await ExecutionAgentAsync("agent-2");
        var controller = ThreadExecutionControllerRegistry.For(_sessionStore);
        var first = await AcquireExecutionAsync(agent, sessionId, threadId);
        var cancel = new CancelInputEvent { ClientInputId = "stop-1", Reason = "user pressed stop" };

        var cancelled = await _service.SubmitInputAsync(sessionId, threadId, cancel);

        cancelled.Status.Should().Be(AgentServiceStatus.Success, cancelled.ErrorMessage);
        cancelled.Value!.Result.Should().BeOfType<AgentInputResult.Control>()
            .Which.ThreadExecutionId.Should().Be(first.ThreadExecutionId);

        await controller.ReleaseAsync(first, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
        var second = await AcquireExecutionAsync(agent, sessionId, threadId);
        try
        {
            var retried = await _service.SubmitInputAsync(sessionId, threadId, cancel);

            retried.Value!.Result.Should().BeOfType<AgentInputResult.Control>()
                .Which.ThreadExecutionId.Should().Be(first.ThreadExecutionId,
                    "a retried cancel never reaches an execution that started after it first arrived");

            var fresh = await _service.SubmitInputAsync(sessionId, threadId, new CancelInputEvent { Reason = "again" });
            fresh.Value!.Result.Should().BeOfType<AgentInputResult.Control>()
                .Which.ThreadExecutionId.Should().Be(second.ThreadExecutionId);
        }
        finally
        {
            await controller.ReleaseAsync(second, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
        }
    }

    [Fact]
    public async Task SubmitInputAsync_CancelNamingBothTargets_IsRefused()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-cancel-both");

        var result = await _service.SubmitInputAsync(sessionId, threadId, new CancelInputEvent
        {
            ThreadExecutionId = "execution",
            OperationId = "operation"
        });

        result.Status.Should().Be(AgentServiceStatus.ValidationError);
        result.ErrorCode.Should().Be("CancelTargetAmbiguous");
    }

    [Fact]
    public async Task SubmitInputAsync_CancelOfAnOperationNotOnTheThread_IsNotFound()
    {
        var (sessionId, threadId) = await _sessionManager.CreateSessionAsync("session-cancel-operation");

        var result = await _service.SubmitInputAsync(sessionId, threadId, new CancelInputEvent { OperationId = "elsewhere" });

        result.Status.Should().Be(AgentServiceStatus.NotFound);
    }

    [Fact]
    public async Task ObserveThreadEventsAsync_RejectsUnknownHierarchyBeforeInstallingInbox()
    {
        var result = await _service.ObserveThreadEventsAsync(
            new ThreadKey("session", "thread"),
            (AgentEventHierarchy)99);

        result.Status.Should().Be(AgentServiceStatus.ValidationError);
        result.ErrorCode.Should().Be("InvalidEventHierarchy");
    }

    [Theory]
    [InlineData("", "thread")]
    [InlineData("session", " ")]
    public async Task ObserveThreadEventsAsync_RejectsIncompleteThreadKey(string sessionId, string threadId)
    {
        var result = await _service.ObserveThreadEventsAsync(
            new ThreadKey(sessionId, threadId));

        result.Status.Should().Be(AgentServiceStatus.ValidationError);
        result.ErrorCode.Should().Be("InvalidThreadKey");
    }
}
