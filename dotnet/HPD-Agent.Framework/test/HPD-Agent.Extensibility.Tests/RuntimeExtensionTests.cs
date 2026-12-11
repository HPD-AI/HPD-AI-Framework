using HPD.Agent;

namespace HPD.Agent.Extensibility.Tests;

public sealed class RuntimeExtensionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static AgentRuntimeBuilder Builder() =>
        new AgentRuntimeBuilder().WithEventApplicationIdentity(typeof(RuntimeExtensionTests).Assembly.GetName().Name!);

    private static AgentConfig Agent(string name, FixedClient client, string instructions = "Answer.") =>
        new AgentConfig { Name = name, SystemInstructions = instructions }.WithChatClient(client);

    // ── Features ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task FeatureIsAddedOnce_BuiltOnce_AndDisposedInReverseOrder()
    {
        var disposals = new List<string>();
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature(disposals, "first"));
        Assert.Same(feature, builder.GetOrAddFeature<ProbeFeature>(() => throw new InvalidOperationException()));
        builder.GetOrAddFeature(() => new SecondFeature(disposals));

        await using (var runtime = await builder.BuildAsync())
        {
            Assert.Same(feature, runtime.GetFeature<ProbeFeature>());
            Assert.Same(runtime, feature.Context.Runtime);
            Assert.Equal(1, feature.Builds);
            Assert.Throws<InvalidOperationException>(() => runtime.GetFeature<UnusedFeature>());
        }

        Assert.Equal(["second", "first"], disposals);
    }

    [Fact]
    public async Task AFeatureThatFailsToBuild_FailsTheRuntimeBuild()
    {
        var builder = Builder();
        builder.GetOrAddFeature(() => new FailingFeature());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        Assert.Equal("broken feature", error.Message);
    }

    // ── Input types ──────────────────────────────────────────────────────────

    [Fact]
    public async Task FeatureWorkInput_RunsAsAnExecutionAndCanRunATurn()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        builder.AddAgent("writer", Agent("writer", new FixedClient("done")));
        await using var runtime = await builder.BuildAsync();
        // Added after the agent was built: agents read the runtime's inputs, not a copy.
        _ = await runtime.RunAsync("warm up", agentId: "writer");
        var handler = new ProbeWorkHandler();
        feature.Context.AddInput(AgentInputRoutingClass.Work, handler);
        var session = (await runtime.CreateSessionAsync()).Key;

        var run = runtime.RunAsync(new ProbeWorkInput { SessionId = session.SessionId, ThreadId = session.ThreadId, AgentId = "writer", Text = "do it" });

        Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(Wait));
        var completed = Assert.IsType<AgentInputResult.Completed>(await run.Completion.WaitAsync(Wait));
        Assert.Equal("done", completed.TurnResult.Text);
        Assert.Equal("writer", handler.AgentId);
        Assert.Equal(AgentInputRoutingClass.Work, runtime.GetInputRoutingClass(typeof(ProbeWorkInput)));
    }

    [Fact]
    public async Task FeatureControlInput_StartsNoExecutionAndRunsNoTurn()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        builder.AddAgent("writer", Agent("writer", new FixedClient("done")));
        await using var runtime = await builder.BuildAsync();
        feature.Context.AddInput(AgentInputRoutingClass.ActiveControl, new ProbeControlHandler());
        var session = (await runtime.CreateSessionAsync()).Key;

        var run = runtime.RunAsync(new ProbeControlInput { SessionId = session.SessionId, ThreadId = session.ThreadId, AgentId = "writer" });

        Assert.IsType<AgentAdmission.NoExecution>(await run.Started.WaitAsync(Wait));
        var control = Assert.IsType<AgentInputResult.Control>(await run.Completion.WaitAsync(Wait));
        Assert.Equal(AgentInputDisposition.NoActiveExecution, control.Disposition);
    }

    [Fact]
    public async Task AddInput_RefusesATypeTheRuntimeHandlesAndAnUnknownClass()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        await using var runtime = await builder.BuildAsync();
        feature.Context.AddInput(AgentInputRoutingClass.Work, new ProbeWorkHandler());

        Assert.Throws<InvalidOperationException>(() =>
            feature.Context.AddInput(AgentInputRoutingClass.Work, new ProbeWorkHandler()));
        Assert.Throws<InvalidOperationException>(() =>
            feature.Context.AddInput<UserMessagesInputEvent>(AgentInputRoutingClass.Work, new MessagesHandler()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            feature.Context.AddInput((AgentInputRoutingClass)99, new ProbeControlHandler()));
        Assert.Null(runtime.GetInputRoutingClass(typeof(ProbeControlInput)));
        Assert.Equal(AgentInputRoutingClass.ActiveControl, runtime.GetInputRoutingClass(typeof(CancelInputEvent)));
    }

    private sealed record ProbeWorkInput : AgentInputEvent
    {
        public required string Text { get; init; }
    }

    private sealed record ProbeControlInput : AgentInputEvent;

    private sealed class ProbeWorkHandler : IAgentInputHandler<ProbeWorkInput>
    {
        public string? AgentId { get; private set; }

        public async ValueTask<AgentInputResult> HandleAsync(
            ProbeWorkInput input, AgentInputContext context, CancellationToken cancellationToken)
        {
            AgentId = context.AgentId;
            var turn = await context.RunMessagesAsync(
                [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, input.Text)],
                cancellationToken);
            return new AgentInputResult.Completed(turn, input.ThreadExecutionId);
        }
    }

    private sealed class ProbeControlHandler : IAgentInputHandler<ProbeControlInput>
    {
        public async ValueTask<AgentInputResult> HandleAsync(
            ProbeControlInput input, AgentInputContext context, CancellationToken cancellationToken)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.RunMessagesAsync([], cancellationToken));
            return new AgentInputResult.Control(AgentInputDisposition.NoActiveExecution, null);
        }
    }

    private sealed class MessagesHandler : IAgentInputHandler<UserMessagesInputEvent>
    {
        public ValueTask<AgentInputResult> HandleAsync(
            UserMessagesInputEvent input, AgentInputContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    // ── Owned definitions ────────────────────────────────────────────────────

    [Fact]
    public async Task OwnedDefinition_RunsLikeAnyAgent_ButIsNotListedOrEditable()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        await using var runtime = await builder.BuildAsync();
        var client = new FixedClient("one");

        await feature.Context.SetAgentAsync("owned", Agent("owned", client, "First."));
        var first = await runtime.RunAsync("hi", agentId: "owned");

        Assert.Equal("one", first.Text);
        Assert.Empty(await runtime.Agents.ListAsync());
        Assert.Null(await runtime.Agents.GetAsync("owned"));
        await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(
            () => runtime.Agents.CreateAsync("owned", new AgentConfig { Name = "mine" }));

        var replacement = new FixedClient("two");
        await feature.Context.SetAgentAsync("owned", Agent("owned", replacement, "Second."));
        var second = await runtime.RunAsync("hi", agentId: "owned");

        Assert.Equal("two", second.Text);
        Assert.Contains("Second.", Assert.Single(replacement.Instructions));

        Assert.True(await feature.Context.RemoveAgentAsync("owned"));
        Assert.False(await feature.Context.RemoveAgentAsync("owned"));
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.RunAsync("hi", agentId: "owned"));
    }

    [Fact]
    public async Task OwnedDefinition_CannotTakeAnIdAlreadyInUse()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        builder.AddAgent("coded", Agent("coded", new FixedClient("code")));
        await using var runtime = await builder.BuildAsync();
        await runtime.Agents.CreateAsync("stored", new AgentConfig { Name = "stored" });

        await Assert.ThrowsAsync<AgentDefinitionExistsException>(
            () => feature.Context.SetAgentAsync("coded", Agent("x", new FixedClient("x"))));
        await Assert.ThrowsAsync<AgentDefinitionExistsException>(
            () => feature.Context.SetAgentAsync("stored", Agent("x", new FixedClient("x"))));
        Assert.False(await feature.Context.RemoveAgentAsync("coded"));
    }

    // ── Per-run routes and labels ────────────────────────────────────────────

    [Fact]
    public async Task EachRunsEventsFollowItsOwnRootAndLabels_OnOneReusedThread()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        builder.AddAgent("worker", Agent("worker", new FixedClient("done")));
        await using var runtime = await builder.BuildAsync();
        var session = (await runtime.CreateSessionAsync()).SessionId;
        await runtime.CreateThreadAsync(session, "node");
        var node = new ThreadKey(session, "node");
        var roots = new ThreadKey[2];
        for (var index = 0; index < roots.Length; index++)
            roots[index] = new ThreadKey(session, (await runtime.CreateThreadAsync(session, $"run-{index}")).ThreadId);

        var options = new HPD.Events.EventInboxOptions { Capacity = 10_000 };
        await using var onNode = runtime.Subscribe<AgentEvent>(node, AgentEventHierarchy.ExactThread, options);
        await using var underFirst = runtime.Subscribe<AgentEvent>(roots[0], AgentEventHierarchy.ThreadAndDescendants, options);
        await using var underSecond = runtime.Subscribe<AgentEvent>(roots[1], AgentEventHierarchy.ThreadAndDescendants, options);

        for (var index = 0; index < roots.Length; index++)
        {
            var labels = new Dictionary<string, string> { ["run"] = $"{index}" };
            await runtime.RunAsync(
                new UserMessagesInputEvent
                {
                    Messages = [new(Microsoft.Extensions.AI.ChatRole.User, "go")],
                    SessionId = session,
                    ThreadId = "node",
                    AgentId = "worker"
                },
                new AgentRunOptions { EventRoot = roots[index], Labels = labels });
            await feature.Context.PublishAsync(roots[index], new ProbeNoteEvent($"after {index}") { Labels = labels });
        }

        var node0And1 = Drain(onNode);
        var first = Drain(underFirst);
        var second = Drain(underSecond);

        Assert.NotEmpty(node0And1);
        Assert.Equal(node0And1.Count + 2, first.Count + second.Count);
        Assert.All(first, evt => Assert.Equal("0", evt.Labels?["run"]));
        Assert.All(second, evt => Assert.Equal("1", evt.Labels?["run"]));
        Assert.Equal("after 0", Assert.Single(first.OfType<ProbeNoteEvent>()).Text);
        Assert.Equal("after 1", Assert.Single(second.OfType<ProbeNoteEvent>()).Text);

        // Labels are saved with the events.
        var stored = new List<AgentEvent>();
        await foreach (var batch in feature.Context.SessionStore.ReadThreadEventsAsync(
                           node, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            stored.AddRange(batch.Events);
        Assert.Equal(["0", "1"], stored.Where(evt => evt.Labels is not null).Select(evt => evt.Labels!["run"]).Distinct());

        // A run without options is not routed beneath an earlier root.
        await runtime.RunAsync("again", session, "node", "worker");
        Assert.NotEmpty(Drain(onNode));
        Assert.Empty(Drain(underFirst));
        Assert.Empty(Drain(underSecond));
    }

    // ── Runtime-owned requests ───────────────────────────────────────────────

    [Fact]
    public async Task RuntimeOwnedRequest_IsPendingOnItsThread_AndAnsweredByAResponseInput()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        // No agent at all: the request belongs to the runtime.
        await using var runtime = await builder.BuildAsync();
        var thread = await NewThread(runtime);
        await using var requests = runtime.Subscribe<ProbeApprovalRequestEvent>(thread);
        using var timeout = new CancellationTokenSource(Wait);

        var asking = feature.Context.RequestAsync<ProbeApprovalRequestEvent, ProbeApprovalResponseEvent>(
            thread, new ProbeApprovalRequestEvent("ask-1", "probe"), cancellationToken: timeout.Token);
        var request = await requests.Reader.ReadAsync(timeout.Token);

        Assert.Equal("ask-1", Assert.IsType<ProbeApprovalRequestEvent>(
            Assert.Single(runtime.GetPendingRequests(thread)).Request).ApprovalId);

        var elsewhere = await Respond(runtime, new ProbeApprovalResponseEvent(request.ApprovalId, "user", true)
            { SessionId = thread.SessionId, ThreadId = "another" });
        Assert.Equal(AgentRespondStatus.TargetMismatch, elsewhere.Status);

        var answered = await Respond(runtime, new ProbeApprovalResponseEvent(request.ApprovalId, "user", true));

        Assert.True(answered.Accepted);
        Assert.True((await asking).Approved);
        Assert.Empty(runtime.GetPendingRequests(thread));
        Assert.False((await Respond(runtime, new ProbeApprovalResponseEvent("ask-1", "user", true))).Accepted);
        Assert.Contains(await Journal(feature, thread), evt => evt is ProbeApprovalResponseEvent { Approved: true });
    }

    [Fact]
    public async Task RuntimeOwnedRequest_ThatExpiresOrIsCancelled_IsRecordedAsEnded()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        await using var runtime = await builder.BuildAsync();
        var thread = await NewThread(runtime);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            feature.Context.RequestAsync<ProbeApprovalRequestEvent, ProbeApprovalResponseEvent>(
                thread, new ProbeApprovalRequestEvent("late", "probe"), TimeSpan.FromMilliseconds(50)));

        using var cancel = new CancellationTokenSource();
        await using var requests = runtime.Subscribe<ProbeApprovalRequestEvent>(thread);
        var asking = feature.Context.RequestAsync<ProbeApprovalRequestEvent, ProbeApprovalResponseEvent>(
            thread, new ProbeApprovalRequestEvent("withdrawn", "probe"), cancellationToken: cancel.Token);
        await requests.Reader.ReadAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);

        var ended = (await Journal(feature, thread)).OfType<AgentRequestTerminatedEvent>().ToList();
        Assert.Equal(["late", "withdrawn"], ended.Select(evt => evt.RequestId));
        Assert.Empty(runtime.GetPendingRequests(thread));
    }

    [Fact]
    public async Task DisposingTheRuntime_ReleasesAWaitingRequest()
    {
        var builder = Builder();
        var feature = builder.GetOrAddFeature(() => new ProbeFeature());
        var runtime = await builder.BuildAsync();
        var thread = await NewThread(runtime);
        await using var requests = runtime.Subscribe<ProbeApprovalRequestEvent>(thread);
        var asking = feature.Context.RequestAsync<ProbeApprovalRequestEvent, ProbeApprovalResponseEvent>(
            thread, new ProbeApprovalRequestEvent("open", "probe"));
        await requests.Reader.ReadAsync();

        await runtime.DisposeAsync().AsTask().WaitAsync(Wait);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(Wait));
    }

    // ── Support ──────────────────────────────────────────────────────────────

    private static async Task<ThreadKey> NewThread(AgentRuntime runtime)
    {
        var session = (await runtime.CreateSessionAsync()).SessionId;
        return new ThreadKey(session, (await runtime.CreateThreadAsync(session, "root")).ThreadId);
    }

    private static async Task<AgentRespondResult> Respond(AgentRuntime runtime, AgentEvent response)
    {
        var result = await runtime.RunAsync(new RespondInputEvent { Response = response });
        return Assert.IsType<AgentInputResult.Responded>(result).Result;
    }

    private static async Task<List<AgentEvent>> Journal(ProbeFeature feature, ThreadKey thread)
    {
        var events = new List<AgentEvent>();
        await foreach (var batch in feature.Context.SessionStore.ReadThreadEventsAsync(
                           thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            events.AddRange(batch.Events);
        return events;
    }

    private static List<AgentEvent> Drain(HPD.Events.EventInbox<AgentEvent> inbox)
    {
        var events = new List<AgentEvent>();
        while (inbox.Reader.TryRead(out var evt))
            events.Add(evt);
        return events;
    }

    private sealed class SecondFeature(List<string> disposals) : IAgentRuntimeFeature
    {
        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            disposals.Add("second");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UnusedFeature : IAgentRuntimeFeature
    {
        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingFeature : IAgentRuntimeFeature
    {
        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken feature");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
