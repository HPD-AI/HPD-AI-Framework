using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Storage;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

public sealed class WorkflowQueueTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-queue-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static GraphBuilder Post() => AgentWorkflow.Create("post")
        .AddHandlerNode("pause", "pause", PausingStep.Name)
        .AddAgent("write", "writer")
        .Start("pause")
        .From("pause").To("write").Done();

    private static AgentRuntimeBuilder Builder(IChatClient writer, IWorkflowQueue? queue = null, PausingStep? step = null)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowQueueTests).Assembly.GetName().Name!)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true)
            .AddWorkflowHandler(step ?? new PausingStep(hold: false))
            .AddWorkflow("post", Post());
        if (queue is not null)
            builder.WithWorkflowQueue(queue);
        return builder;
    }

    // A queued run has no caller to await it; its record goes when it ends.
    private static async Task Finished(AgentRuntime runtime)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while ((await runtime.WorkflowRuns.ListUnfinishedAsync()).Count > 0)
            await Task.Delay(20, deadline.Token);
    }

    [Fact]
    public async Task AQueuedRunReturnsATicketAtOnce_AndRunsInItsSession()
    {
        var writer = new EchoClient(message => $"wrote {message}");
        await using var runtime = await Builder(writer).BuildAsync();
        var ended = new TaskCompletionSource<WorkflowCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(evt => ended.TrySetResult(evt));

        var ticket = await runtime.QueueWorkflowAsync("post", "tonight");
        var completed = await ended.Task.WaitAsync(Wait);
        await Finished(runtime);

        Assert.Equal("wrote tonight", completed.Output);
        Assert.Equal(ticket.SessionId, completed.SessionId);
        Assert.NotNull(await runtime.SessionStore.GetThreadAsync(new ThreadKey(ticket.SessionId, ticket.RootThreadId)));
    }

    [Fact]
    public async Task ALaterRunWaits_AndCanBeCancelledBeforeOrDuringIt()
    {
        var hanging = new HangingClient();
        await using var runtime = await Builder(hanging).BuildAsync();

        var later = await runtime.QueueWorkflowAsync(
            "post", "later", new WorkflowQueueOptions { DueAt = DateTimeOffset.UtcNow.AddHours(1) });
        await Task.Delay(200);
        Assert.False(hanging.Called.Task.IsCompleted);
        Assert.True(await runtime.WorkflowRuns.CancelAsync(later.RunId));
        Assert.False(await runtime.WorkflowRuns.CancelAsync(later.RunId));

        var now = await runtime.QueueWorkflowAsync("post", "now");
        await hanging.Called.Task.WaitAsync(Wait);
        Assert.True(await runtime.WorkflowRuns.CancelAsync(now.RunId));
        await Finished(runtime);
    }

    [Fact]
    public async Task OneKeyMakesOneRun()
    {
        var writer = new EchoClient(_ => "ok");
        await using var runtime = await Builder(writer).BuildAsync();
        var options = new WorkflowQueueOptions { IdempotencyKey = "report-today" };

        var tickets = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => runtime.QueueWorkflowAsync("post", "report", options)));
        await Assert.ThrowsAsync<WorkflowIdempotencyConflictException>(
            () => runtime.QueueWorkflowAsync("post", "something else", options));
        await Finished(runtime);

        Assert.Single(tickets.Distinct());
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task AJobTheRuntimeStoppedRunsOnTheNextOne()
    {
        // One queue and one set of stored data stand for what outlives the application.
        var queue = new InMemoryWorkflowQueue { RetryDelay = TimeSpan.FromMilliseconds(50) };
        AgentRuntimeBuilder Stored(IChatClient writer, PausingStep step) => Builder(writer, queue, step)
            .WithFileSessionStore(Path.Combine(_root, "sessions"))
            .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")));
        var holding = new PausingStep(hold: true);
        await using (var first = await Stored(new EchoClient(_ => "early"), holding).BuildAsync())
        {
            await first.QueueWorkflowAsync("post", "go");
            await holding.Reached.Task.WaitAsync(Wait);
        }

        var writer = new EchoClient(_ => "done");
        await using var second = await Stored(writer, new PausingStep(hold: false)).BuildAsync();
        await Finished(second);

        Assert.Single(writer.Calls);
    }

    private sealed class DurableQueue : IWorkflowQueue
    {
        private readonly InMemoryWorkflowQueue _inner = new();

        public StorePersistenceCapability PersistenceCapability => StorePersistenceCapability.RestartDurable;

        public Task<WorkflowTicket?> FindAsync(string key, string hash, CancellationToken ct = default) =>
            _inner.FindAsync(key, hash, ct);

        public Task<WorkflowTicket> EnqueueAsync(QueuedWorkflowRun run, CancellationToken ct = default) =>
            _inner.EnqueueAsync(run, ct);

        public Task<bool> CancelAsync(string runId, CancellationToken ct = default) => _inner.CancelAsync(runId, ct);

        public Task<IAsyncDisposable> StartAsync(IWorkflowJobRunner runner, CancellationToken ct = default) =>
            _inner.StartAsync(runner, ct);
    }

    [Fact]
    public async Task ADurableQueueNeedsDurableStores()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Builder(new EchoClient(_ => "x"), new DurableQueue()).BuildAsync());

        Assert.Contains("durable session store", error.Message);
    }
}
