using System.Collections.Concurrent;
using HPD.Agent;
using HPD.Agent.Permissions;
using HPD.Agent.Workflows;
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

/// <summary>A run that is not evaluated has nothing it causes evaluated, whichever way it causes it.</summary>
public sealed class EvaluationOffTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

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
            .WithEventApplicationIdentity(typeof(EvaluationOffTests).Assembly.GetName().Name!)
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
}
