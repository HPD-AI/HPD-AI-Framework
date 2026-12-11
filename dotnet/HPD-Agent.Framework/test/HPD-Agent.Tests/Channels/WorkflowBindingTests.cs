using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>A workflow answers a channel: one conversation turn per input, with the run's output as the reply.</summary>
public sealed class WorkflowBindingTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");
    private static readonly ChannelOptions Triage = new() { Binding = new WorkflowBinding("triage") };
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-channel-workflow-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ── The turn ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnInput_IsOneConversationTurn_WithTheRunsOutputAsTheReply_AndNodeTextAsOther_LiveAndAfterARestart()
    {
        List<ChannelOutput> live;
        await using (var runtime = await BuildAsync(new AnswerClient("the answer"), Stored))
        {
            var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
            var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Live);
            Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("hi", "in-1")));
            live = await ReadUntilAsync(outputs, TurnAndRunEnded);
            await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        }

        AssertTurn(live, "the answer");
        AssertNodeTextIsOther(live, "the answer");
        Assert.All(live, output => Assert.True(output.IsLive));

        await using var restarted = await BuildAsync(new AnswerClient("unused"), Stored);
        var reopened = await restarted.Channels.GetOrOpenAsync(Slack, Triage);
        // A replay reads each thread's journal in turn, so the run's threads can come after the turn's end.
        var replayed = await ReadUntilAsync(reopened.ReadOutputAsync(ThreadSetReadStart.Beginning), TurnAndRunEnded);

        AssertTurn(replayed, "the answer");
        AssertNodeTextIsOther(replayed, "the answer");
        Assert.All(replayed, output => Assert.False(output.IsLive));
    }

    [Fact]
    public async Task TheTurnAndTheNodeRuns_CarryTheChannelsLabels_AndTheRunRootIsStoredBeneathTheConversationThread()
    {
        await using var runtime = await BuildAsync(new AnswerClient("the answer"));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        var started = Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("hi")));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        var main = (await MainAsync(runtime, channel));

        var turn = (await runtime.SessionStore.CollectThreadEventsAsync(main) ?? [])
            .Where(evt => evt.ThreadExecutionId == started.ThreadExecutionId)
            .ToList();
        Assert.Contains(turn, evt => evt is ThreadExecutionStartedEvent);
        Assert.Contains(turn, evt => evt is TextMessageStartEvent);
        Assert.All(turn, AssertChannelLabels);

        var threads = new List<ThreadDescriptor>();
        await foreach (var thread in runtime.SessionStore.ListThreadsAsync(main.SessionId, new ThreadListRequest()))
            threads.Add(thread);
        var root = Assert.Single(threads, thread => thread.Key.ThreadId.StartsWith("wfrun.triage.", StringComparison.Ordinal));
        Assert.Equal(main, root.Parent);
        var node = Assert.Single(threads, thread => thread.Parent == root.Key);
        var nodeEvents = await runtime.SessionStore.CollectThreadEventsAsync(node.Key) ?? [];
        var nodeStart = Assert.Single(nodeEvents.OfType<ThreadExecutionStartedEvent>());
        AssertChannelLabels(nodeStart);
        Assert.Equal("triage", nodeStart.Labels!["workflow.id"]);
        Assert.Equal("work", nodeStart.Labels["workflow.node"]);
        Assert.All(nodeEvents.Where(evt => evt.ThreadExecutionId == nodeStart.ThreadExecutionId), AssertChannelLabels);
    }

    [Fact]
    public async Task AWorkflowAChannelsAgentRunsAsATool_RunsItsNodesWithTheChannelsLabels()
    {
        var agent = new FakeChatClient();
        agent.EnqueueToolCall("Triage", "call-1", new Dictionary<string, object?> { ["input"] = "the outage" });
        agent.EnqueueTextResponse("done");
        await using var runtime = await BuildAsync(
            new AnswerClient("the answer"),
            builder => builder.WithHostAutoApproval(),
            agent,
            configureAgent: config => config.WithToolHarness<ChannelWorkflowToolHarness>());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("hi")));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var threads = new List<ThreadDescriptor>();
        await foreach (var thread in runtime.SessionStore.ListThreadsAsync(channel.Scope.SessionId, new ThreadListRequest()))
            threads.Add(thread);
        var root = Assert.Single(threads, thread => thread.Key.ThreadId.StartsWith("wfrun.triage.", StringComparison.Ordinal));
        Assert.Equal((await MainAsync(runtime, channel)), root.Parent);
        var node = Assert.Single(threads, thread => thread.Parent == root.Key);
        var nodeStart = Assert.Single((await runtime.SessionStore.CollectThreadEventsAsync(node.Key) ?? [])
            .OfType<ThreadExecutionStartedEvent>());
        AssertChannelLabels(nodeStart);
        Assert.Equal("work", nodeStart.Labels!["workflow.node"]);
    }

    [Fact]
    public async Task ALaterAgentTurnOnTheThread_SeesTheInputAndTheRunsOutputInItsHistory()
    {
        var agent = new FakeChatClient();
        agent.EnqueueTextResponse("noted");
        await using var runtime = await BuildAsync(new AnswerClient("the answer"), agentClient: agent);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Route = context => ValueTask.FromResult<ChannelBinding>(context.Input?.Text == "hi"
                ? new WorkflowBinding("triage")
                : new ChannelBinding.Agent("first"))
        });

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("hi")));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("and then?")));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var history = Assert.Single(agent.CapturedRequests)
            .Where(message => message.Role != ChatRole.System)
            .Select(message => (message.Role, message.Text))
            .ToList();
        Assert.Equal(
            [(ChatRole.User, "hi"), (ChatRole.Assistant, "the answer"), (ChatRole.User, "and then?")],
            history);
    }

    // ── How the turn ends ────────────────────────────────────────────────────

    [Fact]
    public async Task AFailedRun_EndsTheTurnWithTurnFailed_WhoseSafeCodeIsTheExceptionsType_AndWritesNoReply()
    {
        // The node's model call fails, so the run fails.
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await channel.SendAsync(Input("hi"));
        var read = await ReadUntilAsync(outputs, TurnEnded);

        var failed = Assert.IsType<ChannelOutput.TurnFailed>(read[^1]);
        Assert.Equal(nameof(WorkflowRunFailedException), failed.SafeCode);
        Assert.Contains("failed", Assert.IsType<ThreadExecutionFinishedEvent>(failed.Source.Event).Error!.Message);
        Assert.Single(read.OfType<ChannelOutput.TurnStarted>());
        Assert.Empty(read.OfType<ChannelOutput.TextStarted>());
        Assert.False(channel.Completion.IsCompleted);
    }

    [Fact]
    public async Task InterruptingTheTurn_EndsItCancelled_AndCancelsTheRun()
    {
        var node = new HeldClient();
        await using var runtime = await BuildAsync(node);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await channel.SendAsync(Input("hi"));
        await node.Called.WaitAsync(Wait);
        Assert.Equal(AgentInputDisposition.Accepted, (await channel.InterruptAsync("stop-1")).Disposition);
        var read = await ReadUntilAsync(outputs, TurnAndRunEnded);

        Assert.Equal(ThreadExecutionOutcome.Cancelled, Assert.IsType<ChannelOutput.TurnFinished>(read.Single(TurnEnded)).Outcome);
        var completed = (WorkflowCompletedEvent)read.Single(output => output.Source.Event is WorkflowCompletedEvent).Source.Event;
        Assert.Equal(WorkflowOutcome.Cancelled, completed.Outcome);
        Assert.True(node.Cancelled);
    }

    [Fact]
    public async Task ClosingWithCancelTurnsAfterZero_CancelsARunningWorkflowTurn()
    {
        var node = new HeldClient();
        await using var runtime = await BuildAsync(node);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        await channel.SendAsync(Input("hi"));
        var turn = Assert.Single(channel.Runs);
        await node.Called.WaitAsync(Wait);

        await channel.CloseAsync("call ended", TimeSpan.Zero);

        Assert.True(turn.IsCompleted);
        Assert.True(node.Cancelled);
        Assert.Empty(channel.Runs);
        var events = await runtime.SessionStore.CollectThreadEventsAsync((await MainAsync(runtime, channel))) ?? [];
        Assert.Equal(ThreadExecutionOutcome.Cancelled, Assert.Single(events.OfType<ThreadExecutionFinishedEvent>()).Outcome);
    }

    [Fact]
    public async Task DisposingTheRuntime_CancelsARunningWorkflowTurn()
    {
        var node = new HeldClient();
        Task<AgentInputResult> turn;
        ThreadKey main;
        await using (var runtime = await BuildAsync(node, Stored))
        {
            var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
            await channel.SendAsync(Input("hi"));
            turn = Assert.Single(channel.Runs);
            main = (await MainAsync(runtime, channel));
            await node.Called.WaitAsync(Wait);
        }

        Assert.True(turn.IsCompleted);
        Assert.True(node.Cancelled);
        await using var restarted = await BuildAsync(new AnswerClient("unused"), Stored);
        var events = await restarted.SessionStore.CollectThreadEventsAsync(main) ?? [];
        Assert.Equal(ThreadExecutionOutcome.Cancelled, Assert.Single(events.OfType<ThreadExecutionFinishedEvent>()).Outcome);
    }

    // ── Approvals ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApproval_IsARequestWithApproveAndReject_AndTheAnswerReachesTheWaitingNode(bool approve)
    {
        await using var runtime = await BuildAsync(
            new AnswerClient("the draft"),
            workflow: work => work.RequiresApproval("Publish this?", description: "The draft goes out."));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        await using var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning).GetAsyncEnumerator();

        await channel.SendAsync(Input("hi"));
        var request = Assert.IsType<ChannelOutput.Request>(await NextAsync(outputs, output => output is ChannelOutput.Request));
        var prompt = request.Prompt!;
        Assert.Equal("Publish this?", prompt.Title);
        Assert.Contains("The draft goes out.", prompt.Text);
        Assert.Contains("the draft", prompt.Text);
        Assert.Equal(
            [("approve", ChannelRequestChoiceKind.Approve), ("reject", ChannelRequestChoiceKind.Deny)],
            prompt.Choices.Select(choice => (choice.Id, choice.Kind)));
        Assert.Throws<ArgumentException>(() => prompt.CreateChoiceResponse("maybe"));

        var answered = await channel.RespondAsync(
            request.RequestId, prompt.CreateChoiceResponse(approve ? "approve" : "reject"), Ada);

        Assert.True(answered.Accepted);
        var closed = Assert.IsType<ChannelOutput.RequestClosed>(
            await NextAsync(outputs, output => output is ChannelOutput.RequestClosed));
        Assert.Equal(request.RequestId, closed.RequestId);
        var ended = await NextAsync(outputs, TurnEnded);
        if (approve)
            Assert.Equal(ThreadExecutionOutcome.Succeeded, Assert.IsType<ChannelOutput.TurnFinished>(ended).Outcome);
        else
            Assert.Equal(nameof(WorkflowRunFailedException), Assert.IsType<ChannelOutput.TurnFailed>(ended).SafeCode);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(
            approve ? ["hi", "the draft"] : ["hi"],
            history!.Messages.Select(message => message.Text));
    }

    // ── Admission ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARepeatedClientInputId_IsADuplicate_AndATakenMessageId_IsRefused_AndTheChannelStaysOpen()
    {
        await using var runtime = await BuildAsync(new AnswerClient("the answer"));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(Input("hi", "in-1") with { MessageId = "m-1" }));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var duplicate = Assert.IsType<AgentAdmission.Duplicate>(
            await channel.SendAsync(Input("hi", "in-1") with { MessageId = "m-1" }));
        var taken = await Assert.ThrowsAsync<ThreadMessageExistsException>(async () =>
            await channel.SendAsync(Input("again", "in-2") with { MessageId = "m-1" }));

        Assert.Equal("in-1", duplicate.ClientInputId);
        Assert.Equal("m-1", taken.MessageId);
        Assert.False(channel.Completion.IsCompleted);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(["hi", "the answer"], history!.Messages.Select(message => message.Text));
        Assert.Equal("m-1", history.Messages[0].MessageId);
    }

    [Fact]
    public async Task AChannelAttachedToAThread_RefusesAWorkflowBinding()
    {
        await using var runtime = await BuildAsync(new AnswerClient("the answer"));
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var app = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "app")).ThreadId);
        var channel = await runtime.Channels.AttachAsync(Slack, app, Triage);

        await Assert.ThrowsAsync<NotSupportedException>(async () => await channel.SendAsync(Input("hi")));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await channel.ResolveAsync(null));
    }

    [Fact]
    public async Task WithoutTheWorkflowFeature_AWorkflowBinding_SaysWhatToRegister()
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", new AgentConfig { Name = "first" }.WithChatClient(new FakeChatClient()), isDefault: true)
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, Triage);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await channel.ResolveAsync(null));

        Assert.Contains("AddWorkflow", refused.Message);
        Assert.Contains("WithWorkflowStore", refused.Message);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private AgentRuntimeBuilder Stored(AgentRuntimeBuilder builder) => builder
        .WithSessionStore(new FileSessionStore(Path.Combine(_directory, "sessions"), TestEventApplication.Codec))
        .WithChannelStore(Path.Combine(_directory, "channels"));

    /// <summary>
    /// A runtime whose default agent <c>first</c> answers agent bindings, and whose workflow <c>triage</c> runs one node,
    /// <c>work</c>, on agent <c>worker</c>.
    /// </summary>
    private static Task<AgentRuntime> BuildAsync(
        IChatClient nodeClient,
        Func<AgentRuntimeBuilder, AgentRuntimeBuilder>? configure = null,
        IChatClient? agentClient = null,
        Action<AgentNodeSettings>? workflow = null,
        Func<AgentConfig, AgentConfig>? configureAgent = null)
    {
        // Disposing the runtime gives running turns a short drain before it cancels them.
        var shutdown = new AgentShutdownOptions { GracefulDrainTimeout = TimeSpan.FromMilliseconds(200) };
        var first = new AgentConfig { Name = "first", Shutdown = shutdown }.WithChatClient(agentClient ?? new FakeChatClient());
        var builder = new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", configureAgent?.Invoke(first) ?? first, isDefault: true)
            .AddAgent("worker", new AgentConfig { Name = "worker", Shutdown = shutdown }.WithChatClient(nodeClient))
            .AddWorkflow("triage", AgentWorkflow.Create("triage").AddAgent("work", "worker", workflow).Start("work"));
        return (configure?.Invoke(builder) ?? builder).BuildAsync();
    }

    private static ChannelInput Input(string text, string? clientInputId = null) =>
        new() { Sender = Ada, Text = text, ClientInputId = clientInputId };

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static bool TurnEnded(ChannelOutput output) =>
        output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed;

    // The conversation turn, the run and its node's turn have all ended.
    private static bool TurnAndRunEnded(IReadOnlyList<ChannelOutput> read) =>
        read.Any(TurnEnded) &&
        read.Any(output => output.Source.Event is WorkflowCompletedEvent) &&
        read.Any(output => output.Source is { Event: ThreadExecutionFinishedEvent, Route.Path.Count: 3 });

    private static void AssertChannelLabels(AgentEvent evt)
    {
        Assert.NotNull(evt.Labels);
        Assert.Equal("slack", evt.Labels[ChannelLabels.Kind]);
        Assert.Equal(Slack.ToString(), evt.Labels[ChannelLabels.Key]);
    }

    /// <summary>Asserts the conversation outputs of one turn that answered Ada with <paramref name="text"/>.</summary>
    private static void AssertTurn(IReadOnlyList<ChannelOutput> read, string text)
    {
        var conversation = read
            .Where(output => output is not ChannelOutput.Other and not ChannelOutput.TextDelta)
            .ToList();
        Assert.Equal(4, conversation.Count);
        var started = Assert.IsType<ChannelOutput.TurnStarted>(conversation[0]);
        Assert.Equal("first", started.AgentId);
        var input = Assert.Single(started.Inputs);
        Assert.Equal(("U1", "Ada", "in-1"), (input.AuthorId, input.AuthorName, input.ClientInputId));
        var textStarted = Assert.IsType<ChannelOutput.TextStarted>(conversation[1]);
        var completed = Assert.IsType<ChannelOutput.TextCompleted>(conversation[2]);
        Assert.Equal((textStarted.MessageId, text), (completed.MessageId, completed.Text));
        Assert.Equal(text, string.Concat(read.OfType<ChannelOutput.TextDelta>().Select(delta => delta.Text)));
        Assert.Equal(ThreadExecutionOutcome.Succeeded, Assert.IsType<ChannelOutput.TurnFinished>(conversation[3]).Outcome);
        Assert.All(conversation, output => Assert.Single(output.Source.Route.Path));
    }

    /// <summary>The node's turn and text came from a thread beneath the run root, as <see cref="ChannelOutput.Other"/>.</summary>
    private static void AssertNodeTextIsOther(IReadOnlyList<ChannelOutput> read, string text)
    {
        Assert.Contains(read, output => output is ChannelOutput.Other
        {
            Source: { Event: TextDeltaEvent delta, Route.Path.Count: 3 }
        } && delta.Text == text);
        Assert.Contains(read, output => output is ChannelOutput.Other
        {
            Source: { Event: ThreadExecutionStartedEvent, Route.Path.Count: 3 }
        });
        Assert.Contains(read, output => output is ChannelOutput.Other { Source.Event: WorkflowCompletedEvent });
    }

    private static async Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<IReadOnlyList<ChannelOutput>, bool> done)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs.WithCancellation(timeout.Token))
        {
            read.Add(output);
            if (done(read))
                break;
        }
        return read;
    }

    private static Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<ChannelOutput, bool> last) => ReadUntilAsync(outputs, read => last(read[^1]));

    private static async Task<ChannelOutput> NextAsync(
        IAsyncEnumerator<ChannelOutput> outputs,
        Func<ChannelOutput, bool> match)
    {
        while (await outputs.MoveNextAsync().AsTask().WaitAsync(Wait))
        {
            if (match(outputs.Current))
                return outputs.Current;
        }
        throw new InvalidOperationException("The read ended before the output arrived.");
    }

    /// <summary>Answers every call with the same text.</summary>
    private sealed class AnswerClient(string answer) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, answer)
            {
                MessageId = Guid.NewGuid().ToString("N"),
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("answer", null, "test-model") : null;

        public void Dispose() { }
    }

    /// <summary>Holds every call until it is cancelled.</summary>
    private sealed class HeldClient : IChatClient
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Called => _called.Task;

        public bool Cancelled { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _called.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("held", null, "test-model") : null;

        public void Dispose() { }
    }
}

/// <summary>A workflow tool that runs the registered workflow <c>triage</c>.</summary>
public sealed class ChannelWorkflowToolHarness
{
    [Workflow("Triages a problem.")]
    public static WorkflowRef Triage() => WorkflowRef.FromId("triage");
}
