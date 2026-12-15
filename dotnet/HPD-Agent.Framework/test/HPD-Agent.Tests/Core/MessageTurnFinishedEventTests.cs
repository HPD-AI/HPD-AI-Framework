using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// Tests for the immutable per-operation message-turn usage summary.
/// </summary>
public class MessageTurnFinishedEventTests : AgentTestBase
{
    // ── 1.1  Record construction ───────────────────────────────────────────────

    [Fact]
    public void MessageTurnFinishedEvent_Usage_IsRequiredAndCanBeEmpty()
    {
        var evt = new MessageTurnFinishedEvent(
            MessageTurnId: "t1",
            AgentId: "agent-1",
            AgentName: "Agent",
            Duration: TimeSpan.Zero,
            Usage: MessageTurnUsageSummary.Empty);

        evt.Usage.Operations.Should().BeEmpty();
    }

    // ── 1.2  Property round-trip ───────────────────────────────────────────────

    [Fact]
    public void MessageTurnFinishedEvent_Usage_CanBeProvided()
    {
        var usage = new UsageDetails
        {
            InputTokenCount = 100,
            OutputTokenCount = 50
        };

        var evt = new MessageTurnFinishedEvent(
            MessageTurnId: "t1",
            AgentId: "agent-1",
            AgentName: "Agent",
            Duration: TimeSpan.FromSeconds(1),
            Usage: Summary(usage));

        evt.Usage.Operations.Should().ContainSingle();
        evt.Usage.Operations[0].Usage!.InputTokenCount.Should().Be(100);
        evt.Usage.Operations[0].Usage!.OutputTokenCount.Should().Be(50);
    }

    // ── 1.3  Integration: agent emits Usage from state.AccumulatedUsage ────────

