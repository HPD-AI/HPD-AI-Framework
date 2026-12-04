using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Storage;
using HPD.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>Does not answer until its caller gives up, as a model call interrupted by the application stopping.</summary>
public sealed class HangingClient : IChatClient
{
    public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("hang", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Called.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }
}

public sealed class WorkflowResumeTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-resume-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Each call stands for starting the application again over the same stored data.
    private Task<AgentRuntime> Start(
        IChatClient writer,
        IChatClient publisher,
        GraphBuilder? workflow = null)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowResumeTests).Assembly.GetName().Name!)
            .WithFileSessionStore(Path.Combine(_root, "sessions"))
            .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true)
            .AddAgent("publisher", new AgentConfig { Name = "publisher" }.WithChatClient(publisher));
        if (workflow is not null)
            builder.AddWorkflow("post", workflow);
        return builder.BuildAsync();
    }

    private static GraphBuilder Post(Action<AgentNodeSettings>? write = null) => AgentWorkflow.Create("post")
        .AddAgent("write", "writer", write)
        .AddAgent("publish", "publisher")
        .Start("write")
        .From("write").To("publish").Done();

    private static async Task<WorkflowApprovalRequestedEvent> Approval(AgentRuntime runtime, Func<WorkflowRun> start)
    {
        var asked = new TaskCompletionSource<WorkflowApprovalRequestedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<WorkflowApprovalRequestedEvent>(request => asked.TrySetResult(request));
        _ = start().Completion.ContinueWith(task => task.Exception, TaskScheduler.Default);
        return await asked.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task ARunWaitingForApprovalSurvivesARestart_WithoutRunningItsAgentAgain()
    {
        var writer = new EchoClient(_ => "the draft");
        var publisher = new EchoClient(_ => "published");
        WorkflowRunStart start;
        await using (var first = await Start(writer, publisher, Post(node => node.RequiresApproval())))
        {
            WorkflowRun? run = null;
            await Approval(first, () => run = first.RunWorkflowAsync("post", "Write."));
            start = await run!.Started;
        }

        await using var second = await Start(writer, publisher, Post(node => node.RequiresApproval()));
        var unfinished = Assert.Single(await second.WorkflowRuns.ListUnfinishedAsync(start.SessionId));
        Assert.Equal((start.RunId, "post", start.RootThreadId), (unfinished.RunId, unfinished.WorkflowId, unfinished.RootThreadId));

        WorkflowRun? resumed = null;
        var request = await Approval(second, () => resumed = second.WorkflowRuns.ResumeAsync(start.RunId));
        await Assert.ThrowsAsync<WorkflowRunClaimedException>(
            () => second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait));
        await second.RunAsync(request.Approve());
        var result = await resumed!.Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("published", result.Output);
        Assert.Equal(start.SessionId, result.SessionId);
        Assert.Single(writer.Calls);
        Assert.Equal("Write.\n\n[write]\nthe draft", publisher.Calls.Single().Message);
        Assert.Empty(await second.WorkflowRuns.ListUnfinishedAsync());
        await Assert.ThrowsAsync<WorkflowRunNotFoundException>(
            () => second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait));
    }

    [Fact]
    public async Task ARunStoppedInAnAgent_RunsOnlyThatAgentAndWhatFollows()
    {
        var writer = new EchoClient(_ => "the draft");
        var hanging = new HangingClient();
        WorkflowRunStart start;
        await using (var first = await Start(writer, hanging, Post()))
        {
            var run = first.RunWorkflowAsync("post", "Write.");
            await hanging.Called.Task.WaitAsync(Wait);
            start = await run.Started;
        }

        var publisher = new EchoClient(_ => "published");
        await using var second = await Start(writer, publisher, Post());
        var result = await second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("published", result.Output);
        Assert.Single(writer.Calls);
        Assert.Contains("the draft", publisher.Calls.Single().Message);
    }

    [Fact]
    public async Task AStoredWorkflowResumesWithTheRevisionItStartedWith()
    {
        static GraphConfig Config(string second) => GraphConfigSerializer.DeserializeConfig(
            $$"""
            graphId: post
            name: post
            start: [write]
            nodes:
              write: { agentId: writer, approval: { message: go } }
              publish: { agentId: {{second}} }
            edges:
              - { from: write, to: publish }
            """,
            HpdConfigFormat.Yaml,
            new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;
        var writer = new EchoClient(_ => "the draft");
        var publisher = new EchoClient(_ => "published");
        WorkflowRunStart start;
        await using (var first = await Start(writer, publisher))
        {
            await first.Workflows.CreateAsync("post", Config("publisher"));
            WorkflowRun? run = null;
            await Approval(first, () => run = first.RunWorkflowAsync("post", "Write."));
            start = await run!.Started;
        }

        await using var second = await Start(writer, publisher);
        await second.Workflows.UpdateAsync("post", Config("writer"));
        using var subscription = second.Subscribe<WorkflowApprovalRequestedEvent>(
            async request => await second.RunAsync(request.Approve()));
        var result = await second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("published", result.Output);
        Assert.Single(writer.Calls);
    }

    [Fact]
    public async Task OnlyARunTheApplicationStoppedIsKept()
    {
        var hanging = new HangingClient();
        await using var runtime = await Start(
            new EchoClient(message => message == "fail" ? throw new InvalidOperationException("no") : "ok"),
            hanging,
            Post());

        var failed = await runtime.RunWorkflowAsync("post", "fail").Completion.WaitAsync(Wait);
        using var cancel = new CancellationTokenSource();
        var cancelled = runtime.RunWorkflowAsync("post", "go", cancellationToken: cancel.Token);
        await hanging.Called.Task.WaitAsync(Wait);
        Assert.Single(await runtime.WorkflowRuns.ListUnfinishedAsync());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Completion.WaitAsync(Wait));

        Assert.False(failed.Success);
        Assert.Empty(await runtime.WorkflowRuns.ListUnfinishedAsync());
    }

    [Fact]
    public async Task AbandoningOrDeletingTheSessionRemovesARun()
    {
        var writer = new EchoClient(_ => "the draft");
        var starts = new List<WorkflowRunStart>();
        for (var i = 0; i < 2; i++)
        {
            await using var first = await Start(writer, writer, Post(node => node.RequiresApproval()));
            WorkflowRun? run = null;
            await Approval(first, () => run = first.RunWorkflowAsync("post", "Write."));
            starts.Add(await run!.Started);
        }

        await using var runtime = await Start(writer, writer, Post(node => node.RequiresApproval()));
        Assert.Equal(2, (await runtime.WorkflowRuns.ListUnfinishedAsync()).Count);
        Assert.True(await runtime.WorkflowRuns.CancelAsync(starts[0].RunId));
        Assert.False(await runtime.WorkflowRuns.CancelAsync(starts[0].RunId));
        await runtime.SessionStore.DeleteSessionAsync(starts[1].SessionId);

        Assert.Empty(await runtime.WorkflowRuns.ListUnfinishedAsync());
    }
}
