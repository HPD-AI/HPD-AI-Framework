using HPD.Agent.Providers;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Storage;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>A run keeps the run configs it was given, through a queue and a restart.</summary>
public sealed class WorkflowSavedRunConfigTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-configs-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // A run is stopped in the step, which runs again on resume, and the agent after it runs with the configs.
    private static GraphBuilder Post() => AgentWorkflow.Create("post")
        .AddHandlerNode("pause", "pause", PausingStep.Name)
        .AddAgent("write", "writer")
        .Start("pause")
        .From("pause").To("write").Done();

    private Task<AgentRuntime> Start(IChatClient writer, PausingStep? step = null) => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowSavedRunConfigTests).Assembly.GetName().Name!)
        .WithFileSessionStore(Path.Combine(_root, "sessions"))
        .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
        .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true)
        .AddWorkflowHandler(step ?? new PausingStep(hold: false))
        .AddWorkflow("post", Post())
        .BuildAsync();

    private static WorkflowRunConfig Warm(float temperature) => new()
    {
        Target = WorkflowTarget.Node("write"),
        Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = temperature } }
    };

    private static async Task Finished(AgentRuntime runtime)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while ((await runtime.WorkflowRuns.ListUnfinishedAsync()).Count > 0)
            await Task.Delay(20, deadline.Token);
    }

    [Fact]
    public async Task AQueuedRunUsesItsRunConfigs()
    {
        var writer = new EchoClient(_ => "ok");
        await using var runtime = await Start(writer);

        await runtime.QueueWorkflowAsync("post", "go", new WorkflowQueueOptions { RunConfigs = [Warm(0.2f)] });
        await Finished(runtime);

        Assert.Equal(0.2f, writer.Calls.Single().Options!.Temperature);
    }

    [Theory]
    [InlineData(false, 0.2f)]
    [InlineData(true, 0.7f)]
    public async Task AResumedRunKeepsItsRunConfigs_UnlessGivenOthers(bool giveOthers, float expected)
    {
        var holding = new PausingStep(hold: true);
        WorkflowRunStart start;
        await using (var first = await Start(new EchoClient(_ => "early"), holding))
        {
            var run = first.RunWorkflowAsync("post", "go", runConfigs: [Warm(0.2f)]);
            await holding.Reached.Task.WaitAsync(Wait);
            start = await run.Started;
        }

        var writer = new EchoClient(_ => "ok");
        await using var second = await Start(writer);
        var result = await second.WorkflowRuns
            .ResumeAsync(start.RunId, giveOthers ? [Warm(0.7f)] : null)
            .Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, writer.Calls.Single().Options!.Temperature);
    }

    [Fact]
    public async Task ARunWhoseConfigsExistOnlyInCode_IsResumedWithThem_AndCannotBeQueued()
    {
        var inCode = new WorkflowRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.3f, ConfigureOptions = OverrideValue<Action<Microsoft.Extensions.AI.ChatOptions>?>.Of(_ => { }) } }
        };
        var holding = new PausingStep(hold: true);
        WorkflowRunStart start;
        await using (var first = await Start(new EchoClient(_ => "early"), holding))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => first.QueueWorkflowAsync(
                "post", "go", new WorkflowQueueOptions { RunConfigs = [inCode] }));
            var run = first.RunWorkflowAsync("post", "go", runConfigs: [inCode]);
            await holding.Reached.Task.WaitAsync(Wait);
            start = await run.Started;
        }

        var writer = new EchoClient(_ => "ok");
        await using var second = await Start(writer);
        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait));
        var result = await second.WorkflowRuns.ResumeAsync(start.RunId, [inCode]).Completion.WaitAsync(Wait);

        Assert.Contains("only in code", error.Message);
        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public void EntriesReadFromData()
    {
        using var json = JsonDocument.Parse("""
            [ { "node": "write", "run": { "clients": { "chat": { "temperature": 0.4 } } },
                "clientInheritance": { "chat": "UseOwn" } } ]
            """);

        var entry = Assert.Single(WorkflowRunConfig.Read(json.RootElement));

        Assert.Equal("write", entry.Target.NodeId);
        Assert.Equal(0.4f, (float)entry.Clients.Chat.GetValueOrDefault()!.Temperature.GetValueOrDefault()!);
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, entry.ClientInheritance!.For(ProviderClientFamily.Chat));
        Assert.Equal(new AgentClientInheritance().For(ProviderClientFamily.Realtime), entry.ClientInheritance.For(ProviderClientFamily.Realtime));
    }
}