    [Fact]
    public async Task Agent_Emits_MessageTurnFinishedEvent_With_AccumulatedUsage()
    {
        // Arrange: a chat client that reports token usage on every response
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("Hello!", inputTokens: 10, outputTokens: 5);

        var agent = CreatePersistentAgent(fakeClient);

        // Act
        var events = new List<AgentEvent>();
        var gate = new object();
        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            lock (gate)
                events.Add(evt);
            return ValueTask.CompletedTask;
        });
        await RunPersistedAsync(agent, "hi");
        await WaitForAsync(() =>
        {
            lock (gate)
                return events.OfType<MessageTurnFinishedEvent>().Any();
        });

        // Assert
        MessageTurnFinishedEvent? finished;
        lock (gate)
            finished = events.OfType<MessageTurnFinishedEvent>().SingleOrDefault();

        finished.Should().NotBeNull("agent must emit exactly one MessageTurnFinishedEvent");
        finished!.Usage.Operations.Should().ContainSingle();
        finished.Usage.Operations[0].Usage!.InputTokenCount.Should().BeGreaterThan(0);
        finished.Usage.Operations[0].Usage!.OutputTokenCount.Should().BeGreaterThan(0);

        AgentTurnFinishedEvent? modelCall;
        lock (gate)
            modelCall = events.OfType<AgentTurnFinishedEvent>().SingleOrDefault();

        modelCall.Should().NotBeNull();
        modelCall!.Usage.Should().NotBeNull();
        modelCall.Usage!.InputTokenCount.Should().Be(10);
        modelCall.Usage.OutputTokenCount.Should().Be(5);
        modelCall.ProviderKey.Should().Be("test");
        modelCall.ModelId.Should().Be("fake-model");
        modelCall.ResponseId.Should().Be("response-1");
    }

    [Fact]
    public async Task AfterMessageTurn_FinalizesBeforeSuccessTerminalAndCompletion()
    {
        var order = new ConcurrentQueue<string>();
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        var agent = CreateAgentWithMiddlewares(client: fakeClient, middlewares: [new FinalizationOrderMiddleware(order)]);
        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            if (evt is MessageTurnFinishedEvent) order.Enqueue("finished");
            if (evt is AgentCompletionEvent) order.Enqueue("completion");
            return ValueTask.CompletedTask;
        });

        await agent.RunAsync("hi", cancellationToken: TestCancellationToken);

        var ordered = order.ToArray();
        Assert.True(Array.IndexOf(ordered, "after") < Array.IndexOf(ordered, "finished"));
        Assert.True(Array.IndexOf(ordered, "finished") < Array.IndexOf(ordered, "completion"));
        Assert.Equal(1, ordered.Count(item => item == "after"));
    }

    [Fact]
    public async Task AfterMessageTurnFailure_EmitsErrorWithoutSuccessTerminal()
    {
        var events = new ConcurrentQueue<AgentEvent>();
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        var agent = CreateAgentWithMiddlewares(client: fakeClient, middlewares: [new FailingFinalizationMiddleware()]);
        using var subscription = agent.Subscribe<AgentEvent>(evt => { events.Enqueue(evt); return ValueTask.CompletedTask; });

        await Assert.ThrowsAnyAsync<Exception>(async () => await agent.RunAsync("hi", cancellationToken: TestCancellationToken));

        Assert.Contains(events, evt => evt is MessageTurnErrorEvent);
        Assert.DoesNotContain(events, evt => evt is MessageTurnFinishedEvent or AgentCompletionEvent);
    }

    [Fact]
    public async Task FinalizerProviderAttempt_IsIncludedInSuccessfulTerminalUsage()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        fakeClient.EnqueueResponse("finalized", 5, 4);
        var agent = CreateAgentWithMiddlewares(client: fakeClient, middlewares: [new ProviderCallingFinalizer(false)]);

        var result = await agent.RunAsync("hi", cancellationToken: TestCancellationToken);

        Assert.Contains(result.Finished!.Usage.Operations, operation => operation.OperationKind == ProviderOperationKind.TextToSpeech);
        Assert.Contains(result.Finished.Usage.Operations, operation => operation.OperationKind == ProviderOperationKind.ChatModelResponse);
    }

    [Fact]
    public async Task FinalizerProviderAttempt_IsIncludedInErrorTerminalUsage()
    {
        var events = new ConcurrentQueue<AgentEvent>();
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        fakeClient.EnqueueResponse("finalized", 5, 4);
        var agent = CreateAgentWithMiddlewares(client: fakeClient, middlewares: [new ProviderCallingFinalizer(true)]);
        using var subscription = agent.Subscribe<AgentEvent>(evt => { events.Enqueue(evt); return ValueTask.CompletedTask; });

        await Assert.ThrowsAnyAsync<Exception>(async () => await agent.RunAsync("hi", cancellationToken: TestCancellationToken));

        await WaitForAsync(() => events.OfType<MessageTurnErrorEvent>().Any());
        var usage = Assert.Single(events.OfType<MessageTurnErrorEvent>()).Usage;
        Assert.Contains(usage.Operations, operation => operation.OperationKind == ProviderOperationKind.TextToSpeech);
        Assert.Contains(usage.Operations, operation => operation.OperationKind == ProviderOperationKind.ChatModelResponse);
    }

    [Fact]
    public async Task FinalizerReplacementAndAssistantAppend_RoundTripThroughThreadJournal()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var config = DefaultConfig();
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("secret", 3, 2);
        var agent = CreateAgentWithMiddlewaresAndSessionStore(
            config, store, fakeClient, [new HistoryFinalizerMiddleware()]);
        var first = (await agent.CreateSessionAsync("session-finalize", cancellationToken: TestCancellationToken)).Key;

        await agent.RunAsync("hi", first.SessionId, first.ThreadId, cancellationToken: TestCancellationToken);
        var events = await store.CollectThreadEventsAsync(first.SessionId, first.ThreadId, TestCancellationToken);
        var replacement = Assert.Single(events!.OfType<ThreadMessageReplacedEvent>());
        Assert.Contains(events.OfType<TextMessageStartEvent>(), start => start.MessageId == replacement.MessageId);
        var projected = await store.ProjectThreadAsync(
            first.SessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory, TestCancellationToken);

        Assert.Contains(events!, evt => evt is ThreadMessageReplacedEvent);
        Assert.Contains(projected!.Messages, message => message.Text == "redacted");
        Assert.Contains(projected.Messages, message => message.Text == "finalizer note");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizerCannotRemoveOrReorderCommittedMessages(bool reorder)
    {
        var events = new ConcurrentQueue<AgentEvent>();
        var config = DefaultConfig();
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        var agent = CreateAgentWithMiddlewaresAndSessionStore(
            config, store, fakeClient, [new InvalidHistoryFinalizer(reorder)]);
        var first = (await agent.CreateSessionAsync("session-invalid-history", cancellationToken: TestCancellationToken)).Key;
        using var subscription = agent.Subscribe<AgentEvent>(evt => { events.Enqueue(evt); return ValueTask.CompletedTask; });

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await agent.RunAsync("hi", first.SessionId, first.ThreadId, cancellationToken: TestCancellationToken));

        Assert.Contains(events, evt => evt is MessageTurnErrorEvent);
        Assert.DoesNotContain(events, evt => evt is MessageTurnFinishedEvent or AgentCompletionEvent);
    }

    [Fact]
    public async Task ReconciliationFailureSuppressesSuccessTerminal()
    {
        var events = new ConcurrentQueue<AgentEvent>();
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var config = DefaultConfig();
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("secret", 3, 2);
        var agent = CreateAgentWithMiddlewaresAndSessionStore(
            config, store, fakeClient, [new DuplicateIdentityFinalizer()]);
        var first = (await agent.CreateSessionAsync("session-reconcile-failure", cancellationToken: TestCancellationToken)).Key;
        using var subscription = agent.Subscribe<AgentEvent>(evt => { events.Enqueue(evt); return ValueTask.CompletedTask; });

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await agent.RunAsync(
            "hi", first.SessionId, first.ThreadId, cancellationToken: TestCancellationToken));

        Assert.Contains(events, evt => evt is MessageTurnErrorEvent);
        Assert.DoesNotContain(events, evt => evt is MessageTurnFinishedEvent or AgentCompletionEvent);
    }

    [Fact]
    public async Task FinalMiddlewareStateIsSynchronizedIntoTerminalEvent()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("done", 3, 2);
        var agent = CreateAgentWithMiddlewares(client: fakeClient, middlewares: [new FinalStateMiddleware()]);

        var result = await agent.RunAsync("hi", cancellationToken: TestCancellationToken);

        Assert.Equal(42, result.Finished!.Iteration);
    }

    [Fact]
    public async Task Unsessioned_accounted_turn_runs_in_a_created_session()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueResponse("Hello!", inputTokens: 10, outputTokens: 5);
        var agent = CreateAgent(client: fakeClient);
        var result = await agent.RunAsync("hi", cancellationToken: TestCancellationToken);

        // The run created a session and ran on its first thread, which has a generated id.
        result.Thread.Should().NotBeNull();
        result.Thread!.Value.SessionId.Should().NotBeNullOrWhiteSpace();
        result.Thread!.Value.ThreadId.Should().NotBeNullOrWhiteSpace().And.NotBe("main");

        var attempt = result.Events.OfType<AgentTurnFinishedEvent>().Should().ContainSingle().Subject;
        attempt.ThreadSequenceNumber.Should().BeGreaterThan(0);
        result.Finished!.Usage.Operations.Should().ContainSingle()
            .Which.ThreadSequenceNumber.Should().Be(attempt.ThreadSequenceNumber);
    }

    [Fact]
    public async Task Agent_Accounts_Every_Model_Call_In_A_Tool_Loop()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueToolCall("get_weather", "call-1", inputTokens: 10, outputTokens: 2,
            additionalCounts: new Dictionary<string, long> { ["provider_units"] = 3 });
        fakeClient.EnqueueResponse("Sunny", inputTokens: 20, outputTokens: 4,
            additionalCounts: new Dictionary<string, long> { ["provider_units"] = 5 });

        var weather = AIFunctionFactory.Create(
            () => "Sunny",
            name: "get_weather");
        var agent = CreatePersistentAgent(fakeClient, weather);

        var result = await RunPersistedAsync(agent, "weather");

        var calls = result.Events.OfType<AgentTurnFinishedEvent>().ToList();
        calls.Should().HaveCount(2);
        calls[0].Usage!.InputTokenCount.Should().Be(10);
        calls[0].Usage!.OutputTokenCount.Should().Be(2);
        calls[1].Usage!.InputTokenCount.Should().Be(20);
        calls[1].Usage!.OutputTokenCount.Should().Be(4);

        result.Finished!.Usage.Operations.Should().HaveCount(2);
        var aggregate = result.Finished.Usage.AggregateCompatibleUsage(ProviderClientFamily.Chat)!;
        aggregate.InputTokenCount.Should().Be(30);
        aggregate.OutputTokenCount.Should().Be(6);
        aggregate.AdditionalCounts!["provider_units"].Should().Be(8);
    }

    [Fact]
    public async Task Agent_Preserves_Reported_Usage_When_Another_Call_Has_None()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueToolCallWithoutUsage("get_weather", "call-1");
        fakeClient.EnqueueResponse("Sunny", inputTokens: 20, outputTokens: 4);

        var weather = AIFunctionFactory.Create(() => "Sunny", name: "get_weather");
        var agent = CreatePersistentAgent(fakeClient, weather);

        var result = await RunPersistedAsync(agent, "weather");

        var calls = result.Events.OfType<AgentTurnFinishedEvent>().ToList();
        calls.Should().HaveCount(2);
        calls[0].Usage.Should().BeNull();
        calls[1].Usage!.InputTokenCount.Should().Be(20);
        result.Finished!.Usage.Operations.Should().HaveCount(2);
        result.Finished.Usage.Operations[0].Usage.Should().BeNull();
        result.Finished.Usage.Operations[1].Usage!.InputTokenCount.Should().Be(20);
    }

    // ── 1.4  Integration: no tokens reported → Usage is null (no crash) ────────

    [Fact]
    public async Task Agent_Emits_MessageTurnFinishedEvent_Usage_Null_When_NoTokensReported()
    {
        // Arrange: standard FakeChatClient returns no UsageDetails
        var fakeClient = new FakeChatClient();
        fakeClient.EnqueueTextResponse("Hello!");

        var agent = CreatePersistentAgent(fakeClient);

        // Act
        var events = new List<AgentEvent>();
        var gate = new object();
        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            lock (gate)
                events.Add(evt);
            return ValueTask.CompletedTask;
        });
        await RunPersistedAsync(agent, "hi");
        await WaitForAsync(() =>
        {
            lock (gate)
                return events.OfType<MessageTurnFinishedEvent>().Any();
        });

        // Assert: the missing-usage attempt is retained rather than erased.
        MessageTurnFinishedEvent? finished;
        lock (gate)
            finished = events.OfType<MessageTurnFinishedEvent>().SingleOrDefault();

        finished.Should().NotBeNull();
        finished!.Usage.Operations.Should().ContainSingle();
        finished.Usage.Operations[0].Usage.Should().BeNull();

        finished.Should().NotBeNull();
        // Usage being null is fine — the guard in MetricsObserver handles this
        // We just verify no exception was thrown (the test completing is the assertion)
    }

    [Fact]
    public async Task Agent_Emits_Failed_Attempt_And_Error_Summary_When_Dispatched_Model_Fails()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueFailure(new HttpRequestException("provider failed"));
        var agent = CreatePersistentAgent(fakeClient);
        var events = new ConcurrentQueue<AgentEvent>();
        using var subscription = agent.Subscribe<AgentEvent>(events.Enqueue);

        Func<Task> action = async () => await RunPersistedAsync(agent, "hi");

        await action.Should().ThrowAsync<Exception>();
        var attempts = events.OfType<AgentTurnFinishedEvent>().ToArray();
        attempts.Should().NotBeEmpty();
        attempts.Should().OnlyContain(attempt => attempt.Outcome == ProviderOperationOutcome.Failed && attempt.Usage == null);
        attempts.Should().OnlyContain(attempt => attempt.ThreadSequenceNumber > 0,
            $"observed sequences were {string.Join(",", attempts.Select(attempt => attempt.ThreadSequenceNumber))}");
        attempts.Select(attempt => attempt.ProviderAttemptId).Should().OnlyHaveUniqueItems();
        attempts.Select(attempt => attempt.ProviderRequestId).Distinct().Should().ContainSingle();
        var terminal = events.OfType<MessageTurnErrorEvent>().Should().ContainSingle().Subject;
        terminal.Usage.Operations.Should().HaveCount(attempts.Length);
    }

    [Fact]
    public async Task Agent_Emits_Cancelled_Attempt_And_Error_Summary_When_Dispatched_Model_IsCancelled()
    {
        var fakeClient = new FakeChatClientWithUsage();
        fakeClient.EnqueueFailure(new OperationCanceledException("provider cancelled"), repeat: 4);
        var agent = CreatePersistentAgent(fakeClient);
        var events = new ConcurrentQueue<AgentEvent>();
        using var subscription = agent.Subscribe<AgentEvent>(events.Enqueue);

        Func<Task> action = async () => await RunPersistedAsync(agent, "hi");

        await action.Should().ThrowAsync<Exception>();
        var attempts = events.OfType<AgentTurnFinishedEvent>().ToArray();
        attempts.Should().NotBeEmpty();
        attempts.Should().OnlyContain(attempt => attempt.Outcome == ProviderOperationOutcome.Cancelled);
        var terminal = events.OfType<MessageTurnErrorEvent>().Should().ContainSingle().Subject;
        terminal.Usage.Operations.Select(item => item.ProviderAttemptId)
            .Should().BeEquivalentTo(attempts.Select(attempt => attempt.ProviderAttemptId));
    }

    private async Task<(InMemorySessionStore Store, ThreadKey Key, AgentTurnResult Result)> RunToolLoopAsync()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var client = new FakeChatClientWithUsage();
        client.EnqueueToolCall("get_weather", "call-1", inputTokens: 1_000, outputTokens: 20);
        client.EnqueueResponse("Sunny", inputTokens: 1_100, outputTokens: 4);
        var weather = AIFunctionFactory.Create(() => "Sunny", name: "get_weather");
        var agent = CreateAgentWithSessionStore(DefaultConfig(), store, client, tools: [weather]);
        var key = (await agent.CreateSessionAsync("anchor-session", cancellationToken: TestCancellationToken)).Key;
        var result = await agent.RunAsync("weather?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        return (store, key, result);
    }

    // ── Context anchors (proposal 059) ─────────────────────────────────────────

    // 059: a measurement inside a run takes the anchor from the loop's own finished calls, not from the journal commit
    // of the call before it; the first iteration of a later run takes the thread's last committed anchor.
    [Fact]
    public async Task InRunAnchor_IsTheCallBeforeTheIteration_AndAnAnchorSurvivesIntoTheNextRun()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var client = new FakeChatClientWithUsage();
        client.EnqueueToolCall("get_weather", "call-1", inputTokens: 1_000, outputTokens: 20);
        client.EnqueueResponse("Sunny", inputTokens: 1_100, outputTokens: 4);
        client.EnqueueResponse("Still sunny", inputTokens: 1_200, outputTokens: 4);
        var probe = new AnchorProbeMiddleware();
        var weather = AIFunctionFactory.Create(() => "Sunny", name: "get_weather");
        var agent = CreateAgentWithMiddlewaresAndSessionStore(
            DefaultConfig(), store, client, [probe], tools: [weather]);
        var key = (await agent.CreateSessionAsync("probe-session", cancellationToken: TestCancellationToken)).Key;

        await agent.RunAsync("weather?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        await agent.RunAsync("and now?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);

        probe.Seen.Should().HaveCount(3);
        probe.Seen[0].Should().BeNull("a new thread has no anchor");
        probe.Seen[1]!.Usage!.InputTokenCount.Should().Be(1_000, "iteration 1 anchors on iteration 0's call");
        probe.Seen[2]!.Usage!.InputTokenCount.Should().Be(1_100, "the second run starts from the first run's last committed anchor");
        probe.Measured.Select(static m => m!.Confidence).Should().Equal(
            ContextUsageConfidence.Estimated, ContextUsageConfidence.Anchored, ContextUsageConfidence.Anchored);
        probe.Measured[1]!.EstimatedNextInputTokens.Should().BeGreaterThanOrEqualTo(1_000);
    }

    private sealed class AnchorProbeMiddleware : IAgentMiddleware
    {
        public List<AgentTurnFinishedEvent?> Seen { get; } = [];
        public List<ContextMeasurement?> Measured { get; } = [];

        public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            var anchor = await context.Base.ResolveLatestAnchorAsync(cancellationToken);
            Seen.Add(anchor);
            var identity = context.Base.EffectiveChatClient?.ExecutionIdentity ?? context.ClientSet?.GetExecutionIdentity(ProviderClientFamily.Chat);
            Measured.Add(ContextMeasurer.Measure(anchor, new ContextMeasurementRequest(
                context.Messages, identity?.ProviderKey, context.Options.ModelId ?? identity?.ModelName,
                context.Options.Instructions ?? "", context.Options.Tools?.ToList() ?? [])));
        }
    }

    [Fact]
    public async Task SucceededChatCalls_RecordAnAnchorOfTheirRequest()
    {
        var (_, _, result) = await RunToolLoopAsync();

        var calls = result.Events.OfType<AgentTurnFinishedEvent>().OrderBy(static e => e.Iteration).ToList();
        calls.Should().HaveCount(2);
        calls.Should().OnlyContain(static c => c.Anchor != null);
        calls[0].Anchor!.MessageCount.Should().BeGreaterThan(0);
        calls[1].Anchor!.MessageCount.Should().BeGreaterThan(calls[0].Anchor!.MessageCount,
            "the second request also carries the first call's reply and the tool result");
        calls[0].Anchor!.ToolSchemaEstimate.Should().BeGreaterThan(0, "the visible tool is part of the request");
        calls[0].Anchor!.ToolSetFingerprint.Should().Be(calls[1].Anchor!.ToolSetFingerprint);
        calls[0].Anchor!.MessagePrefixFingerprint.Should().NotBe(calls[1].Anchor!.MessagePrefixFingerprint);
        calls[0].Anchor!.EstimatorVersion.Should().Be(ChatRequestTokenEstimator.FallbackVersion);
        calls[0].Anchor!.ProviderKey.Should().Be("test");
        calls[0].Anchor!.ModelId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task TheAnchorIsDurable_AndMeasuresTheNextRequestAfterRestart()
    {
        var (store, key, _) = await RunToolLoopAsync();

        // A new process reads only the journal: the latest anchor and the model-context projection.
        var events = await store.CollectThreadEventsAsync(key, TestCancellationToken);
        var latest = ContextMeasurer.FindLatestAnchor(events!);
        var thread = await store.ProjectThreadAsync(
            key.SessionId, key.ThreadId, ThreadProjectionPurpose.ModelContext, TestCancellationToken);

        latest.Should().NotBeNull();
        latest!.Usage!.InputTokenCount.Should().Be(1_100);
        var measurement = ContextMeasurer.Measure(
            latest, new ContextMeasurementRequest(thread!.Messages, latest.Anchor!.ProviderKey, latest.Anchor.ModelId));

        measurement.Confidence.Should().Be(ContextUsageConfidence.Anchored,
            "the loop's request message identities match the journal's projection");
        measurement.AnchorInputTokens.Should().Be(1_100);
        measurement.EstimatedNextInputTokens.Should().BeInRange(1_100, 1_200);
    }

    [Fact]
    public async Task FailedCalls_RecordNoAnchor()
    {
        var client = new FakeChatClientWithUsage();
        client.EnqueueFailure(new HttpRequestException("provider failed"));
        var agent = CreateAgentWithSessionStore(
            DefaultConfig(), new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec), client);
        var key = (await agent.CreateSessionAsync("anchor-failed", cancellationToken: TestCancellationToken)).Key;
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();
        using var subscription = agent.Subscribe<AgentEvent>(events.Enqueue);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await agent.RunAsync("hi", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken));

        var attempts = events.OfType<AgentTurnFinishedEvent>().ToArray();
        attempts.Should().NotBeEmpty();
        attempts.Should().OnlyContain(static a => a.Outcome == ProviderOperationOutcome.Failed && a.Anchor == null);
    }

    private AgentRuntime CreatePersistentAgent(IChatClient client, params AIFunction[] tools)
    {
        var config = DefaultConfig();
        return CreateAgentWithSessionStore(
            config,
            new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec),
            client,
            tools: tools);
    }

    private async Task<AgentTurnResult> RunPersistedAsync(AgentRuntime agent, string text)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var first = (await agent.CreateSessionAsync(sessionId, cancellationToken: TestCancellationToken)).Key;
        return await agent.RunAsync(text, first.SessionId, first.ThreadId, cancellationToken: TestCancellationToken);
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
                return;

            await Task.Delay(10);
        }

        predicate().Should().BeTrue();
    }

    // ── Helper: minimal chat client that populates UsageDetails ───────────────

    private static MessageTurnUsageSummary Summary(UsageDetails usage) => new(
    [
        new("event-1", "t1", 1, "operation-1", null, 1,
            ProviderOperationKind.ChatModelResponse, ProviderClientFamily.Chat,
            ProviderOperationOutcome.Succeeded, usage, "test", "fake-model", "response-1")
    ]);

    private sealed class FinalizationOrderMiddleware(ConcurrentQueue<string> order) : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            order.Enqueue("after");
            return Task.CompletedTask;
        }
    }

    private sealed class FailingFinalizationMiddleware : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("finalizer failed");
    }

    private sealed class ProviderCallingFinalizer(bool failAfterCall) : IAgentMiddleware
    {
        public async Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            await ProviderOperationAccounting.ExecuteAsync(
                ProviderOperationKind.TextToSpeech,
                ProviderClientFamily.TextToSpeech,
                "test-tts",
                "voice-1",
                () => Task.FromResult(new UsageDetails { OutputTokenCount = 4 }),
                usage => usage);
            if (failAfterCall) throw new InvalidOperationException("finalizer failed after provider call");
        }
    }

    private sealed class HistoryFinalizerMiddleware : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            var assistant = context.TurnHistory.Last(message => message.Role == ChatRole.Assistant);
            Assert.NotNull(assistant.Contents.OfType<TextContent>().FirstOrDefault());
            assistant.Contents.OfType<TextContent>().First().Text = "redacted";
            context.TurnHistory.Add(new ChatMessage(ChatRole.Assistant, "finalizer note"));
            return Task.CompletedTask;
        }
    }

    private sealed class InvalidHistoryFinalizer(bool reorder) : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            if (reorder)
                context.TurnHistory.Reverse();
            else
                context.TurnHistory.RemoveAt(0);
            return Task.CompletedTask;
        }
    }

    private sealed class DuplicateIdentityFinalizer : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            var existing = context.TurnHistory[0];
            context.TurnHistory.Add(new ChatMessage(existing.Role, existing.Contents)
            {
                MessageId = existing.MessageId
            });
            return Task.CompletedTask;
        }
    }

    private sealed class FinalStateMiddleware : IAgentMiddleware
    {
        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            context.UpdateState(state => state with { Iteration = 42 });
            return Task.CompletedTask;
        }
    }

    private sealed class FakeChatClientWithUsage : IChatClient
    {
        private readonly Queue<(IReadOnlyList<AIContent> Contents, UsageDetails? Usage)> _queue = new();
        private Exception? _nextException;

        public ChatClientMetadata Metadata => new("FakeChatClientWithUsage", null, "fake-model");

        public void EnqueueResponse(
            string text,
            long inputTokens,
            long outputTokens,
            IReadOnlyDictionary<string, long>? additionalCounts = null)
            => _queue.Enqueue(([new TextContent(text)], CreateUsage(inputTokens, outputTokens, additionalCounts)));

        public void EnqueueToolCall(
            string name,
            string callId,
            long inputTokens,
            long outputTokens,
            IReadOnlyDictionary<string, long>? additionalCounts = null)
            => _queue.Enqueue((
                [new FunctionCallContent(callId, name, new Dictionary<string, object?>())],
                CreateUsage(inputTokens, outputTokens, additionalCounts)));

        public void EnqueueToolCallWithoutUsage(string name, string callId)
            => _queue.Enqueue((
                [new FunctionCallContent(callId, name, new Dictionary<string, object?>())],
                null));

        public void EnqueueFailure(Exception exception, int repeat = 1)
        {
            _nextException = exception;
            for (var index = 0; index < repeat; index++)
                _queue.Enqueue(([], null));
        }

        private static UsageDetails CreateUsage(
            long inputTokens,
            long outputTokens,
            IReadOnlyDictionary<string, long>? additionalCounts)
        {
            AdditionalPropertiesDictionary<long>? counts = null;
            if (additionalCounts is not null)
            {
                counts = new AdditionalPropertiesDictionary<long>();
                foreach (var pair in additionalCounts)
                    counts[pair.Key] = pair.Value;
            }

            return new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                AdditionalCounts = counts
            };
        }

        Task<ChatResponse> IChatClient.GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options,
            CancellationToken cancellationToken)
        {
            if (!_queue.TryDequeue(out var item))
                throw new InvalidOperationException("No responses queued.");

            var message = new ChatMessage(ChatRole.Assistant, string.Empty);
            message.Contents.Clear();
            foreach (var content in item.Contents)
                message.Contents.Add(content);

            var response = new ChatResponse([message])
            {
                ModelId = "fake-model",
                ResponseId = "response-1",
                Usage = item.Usage
            };
            return Task.FromResult(response);
        }

        async IAsyncEnumerable<ChatResponseUpdate> IChatClient.GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!_queue.TryDequeue(out var item))
                throw new InvalidOperationException("No responses queued.");

            if (_nextException is { } exception)
            {
                if (_queue.Count == 0)
                    _nextException = null;
                throw exception;
            }

            await Task.Delay(5, cancellationToken);

            yield return new ChatResponseUpdate
            {
                Contents = [.. item.Contents],
                ModelId = "fake-model",
                ResponseId = "response-1"
            };

            if (item.Usage is not null)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(item.Usage)],
                    FinishReason = ChatFinishReason.Stop
                };
            }
            else
            {
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            }
        }

        // Each queued response streams at most one usage update, after its content.
        private static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
            ProviderClientFamily.Chat, UsageUpdateSemantics.FinalOnly, "test/FakeChatClientWithUsage", "fake-terminal-usage");

        object? IChatClient.GetService(Type serviceType, object? serviceKey) =>
            serviceKey is null && serviceType == typeof(ProviderStreamingUsageSemanticsDeclaration) ? StreamingUsage : null;
        void IDisposable.Dispose() { }
    }
}
