using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>Answers from a script and remembers the messages of every call.</summary>
public sealed class ScriptedClient(Func<int, string> answer, Task? gate = null) : IChatClient
{
    private int _calls;

    public ConcurrentQueue<IReadOnlyList<string>> Calls { get; } = new();

    public string LastUserMessage(int call) => Calls.ElementAt(call)[^1];

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(_calls++))));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _calls) - 1;
        Calls.Enqueue(messages.Where(message => message.Role != ChatRole.System).Select(message => message.Text).ToList());
        if (gate is not null)
            await gate.WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, answer(call))
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
    }
}

public sealed class CountWords : IGraphNodeHandler<GraphContext>
{
    public string HandlerName => "count-words";

    public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs,
        CancellationToken cancellationToken = default)
    {
        var text = inputs.GetNamespace<string>("research")["answer"];
        return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
            new Dictionary<string, object> { ["words"] = text.Split(' ').Length },
            TimeSpan.Zero, new NodeExecutionMetadata()));
    }
}

public sealed class WorkflowRuntimeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static AgentRuntimeBuilder Builder() =>
        new AgentRuntimeBuilder().WithEventApplicationIdentity(typeof(WorkflowRuntimeTests).Assembly.GetName().Name!);

    private static AgentConfig Agent(string name, IChatClient client) =>
        new AgentConfig { Name = name, SystemInstructions = "Answer." }.WithChatClient(client);

    private static ScriptedClient Says(string answer) => new(_ => answer);

    private static GraphBuilder Chain(string name = "report") => AgentWorkflow.Create(name)
        .AddAgent("research", "researcher")
        .AddAgent("write", "writer")
        .Start("research")
        .From("research").To("write").Done();

    private static async Task<List<string>> Threads(AgentRuntime runtime, string sessionId)
    {
        var threads = new List<string>();
        await foreach (var thread in runtime.SessionStore.ListThreadsAsync(sessionId, new ThreadListRequest()))
            threads.Add(thread.Key.ThreadId);
        return threads;
    }

    [Fact]
    public async Task ChainRuns_PassingTheRequestAndThePreviousAnswer()
    {
        var researcher = Says("three facts found");
        var writer = Says("the report");
        await using var runtime = await Builder()
            .AddAgent("researcher", Agent("researcher", researcher), isDefault: true)
            .AddAgent("writer", Agent("writer", writer))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var run = runtime.RunWorkflowAsync("report", "Cover the outage.");
        var start = await run.Started.WaitAsync(Wait);
        var result = await run.Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("the report", result.Output);
        Assert.Equal("Cover the outage.", researcher.LastUserMessage(0));
        Assert.Equal("Cover the outage.\n\n[research]\nthree facts found", writer.LastUserMessage(0));
        Assert.Equal(start.SessionId, result.SessionId);
        Assert.Equal(start.RootThreadId, result.RootThreadId);
        Assert.Equal(["research", "write"], result.Threads.Select(thread => thread.NodeId));
        Assert.Equal(2, result.Threads.Select(thread => thread.ThreadId).Distinct().Count());
    }

    [Fact]
    public async Task RootSubscription_SeesWorkflowAndNodeEvents_EndingWithOneFinalEvent()
    {
        await using var runtime = await Builder()
            .AddAgent("researcher", Agent("researcher", Says("facts")), isDefault: true)
            .AddAgent("writer", Agent("writer", Says("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;
        var seen = new ConcurrentQueue<AgentEvent>();
        var finished = new TaskCompletionSource();
        using var subscription = runtime.Subscribe<AgentEvent>(evt =>
        {
            if (evt.SessionId != sessionId)
                return;
            seen.Enqueue(evt);
            if (evt is WorkflowCompletedEvent)
                finished.TrySetResult();
        });

        var result = await runtime.RunWorkflowAsync("report", "go", sessionId).Completion.WaitAsync(Wait);
        await finished.Task.WaitAsync(Wait);

        var events = seen.ToList();
        Assert.IsType<WorkflowStartedEvent>(events.First(evt => evt.GetType().Namespace == "HPD.Agent.Workflows"));
        var final = Assert.Single(events.OfType<WorkflowCompletedEvent>());
        Assert.Equal(WorkflowOutcome.Succeeded, final.Outcome);
        Assert.Equal("report", final.Output);
        Assert.Equal(2, events.OfType<WorkflowAgentStartedEvent>().Count());
        var turns = events.OfType<MessageTurnStartedEvent>().ToList();
        Assert.Equal(2, turns.Count);
        Assert.All(turns, turn => Assert.Equal(result.RunId, turn.Labels!["workflow.run"]));
        Assert.Equal(["research", "write"], turns.Select(turn => turn.Labels!["workflow.node"]));
    }

    [Fact]
    public async Task InlineAgentsAndCodeSteps_RunInOneWorkflow()
    {
        var checker = Says("checked");
        var workflow = AgentWorkflow.Create("counted")
            .AddAgent("research", Agent("research", Says("one two three")))
            .AddHandlerNode("count", "count", "count-words")
            .AddAgent("check", Agent("check", checker))
            .Start("research")
            .From("research").To("count").Done()
            .From("count").To("check").Done();
        await using var runtime = await Builder()
            .AddWorkflowHandler(new CountWords())
            .AddWorkflow("counted", workflow)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("counted", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("go\n\n[count]\n{\"words\":3}", checker.LastUserMessage(0));
        Assert.Empty(await runtime.Agents.ListAsync());
    }

    [Fact]
    public async Task ALoopGivesALaterTurnOnlyWhatIsNew()
    {
        var writer = new ScriptedClient(call => $"draft {call + 1}");
        var reviewer = new ScriptedClient(call => call == 0 ? "revise: too short" : "approved");
        var workflow = AgentWorkflow.Create("loop")
            .AddAgent("research", "researcher")
            .AddAgent("write", "writer")
            .AddAgent("review", "reviewer")
            .Start("research")
            .Output("write")
            .From("research").To("write").Done()
            .From("write").To("review").Done()
            .From("review").To("write").WhenContains("answer", "revise").Done();
        await using var runtime = await Builder()
            .AddAgent("researcher", Agent("researcher", Says("facts")), isDefault: true)
            .AddAgent("writer", Agent("writer", writer))
            .AddAgent("reviewer", Agent("reviewer", reviewer))
            .AddWorkflow("loop", workflow)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("loop", "Write it.").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("draft 2", result.Output);
        Assert.Equal(2, writer.Calls.Count);
        Assert.Equal("[review]\nrevise: too short", writer.LastUserMessage(1));
        // The thread kept the first turn.
        Assert.Contains("draft 1", writer.Calls.ElementAt(1));
        Assert.Equal("[write]\ndraft 2", reviewer.LastUserMessage(1));
    }

    [Theory]
    [InlineData(ThreadRetention.NewEachRun, false, 2)]
    [InlineData(ThreadRetention.Reuse, true, 1)]
    [InlineData(ThreadRetention.DeleteAfterRun, false, 0)]
    public async Task RetentionDecidesWhatTheNextRunRemembers(ThreadRetention retention, bool remembers, int kept)
    {
        var client = new ScriptedClient(call => $"answer {call + 1}");
        await using var runtime = await Builder()
            .AddAgent("writer", Agent("writer", client))
            .AddWorkflow("one", AgentWorkflow.Create("one")
                .AddAgent("write", "writer", node => node.UseOwnThread(retention))
                .Start("write"))
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var first = await runtime.RunWorkflowAsync("one", "first", sessionId).Completion.WaitAsync(Wait);
        var second = await runtime.RunWorkflowAsync("one", "second", sessionId).Completion.WaitAsync(Wait);

        Assert.True(first.Success && second.Success, first.Error ?? second.Error);
        Assert.Equal(remembers, client.Calls.ElementAt(1).Contains("answer 1"));
        Assert.Equal(kept, (await Threads(runtime, sessionId)).Count(id => id.StartsWith("wf.one.")));
        Assert.Equal(retention == ThreadRetention.DeleteAfterRun ? 0 : 1, second.Threads.Count);
    }

    [Fact]
    public async Task NodesOnASharedThreadSeeEachOther_AndConcurrentRunsShareNothing()
    {
        var critic = Says("criticism");
        await using var runtime = await Builder()
            .AddAgent("optimist", Agent("optimist", Says("hopeful")), isDefault: true)
            .AddAgent("critic", Agent("critic", critic))
            .AddWorkflow("debate", AgentWorkflow.Create("debate")
                .AddThread("floor")
                .AddAgent("optimist", "optimist", node => node.UseThread("floor"))
                .AddAgent("critic", "critic", node => node.UseThread("floor"))
                .Start("optimist")
                .From("optimist").To("critic").Done())
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(i => runtime.RunWorkflowAsync("debate", $"topic {i}", sessionId).Completion))
            .WaitAsync(Wait);

        Assert.All(results, result => Assert.True(result.Success, result.Error));
        Assert.Equal(5, results.Select(result => result.Threads[0].ThreadId).Distinct().Count());
        Assert.All(critic.Calls, messages =>
        {
            Assert.Contains("hopeful", messages);
            Assert.Single(messages.Where(message => message.StartsWith("topic ") && !message.Contains('[')));
        });
    }

    [Fact]
    public async Task AFailingNode_FailsTheRunAndPublishesTheFinalEvent()
    {
        var broken = new ScriptedClient(_ => throw new InvalidOperationException("model is down"));
        await using var runtime = await Builder()
            .AddAgent("researcher", Agent("researcher", broken), isDefault: true)
            .AddAgent("writer", Agent("writer", Says("never")))
            .AddWorkflow("report", Chain())
            .BuildAsync();
        var final = new TaskCompletionSource<WorkflowCompletedEvent>();
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(evt => final.TrySetResult(evt));

        var result = await runtime.RunWorkflowAsync("report", "go").Completion.WaitAsync(Wait);

        Assert.Equal(WorkflowOutcome.Failed, result.Outcome);
        Assert.Contains("model is down", result.Error);
        Assert.Null(result.Output);
        Assert.Equal(WorkflowOutcome.Failed, (await final.Task.WaitAsync(Wait)).Outcome);
    }

    [Fact]
    public async Task CancellationAndDisposal_EndARunWithAFinalEvent()
    {
        var never = new TaskCompletionSource();
        var waiting = new ScriptedClient(_ => "late", never.Task);
        var runtime = await Builder()
            .AddAgent("writer", Agent("writer", waiting))
            .AddWorkflow("one", AgentWorkflow.Create("one")
                .AddAgent("write", "writer", node => node.UseOwnThread(ThreadRetention.DeleteAfterRun))
                .Start("write"))
            .BuildAsync();
        var finals = new ConcurrentQueue<WorkflowCompletedEvent>();
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(finals.Enqueue);
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        using var cancel = new CancellationTokenSource();
        var cancelled = runtime.RunWorkflowAsync("one", "go", sessionId, cancellationToken: cancel.Token);
        while (waiting.Calls.Count < 1)
            await Task.Delay(10);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Completion.WaitAsync(Wait));

        // Delivery to a subscriber follows the run's completion.
        while (finals.IsEmpty)
            await Task.Delay(10);
        Assert.Equal(WorkflowOutcome.Cancelled, Assert.Single(finals).Outcome);
        Assert.DoesNotContain(await Threads(runtime, sessionId), id => id.StartsWith("wf.one."));

        var abandoned = runtime.RunWorkflowAsync("one", "again", sessionId);
        while (waiting.Calls.Count < 2)
            await Task.Delay(10);
        await runtime.DisposeAsync().AsTask().WaitAsync(Wait);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned.Completion.WaitAsync(Wait));
        while (finals.Count < 2)
            await Task.Delay(10).WaitAsync(Wait);
    }

    private static GraphBuilder Approved(
        TimeSpan? timeout = null,
        ApprovalTimeoutAction onTimeout = ApprovalTimeoutAction.Fail,
        string name = "publish") => AgentWorkflow.Create(name)
        .AddAgent("write", "writer", node => node.RequiresApproval("Publish this?", timeout, onTimeout))
        .AddAgent("send", "sender")
        .Start("write")
        .From("write").To("send").Done();

    private static async Task<(AgentRuntime Runtime, ScriptedClient Sender)> Publisher(GraphBuilder workflow)
    {
        var sender = Says("sent");
        var runtime = await Builder()
            .AddAgent("writer", Agent("writer", Says("the draft")), isDefault: true)
            .AddAgent("sender", Agent("sender", sender))
            .AddWorkflow("publish", workflow)
            .BuildAsync();
        return (runtime, sender);
    }

    private static Task<WorkflowApprovalRequestedEvent> NextApproval(AgentRuntime runtime)
    {
        var asked = new TaskCompletionSource<WorkflowApprovalRequestedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Subscribe<WorkflowApprovalRequestedEvent>(evt => asked.TrySetResult(evt));
        return asked.Task.WaitAsync(Wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovalIsAskedOnTheRootThread_AndAnswered(bool approve)
    {
        var (runtime, sender) = await Publisher(Approved());
        await using var disposal = runtime;
        var asked = NextApproval(runtime);

        var run = runtime.RunWorkflowAsync("publish", "go");
        var start = await run.Started.WaitAsync(Wait);
        var request = await asked;

        Assert.Equal("Publish this?", request.Message);
        Assert.Equal("the draft", request.Output);
        Assert.Equal("write", request.AgentId);
        Assert.Equal(start.RootThreadId, request.ThreadId);
        var pending = runtime.GetPendingRequests(new ThreadKey(start.SessionId, start.RootThreadId));
        Assert.Equal(request.RequestId, Assert.IsType<WorkflowApprovalRequestedEvent>(Assert.Single(pending).Request).RequestId);
        Assert.Empty(sender.Calls);
        Assert.False(run.Completion.IsCompleted);

        var answered = await runtime.RunAsync(approve ? request.Approve() : request.Reject("too long"));
        var result = await run.Completion.WaitAsync(Wait);

        Assert.Equal(
            AgentRespondStatus.Accepted, Assert.IsType<AgentInputResult.Responded>(answered).Result.Status);
        if (approve)
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal("sent", result.Output);
        }
        else
        {
            Assert.Equal(WorkflowOutcome.Failed, result.Outcome);
            Assert.Equal("The output of 'write' was rejected: too long", result.Error);
            Assert.Empty(sender.Calls);
        }
    }

    // The node's gate passes by itself; nobody is asked and the pass is recorded as an event on the run's root thread.
    [Fact]
    public async Task AnAutoApprovingGate_AsksNobody_AndRecordsThePass()
    {
        var (runtime, sender) = await Publisher(AgentWorkflow.Create("publish")
            .AddAgent("write", "writer", node => node.RequiresApproval("Publish this?", autoApprove: true))
            .AddAgent("send", "sender")
            .Start("write")
            .From("write").To("send").Done());
        await using var disposal = runtime;
        var asked = new ConcurrentQueue<WorkflowApprovalRequestedEvent>();
        using var requests = runtime.Subscribe<WorkflowApprovalRequestedEvent>(asked.Enqueue);
        var passed = new TaskCompletionSource<WorkflowApprovalAutoApprovedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var passes = runtime.Subscribe<WorkflowApprovalAutoApprovedEvent>(evt => passed.TrySetResult(evt));

        var run = runtime.RunWorkflowAsync("publish", "go");
        var start = await run.Started.WaitAsync(Wait);
        var result = await run.Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("sent", result.Output);
        Assert.Empty(asked);
        var evt = await passed.Task.WaitAsync(Wait);
        Assert.Equal("write", evt.AgentId);
        Assert.Equal("Publish this?", evt.Message);
        Assert.Equal("publish", evt.WorkflowName);
        Assert.Equal(start.RootThreadId, evt.ThreadId);
        Assert.Single(sender.Calls);
    }

    [Fact]
    public async Task AnAutoApprovingGate_WithATimeout_IsRefused()
    {
        var workflow = AgentWorkflow.Create("publish")
            .AddAgent("write", "writer", node => node.RequiresApproval(timeout: TimeSpan.FromSeconds(1), autoApprove: true))
            .Start("write");

        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(async () => await Builder()
            .AddAgent("writer", Agent("writer", Says("the draft")), isDefault: true)
            .AddWorkflow("publish", workflow)
            .BuildAsync());
        Assert.Contains("an approval that passes by itself", error.Message);
    }

    [Fact]
    public async Task AnUnansweredApproval_FailsOrApprovesAsChosen()
    {
        var (failing, sender) = await Publisher(Approved(TimeSpan.FromMilliseconds(200)));
        await using var first = failing;
        var timedOut = new TaskCompletionSource<WorkflowApprovalTimedOutEvent>();
        using var subscription = failing.Subscribe<WorkflowApprovalTimedOutEvent>(evt => timedOut.TrySetResult(evt));

        var result = await failing.RunWorkflowAsync("publish", "go").Completion.WaitAsync(Wait);

        Assert.Equal(WorkflowOutcome.Failed, result.Outcome);
        Assert.Contains("not answered", result.Error);
        Assert.Empty(sender.Calls);
        await timedOut.Task.WaitAsync(Wait);

        var (approving, _) = await Publisher(
            Approved(TimeSpan.FromMilliseconds(200), ApprovalTimeoutAction.Approve));
        await using var second = approving;
        var approved = await approving.RunWorkflowAsync("publish", "go").Completion.WaitAsync(Wait);
        Assert.True(approved.Success, approved.Error);
        Assert.Equal("sent", approved.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitingForApproval_EndsAsCancelled(bool dispose)
    {
        var (runtime, sender) = await Publisher(Approved());
        await using var disposal = runtime;
        var asked = NextApproval(runtime);
        var final = new TaskCompletionSource<WorkflowCompletedEvent>();
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(evt => final.TrySetResult(evt));
        using var cancel = new CancellationTokenSource();

        var run = runtime.RunWorkflowAsync("publish", "go", cancellationToken: cancel.Token);
        await asked;
        if (dispose)
            await runtime.DisposeAsync().AsTask().WaitAsync(Wait);
        else
            cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(Wait));
        Assert.Equal(WorkflowOutcome.Cancelled, (await final.Task.WaitAsync(Wait)).Outcome);
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task ALoopAsksAgainForEachNewOutput()
    {
        var writer = new ScriptedClient(call => $"draft {call + 1}");
        var reviewer = new ScriptedClient(call => call == 0 ? "revise" : "approved");
        await using var runtime = await Builder()
            .AddAgent("writer", Agent("writer", writer), isDefault: true)
            .AddAgent("reviewer", Agent("reviewer", reviewer))
            .AddWorkflow("loop", AgentWorkflow.Create("loop")
                .AddAgent("write", "writer", node => node.RequiresApproval())
                .AddAgent("review", "reviewer")
                .Start("write")
                .Output("write")
                .From("write").To("review").Done()
                .From("review").To("write").WhenContains("answer", "revise").Done())
            .BuildAsync();
        var asked = new ConcurrentQueue<string?>();
        using var subscription = runtime.Subscribe<WorkflowApprovalRequestedEvent>(async request =>
        {
            asked.Enqueue(request.Output);
            await runtime.RunAsync(request.Approve());
        });

        var result = await runtime.RunWorkflowAsync("loop", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("draft 2", result.Output);
        Assert.Equal(["draft 1", "draft 2"], asked);
    }

    [Fact]
    public async Task AWorkflowFile_RunsAgentNodes()
    {
        var critic = Says("criticism");
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: debate
            name: debate
            start: [optimist]
            config:
              threads:
                floor: { retention: Reuse }
            nodes:
              optimist: { agentId: optimist, thread: floor }
              critic: { agentId: critic, thread: floor }
            edges:
              - { from: optimist, to: critic }
            """,
            HpdConfigFormat.Yaml,
            new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;
        await using var runtime = await Builder()
            .AddAgent("optimist", Agent("optimist", Says("hopeful")), isDefault: true)
            .AddAgent("critic", Agent("critic", critic))
            .AddWorkflow("debate", config)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("debate", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("criticism", result.Output);
        Assert.Contains("hopeful", critic.Calls.Single());
        Assert.All(result.Threads, thread => Assert.Equal("wf.debate.floor", thread.ThreadId));
    }

    [Fact]
    public async Task UnknownWorkflowAndSession_AreErrors()
    {
        await using var runtime = await Builder()
            .AddAgent("researcher", Agent("researcher", Says("a")), isDefault: true)
            .AddAgent("writer", Agent("writer", Says("b")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var unknown = runtime.RunWorkflowAsync("nope", "go");
        await Assert.ThrowsAsync<WorkflowNotFoundException>(() => unknown.Completion.WaitAsync(Wait));
        await Assert.ThrowsAsync<WorkflowNotFoundException>(() => unknown.Started.WaitAsync(Wait));
        var run = runtime.RunWorkflowAsync("report", "go", "missing");
        await Assert.ThrowsAsync<KeyNotFoundException>(() => run.Completion.WaitAsync(Wait));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => run.Started.WaitAsync(Wait));
    }

    [Fact]
    public async Task ABrokenWorkflowStopsTheRuntimeFromBuilding()
    {
        async Task<string> Error(GraphBuilder workflow) => (await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => Builder()
                .AddAgent("writer", Agent("writer", Says("a")))
                .AddWorkflow("w", workflow)
                .BuildAsync())).Message;

        Assert.Contains("starts with", await Error(AgentWorkflow.Create("w").AddAgent("a", "writer")));
        Assert.Contains("no agent 'ghost'", await Error(AgentWorkflow.Create("w").AddAgent("a", "ghost").Start("a")));
        Assert.Contains("cannot be reached", await Error(AgentWorkflow.Create("w")
            .AddAgent("a", "writer").AddAgent("b", "writer").Start("a")));
        Assert.Contains("is the output", await Error(AgentWorkflow.Create("w")
            .AddAgent("a", "writer").AddAgent("b", "writer").AddAgent("c", "writer")
            .Start("a")
            .From("a").To("b").Done()
            .From("a").To("c").Done()));
        Assert.Contains("is not declared", await Error(AgentWorkflow.Create("w")
            .AddAgent("a", "writer", node => node.UseThread("floor")).Start("a")));
        Assert.Contains("no handler named", await Error(AgentWorkflow.Create("w")
            .AddHandlerNode("a", "a", "missing").Start("a")));
    }
}
