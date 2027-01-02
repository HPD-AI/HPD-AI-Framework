using System.Collections.Concurrent;
using HPD.Agent;
using HPD.Agent.Permissions;
using HPD.Agent.Workflows;
using HPD.Environment.Contracts;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Storage;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>Each of its functions has another agent work in its own way.</summary>
public sealed class CausesRunsHarness(CausesRunsHarness.Start start)
{
    public delegate Task Start(bool queued);

    [Workflow("Runs the registered workflow.", Name = "RunsIt")]
    public static WorkflowRef RunsIt() => WorkflowRef.FromId("one");

    [AIFunction]
    public async Task<string> StartsIt(string input) { await start(queued: false); return input; }

    [AIFunction]
    public async Task<string> QueuesIt(string input) { await start(queued: true); return input; }
}

/// <summary>What a run is limited to holds for the workflows it causes, whichever way it causes them.</summary>
public sealed class WorkflowLimitsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-limits-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private sealed class Evaluation(bool off) : IAgentRunEvaluationConfig
    {
        public bool IsOff => off;
        public IAgentRunEvaluationConfig Snapshot() => this;
    }

    [Theory]
    [InlineData("RunsIt", true)]
    [InlineData("RunsIt", false)]
    [InlineData("StartsIt", true)]
    [InlineData("StartsIt", false)]
    [InlineData("QueuesIt", true)]
    [InlineData("QueuesIt", false)]
    public async Task AWorkflowNode_IsEvaluatedOnlyWhenTheRunThatCausedItIs(string tool, bool off)
    {
        AgentRuntime runtime = null!;
        var lead = new ContentClient(call => call % 2 == 0
            ? [new FunctionCallContent($"call-{call}", tool, new Dictionary<string, object?> { ["input"] = "go" })]
            : [new TextContent("done")]);
        await using var built = runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowLimitsTests).Assembly.GetName().Name!)
            .WithPermissions(AuthorizationMode.Bypass)
            .AddAgent("lead", new AgentConfig { Name = "lead" }.WithChatClient(lead).WithToolHarness<CausesRunsHarness>(o =>
                o.UseDependency<CausesRunsHarness.Start>(async queued =>
                {
                    if (queued) await runtime.QueueWorkflowAsync("one", "go");
                    else await runtime.RunWorkflowAsync("one", "go");
                })), isDefault: true)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(ContentClient.Text("written")))
            .AddWorkflow("one", AgentWorkflow.Create("one").AddAgent("write", "writer").Start("write"))
            .BuildAsync();
        var turns = new ConcurrentDictionary<string, bool?>();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<MessageTurnStartedEvent>(turn =>
        {
            turns[turn.AgentName] = turn.EvaluationOff;
            if (turn.AgentName == "writer") written.TrySetResult();
        });

        await runtime.RunAsync("Go.", runConfig: new AgentRunConfig { Evaluations = new Evaluation(off) }).WaitAsync(Wait);
        await written.Task.WaitAsync(Wait);

        Assert.Equal(off ? true : null, turns["lead"]);
        Assert.Equal(off ? true : null, turns["writer"]);
    }

    private sealed class NamesOnly : IAgentEnvironment
    {
        public EnvironmentFeatures Features { get; } = new([]);

        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>A step of the application's own that has an agent work.</summary>
    private sealed class RunsAnAgent(Func<Task> run) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "runs-an-agent";

        public async Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            await run();
            return NodeExecutionResult.Success.Single(new Dictionary<string, object>(), TimeSpan.Zero, new NodeExecutionMetadata());
        }
    }

    private static AgentRunConfig Limited() => new()
    {
        Security = new AgentSecuritySettings
        {
            Approval = AgentApprovalPolicy.ReviewProtectedActions,
            Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny },
            PermissionOverrides = [new(new("Write"), true)]
        },
        Environment = new() { Name = "docs", Files = AgentFileAccess.ReadOnly, Internet = AgentInternetAccess.Blocked }
    };

    private static void AssertLimited(MessageTurnStartedEvent turn)
    {
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, turn.Security?.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, turn.Security?.Sandbox.Escape);
        Assert.Contains(new PermissionOverride(new("Write"), true), turn.Security!.PermissionOverrides);
        Assert.Equal((AgentFileAccess.ReadOnly, AgentInternetAccess.Blocked), (turn.Environment?.Files, turn.Environment?.Internet));
        Assert.Equal(new RunPlace("docs"), turn.Place);
    }

    // Each call stands for starting the application again over the same stored data.
    private async Task<AgentRuntime> Start(
        IChatClient lead, IChatClient writer, GraphBuilder? workflow, Func<bool, AgentRuntime, Task> start, Func<AgentRuntime, Task>? step = null)
    {
        AgentRuntime runtime = null!;
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowLimitsTests).Assembly.GetName().Name!)
            .WithPermissions()
            .WithFileSessionStore(Path.Combine(_root, "sessions"))
            .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
            .WithEnvironment(new NamesOnly())
            .AddEnvironment("docs", new NamesOnly())
            .AddWorkflowHandler(new RunsAnAgent(() => step?.Invoke(runtime) ?? Task.CompletedTask))
            .AddAgent("lead", new AgentConfig { Name = "lead" }.WithChatClient(lead).WithToolHarness<CausesRunsHarness>(o =>
                o.UseDependency<CausesRunsHarness.Start>(queued => start(queued, runtime))), isDefault: true)
            // It would approve everything by itself.
            .AddAgent("writer", new AgentConfig { Name = "writer", Security = new() { Approval = AgentApprovalPolicy.AutoApprove } }.WithChatClient(writer));
        if (workflow is not null)
            builder.AddWorkflow("one", workflow);
        return runtime = await builder.BuildAsync();
    }

    private static GraphBuilder Write() => AgentWorkflow.Create("one").AddAgent("write", "writer").Start("write");

    private static ContentClient Calls(string tool) => new(call => call % 2 == 0
        ? [new FunctionCallContent($"call-{call}", tool, new Dictionary<string, object?> { ["input"] = "go" })]
        : [new TextContent("done")]);

    private static async Task<MessageTurnStartedEvent> TurnOfWriter(AgentRuntime runtime, Func<Task> run)
    {
        var written = new TaskCompletionSource<MessageTurnStartedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<MessageTurnStartedEvent>(turn =>
        {
            if (turn.AgentName == "writer") written.TrySetResult(turn);
        });
        // Running a workflow by its tool asks first.
        using var approving = runtime.Subscribe<PermissionRequestEvent>(request => _ = runtime.RunAsync(new RespondInputEvent
        {
            Response = new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_once")
        }));
        await run().WaitAsync(Wait);
        return await written.Task.WaitAsync(Wait);
    }

    [Theory]
    [InlineData("RunsIt")]
    [InlineData("StartsIt")]
    [InlineData("QueuesIt")]
    public async Task ANode_IsLimitedAsTheRunThatCausedIt(string tool)
    {
        await using var runtime = await Start(Calls(tool), ContentClient.Text("written"), Write(), async (queued, app) =>
        {
            if (queued) await app.QueueWorkflowAsync("one", "go");
            else await app.RunWorkflowAsync("one", "go");
        });

        AssertLimited(await TurnOfWriter(runtime, () => runtime.RunAsync("Go.", runConfig: Limited())));
    }

    [Fact]
    public async Task AWorkflowNobodyLimited_IsNotLimited()
    {
        await using var runtime = await Start(Calls("QueuesIt"), ContentClient.Text("written"), Write(), (_, _) => Task.CompletedTask);

        var turn = await TurnOfWriter(runtime, () => runtime.QueueWorkflowAsync("one", "go"));

        Assert.Equal((null, null, null), (turn.Security, turn.Environment, turn.Place));
    }

    [Fact]
    public async Task AQueuedRun_IsLimitedAfterARestart_AndSoIsWhatAStepOfTheApplicationStarts()
    {
        static GraphBuilder Step() => AgentWorkflow.Create("one")
            .AddHandlerNode("step", "step", "runs-an-agent").AddAgent("write", "writer").Start("step").From("step").To("write").Done();
        WorkflowTicket ticket = null!;
        await using (var first = await Start(Calls("QueuesIt"), ContentClient.Text("early"), Step(), async (_, app) =>
            ticket = await app.QueueWorkflowAsync("one", "go", new() { DueAt = DateTimeOffset.UtcNow.AddHours(1) })))
            await first.RunAsync("Go.", runConfig: Limited()).WaitAsync(Wait);

        await using var second = await Start(
            Calls("QueuesIt"), ContentClient.Text("written"), Step(), (_, _) => Task.CompletedTask, app => app.RunAsync("Work.", agentId: "writer"));
        var turns = new ConcurrentQueue<MessageTurnStartedEvent>();
        using var subscription = second.Subscribe<MessageTurnStartedEvent>(turns.Enqueue);
        var result = await second.WorkflowRuns.ResumeAsync(ticket.RunId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, turns.Count);
        Assert.All(turns, AssertLimited);
    }

    [Fact]
    public async Task ARunResumedByALimitedRun_KeepsBothLimits()
    {
        string runId = null!;
        await using var runtime = await Start(Calls("StartsIt"), ContentClient.Text("written"), Write(), async (_, app) =>
        {
            if (runId is null)
                runId = (await app.QueueWorkflowAsync("one", "go", new() { DueAt = DateTimeOffset.UtcNow.AddHours(1) })).RunId;
            else
                await app.WorkflowRuns.ResumeAsync(runId);
        });
        await runtime.RunAsync("Go.", runConfig: new() { Environment = new() { Commands = false } }).WaitAsync(Wait);

        var turn = await TurnOfWriter(runtime, () => runtime.RunAsync("Go.", runConfig: Limited()));

        AssertLimited(turn with { Place = new("docs") });
        Assert.False(turn.Environment!.Commands);
        // It goes on where it was started.
        Assert.Null(turn.Place);
    }

    [Fact]
    public async Task AWorkflow_IsLimitedAlsoWhenTheFunctionThatStartedItDidNotWait()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkflowRun? run = null;
        var step = AgentWorkflow.Create("one").AddHandlerNode("step", "step", "runs-an-agent").AddAgent("write", "writer")
            .Start("step").From("step").To("write").Done();
        await using var runtime = await Start(Calls("StartsIt"), ContentClient.Text("written"), step, (_, app) =>
        {
            run = app.RunWorkflowAsync("one", "go");
            return Task.CompletedTask;
        }, _ => release.Task);

        var turn = await TurnOfWriter(runtime, async () =>
        {
            await runtime.RunAsync("Go.", runConfig: Limited());
            release.SetResult();
            await run!;
        });

        AssertLimited(turn);
    }
}
