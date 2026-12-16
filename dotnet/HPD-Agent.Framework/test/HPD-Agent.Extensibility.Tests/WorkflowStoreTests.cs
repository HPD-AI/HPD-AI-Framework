using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Storage;
using HPD.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

public sealed class WorkflowStoreTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly EchoClient _model = new(_ => "ok");

    private AgentRuntimeBuilder Builder(IChatClient? worker = null) =>
        new AgentRuntimeBuilder(TestProviders.Serving(_model))
            .WithEventApplicationIdentity(typeof(WorkflowStoreTests).Assembly.GetName().Name!)
            .AddAgent(
                "worker",
                new AgentConfig { Name = "worker", SystemInstructions = "worker" }.WithChatClient(worker ?? _model),
                isDefault: true);

    private static GraphConfig Config(string yaml) => GraphConfigSerializer.DeserializeConfig(
        yaml, HpdConfigFormat.Yaml, new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;

    // A workflow whose one node defines its own agent, so each revision has its own instructions.
    private static GraphConfig Writing(string instructions) => Config($$"""
        graphId: post
        name: post
        start: [write]
        nodes:
          write: { agent: {{Agent(instructions)}} }
        """);

    // The same, behind a step that waits for approval, so a run can be held between the two.
    private static GraphConfig Reviewed(string instructions) => Config($$"""
        graphId: post
        name: post
        start: [check]
        nodes:
          check: { agentId: worker, approval: { message: go } }
          write: { agent: {{Agent(instructions)}} }
        edges:
          - { from: check, to: write }
        """);

    private static string Agent(string instructions) =>
        $$"""{ name: writer, systemInstructions: {{instructions}}, clients: { chat: { provider: { key: test }, modelName: m } } }""";

    private static GraphConfig Registered(string agent = "worker") => Config($$"""
        graphId: one
        name: one
        start: [a]
        nodes:
          a: { agentId: {{agent}} }
        """);

    private string[] Instructions() => _model.Calls.Select(call => call.Options!.Instructions!.Trim()).ToArray();

    [Fact]
    public async Task AStoredWorkflowIsCreatedRunChangedAndDeleted()
    {
        await using var runtime = await Builder().BuildAsync();

        var created = await runtime.Workflows.CreateAsync("post", Writing("first"), "Writes posts.");
        var first = await runtime.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait);
        var updated = await runtime.Workflows.UpdateAsync("post", Writing("second"), created.Revision);
        var second = await runtime.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait);

        Assert.True(first.Success && second.Success, first.Error ?? second.Error);
        Assert.Equal(["first", "second"], Instructions());
        Assert.NotEqual(created.Revision, updated.Revision);
        Assert.Equal("Writes posts.", updated.Description);
        Assert.Equal($"wf.post.{updated.Revision}.write", second.Threads.Single().AgentId);
        // The agent of the revision nothing uses any more is gone.
        var gone = runtime.RunAsync(
            "hello", (await runtime.CreateSessionAsync()).SessionId, agentId: first.Threads.Single().AgentId);
        await Assert.ThrowsAnyAsync<Exception>(() => gone.WaitAsync(Wait));

        Assert.Equal(updated.Revision, (await runtime.Workflows.GetAsync("post"))!.Revision);
        Assert.Equal("post", Assert.Single(await runtime.Workflows.ListAsync()).Id);
        Assert.True(await runtime.Workflows.DeleteAsync("post"));
        Assert.False(await runtime.Workflows.DeleteAsync("post"));
        Assert.Null(await runtime.Workflows.GetAsync("post"));
        await Assert.ThrowsAsync<WorkflowNotFoundException>(
            () => runtime.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait));
    }

    [Fact]
    public async Task ARunKeepsTheRevisionItStartedWith()
    {
        await using var runtime = await Builder().BuildAsync();
        await runtime.Workflows.CreateAsync("post", Reviewed("first"));
        var asked = new TaskCompletionSource<WorkflowApprovalRequestedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<WorkflowApprovalRequestedEvent>(request => asked.TrySetResult(request));

        var waiting = runtime.RunWorkflowAsync("post", "go");
        var request = await asked.Task.WaitAsync(Wait);
        await runtime.Workflows.UpdateAsync("post", Writing("second"));
        var newer = await runtime.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait);
        await runtime.RunAsync(request.Approve());
        var older = await waiting.Completion.WaitAsync(Wait);

        Assert.True(older.Success && newer.Success, older.Error ?? newer.Error);
        // The first run's check, the new revision's only step, then the step the first run still had to do.
        Assert.Equal(["worker", "second", "first"], Instructions());
        Assert.NotEqual(
            older.Threads.Single(thread => thread.NodeId == "write").AgentId, newer.Threads.Single().AgentId);
    }

    [Fact]
    public async Task MistakesAreRefused()
    {
        await using var runtime = await Builder()
            .AddWorkflow("code", Registered())
            .BuildAsync();

        var code = (await runtime.Workflows.GetAsync("code"))!;
        Assert.Equal(WorkflowDefinitionSource.Code, code.Source);
        Assert.False(code.IsEditable);
        await Assert.ThrowsAsync<WorkflowReadOnlyException>(() => runtime.Workflows.CreateAsync("code", Registered()));
        await Assert.ThrowsAsync<WorkflowReadOnlyException>(() => runtime.Workflows.UpdateAsync("code", Registered()));
        await Assert.ThrowsAsync<WorkflowReadOnlyException>(() => runtime.Workflows.DeleteAsync("code"));

        Assert.Contains(
            "there is no agent 'ghost'",
            Assert.Single(await runtime.Workflows.ValidateAsync("w", Registered("ghost"))));
        var invalid = await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => runtime.Workflows.CreateAsync("w", Registered("ghost")));
        Assert.Single(invalid.Errors);
        Assert.Contains(
            "AgentWorkflow.FromFile",
            Assert.Single(await runtime.Workflows.ValidateAsync(
                "w", Config("graphId: w\nname: w\nstart: [a]\nnodes:\n  a: { agentFile: a.yaml }\n"))));

        var stored = await runtime.Workflows.CreateAsync("w", Registered());
        await Assert.ThrowsAsync<WorkflowExistsException>(() => runtime.Workflows.CreateAsync("w", Registered()));
        await runtime.Workflows.UpdateAsync("w", Writing("changed"), stored.Revision);
        await Assert.ThrowsAsync<WorkflowChangedException>(
            () => runtime.Workflows.UpdateAsync("w", Registered(), stored.Revision));
        await Assert.ThrowsAsync<WorkflowNotFoundException>(
            () => runtime.Workflows.UpdateAsync("nothing", Registered()));
        Assert.Equal(["code", "w"], (await runtime.Workflows.ListAsync()).Select(workflow => workflow.Id));
    }

    [Fact]
    public async Task DeletingAnAgentAWorkflowNames_FailsTheNextRun()
    {
        await using var runtime = await Builder().BuildAsync();
        await runtime.Agents.CreateAsync("helper", new AgentConfig
        {
            Name = "helper",
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" }, ModelName = "m" } }
        });
        await runtime.Workflows.CreateAsync("w", Registered("helper"));
        Assert.True((await runtime.RunWorkflowAsync("w", "go").Completion.WaitAsync(Wait)).Success);

        await runtime.Agents.DeleteAsync("helper");

        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => runtime.RunWorkflowAsync("w", "go").Completion.WaitAsync(Wait));
        Assert.Contains("there is no agent 'helper'", Assert.Single(error.Errors));
    }

    [Fact]
    public async Task AFileStoreKeepsWorkflowsAcrossRuntimes()
    {
        var root = Directory.CreateTempSubdirectory("hpd-workflow-store-").FullName;
        try
        {
            string revision;
            await using (var first = await Builder().WithWorkflowStore(new JsonGraphDefinitionStore(root)).BuildAsync())
                revision = (await first.Workflows.CreateAsync("post", Writing("kept"))).Revision;

            await using var second = await Builder().WithWorkflowStore(new JsonGraphDefinitionStore(root)).BuildAsync();
            Assert.Equal(revision, (await second.Workflows.GetAsync("post"))!.Revision);
            var result = await second.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait);

            Assert.True(result.Success, result.Error);
            Assert.Equal(["kept"], Instructions());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AToolCanNameAStoredWorkflow()
    {
        var lead = new ContentClient(call => call % 2 == 0
            ? [new FunctionCallContent($"call-{call}", "triage", new Dictionary<string, object?> { ["input"] = "x" })]
            : [new TextContent("done")]);
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowStoreTests).Assembly.GetName().Name!)
            .WithPermissions()
            .AddAgent(
                "lead",
                new AgentConfig { Name = "lead" }.WithChatClient(lead).WithToolHarness<NamedHarness>(),
                isDefault: true)
            .AddAgent("worker", new AgentConfig { Name = "worker" }.WithChatClient(new EchoClient(_ => "from the store")))
            .BuildAsync();
        await runtime.Workflows.CreateAsync("one", Registered());

        await runtime.RunAsync(
            "go",
            (await runtime.CreateSessionAsync()).SessionId,
            runConfig: new AgentRunConfig
            {
                Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove }
            }).WaitAsync(Wait);

        var result = lead.Calls.ElementAt(1).Messages.SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>().Single();
        Assert.Equal("from the store", result.Result!.ToString());
    }
}
