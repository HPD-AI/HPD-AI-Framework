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

    private static GraphBuilder Post() => AgentWorkflow.Create("post").AddAgent("write", "writer").Start("write");

    private Task<AgentRuntime> Start(IChatClient writer) => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowSavedRunConfigTests).Assembly.GetName().Name!)
        .WithFileSessionStore(Path.Combine(_root, "sessions"))
        .WithWorkflowStore(new JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
        .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true)
        .AddWorkflow("post", Post())
        .BuildAsync();

    private static WorkflowRunConfig Warm(float temperature) => new()
    {
        Target = WorkflowTarget.Node("write"),
        Clients = { Chat = new ChatClientConfig { Temperature = temperature } }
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
        var hanging = new HangingClient();
        WorkflowRunStart start;
        await using (var first = await Start(hanging))
        {
            var run = first.RunWorkflowAsync("post", "go", runConfigs: [Warm(0.2f)]);
            await hanging.Called.Task.WaitAsync(Wait);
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
            Clients = { Chat = new ChatClientConfig { Temperature = 0.3f, ConfigureOptions = _ => { } } }
        };
        var hanging = new HangingClient();
        WorkflowRunStart start;
        await using (var first = await Start(hanging))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => first.QueueWorkflowAsync(
                "post", "go", new WorkflowQueueOptions { RunConfigs = [inCode] }));
            var run = first.RunWorkflowAsync("post", "go", runConfigs: [inCode]);
            await hanging.Called.Task.WaitAsync(Wait);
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
        Assert.Equal(0.4f, (float)entry.Clients.Chat!.Temperature!);
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, entry.ClientInheritance!.Chat);
        Assert.Equal(new AgentClientInheritance().Realtime, entry.ClientInheritance.Realtime);
    }
}
