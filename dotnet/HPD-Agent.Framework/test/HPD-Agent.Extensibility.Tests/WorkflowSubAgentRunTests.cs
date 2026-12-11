using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Storage;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>A step takes subagent run configs beside its own, as a normal run does.</summary>
public sealed class WorkflowSubAgentRunTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-subagents-").FullName;
    private readonly SettingsProbe _probe = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static SubAgentRunConfig Questions(bool allowed) => new() { AllowUserQuestions = allowed };

    private AgentRuntimeBuilder Builder(IChatClient writer) => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowSubAgentRunTests).Assembly.GetName().Name!)
        .WithFileSessionStore(Path.Combine(_root, "sessions"))
        .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
        .WithMiddleware(_probe)
        .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true);

    private bool?[] Seen() => _probe.Seen.Select(turn => turn.SubAgents?.Single().AllowUserQuestions).ToArray();

    private static GraphBuilder Two() => AgentWorkflow.Create("two")
        .WithSubAgentRunConfigs(Questions(true))
        .AddAgent("first", "writer")
        .AddAgent("second", "writer", node => node.WithSubAgentRunConfigs(Questions(false)))
        .Start("first")
        .From("first").To("second").Done();

    [Fact]
    public async Task InCode_TheStepsListReplacesTheWorkflows_AndTheRunsReplacesBoth()
    {
        await using var runtime = await Builder(new EchoClient(_ => "ok")).AddWorkflow("two", Two()).BuildAsync();

        Assert.True((await runtime.RunWorkflowAsync("two", "go").Completion.WaitAsync(Wait)).Success);
        Assert.True((await runtime.RunWorkflowAsync("two", "go", runConfigs:
            [new WorkflowRunConfig { Target = WorkflowTarget.Node("first"), SubAgents = [Questions(false)] }])
            .Completion.WaitAsync(Wait)).Success);

        Assert.Equal([true, false, false, false], Seen());
    }

    [Fact]
    public async Task AFileWritesThem_AndTheySurviveBeingSaved()
    {
        var path = Path.Combine(_root, "two.yaml");
        File.WriteAllText(path, """
            start: [first]
            config:
              subAgentRuns: [ { allowUserQuestions: true } ]
            nodes:
              first: { agentId: writer }
              second:
                agentId: writer
                subAgentRuns: [ { allowUserQuestions: false } ]
            edges:
              - { from: first, to: second }
            """);
        await using var runtime = await Builder(new EchoClient(_ => "ok")).BuildAsync();
        await runtime.Workflows.CreateAsync("two", AgentWorkflow.FromFile(path));

        var result = await runtime.RunWorkflowAsync("two", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal([true, false], Seen());
    }

    [Fact]
    public async Task ARunKeepsTheOnesItWasGivenThroughAResume()
    {
        // Stopped in the step, which runs again on resume; the agent after it runs with the configs.
        static GraphBuilder One() => AgentWorkflow.Create("one")
            .AddHandlerNode("pause", "pause", PausingStep.Name)
            .AddAgent("write", "writer")
            .Start("pause")
            .From("pause").To("write").Done();
        var holding = new PausingStep(hold: true);
        WorkflowRunStart start;
        await using (var first = await Builder(new EchoClient(_ => "early"))
                         .AddWorkflowHandler(holding).AddWorkflow("one", One()).BuildAsync())
        {
            var run = first.RunWorkflowAsync("one", "go", runConfigs:
                [new WorkflowRunConfig { SubAgents = [Questions(false)] }]);
            await holding.Reached.Task.WaitAsync(Wait);
            start = await run.Started;
        }

        _probe.Seen.Clear();
        await using var second = await Builder(new EchoClient(_ => "ok"))
            .AddWorkflowHandler(new PausingStep(hold: false)).AddWorkflow("one", One()).BuildAsync();
        var result = await second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal([false], Seen());
    }
}
