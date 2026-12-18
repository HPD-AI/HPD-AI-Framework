using HPD.Agent;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

public sealed class WorkflowFileTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-files-").FullName;
    private readonly EchoClient _model = new(_ => """{"names":["a"]}""");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private AgentRuntimeBuilder Builder() => new AgentRuntimeBuilder(TestProviders.Serving(_model))
        .WithEventApplicationIdentity(typeof(WorkflowFileTests).Assembly.GetName().Name!)
        .AddAgent("host", new AgentConfig { Name = "host" }.WithChatClient(new EchoClient(_ => "host")), isDefault: true);

    private static string Agent(string name) =>
        $$"""{ name: {{name}}, systemInstructions: { text: "You are {{name}}." }, clients: { chat: { provider: { key: test }, modelName: m } } }""";

    [Fact]
    public async Task AFileDefinesItsOwnAgents_InlineOrInFilesBesideIt()
    {
        Write("agents/editor.yaml", """
            name: editor
            systemInstructions: { text: You are the editor. }
            clients: { chat: { provider: { key: test }, modelName: m } }
            """);
        var file = Write("post.yaml", $$"""
            graphId: post
            name: post
            start: [write]
            nodes:
              write:
                agent: {{Agent("writer")}}
              edit:
                agentFile: agents/editor.yaml
              each:
                map:
                  over: $nodes.list.names
                  each: { agent: {{Agent("checker")}} }
              list:
                agent: {{Agent("lister")}}
                output: { type: object, properties: { names: { type: array, items: { type: string } } } }
            edges:
              - { from: write, to: edit }
              - { from: edit, to: list }
              - { from: list, to: each }
            """);
        await using var runtime = await Builder()
            .AddWorkflow("post", AgentWorkflow.FromFile(file))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("post", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(
            ["You are writer.", "You are the editor.", "You are lister.", "You are checker."],
            _model.Calls.Select(call => call.Options!.Instructions!.Trim()));
        // They belong to the workflow, so an application does not see them among its agents.
        var ids = (await runtime.Agents.ListAsync()).Select(agent => agent.Id);
        Assert.Equal(["host"], ids);
    }

    [Fact]
    public void AnAgentFileThatCannotBeLoadedNamesTheNodeAndThePath()
    {
        var file = Write("broken.yaml", """
            start: [a]
            nodes:
              a: { agentFile: agents/absent.yaml }
            """);

        var error = Assert.Throws<WorkflowInvalidException>(() => AgentWorkflow.FromFile(file));

        Assert.Contains("Node 'a': cannot load the agent file", error.Message);
        Assert.Contains(Path.Combine(_root, "agents", "absent.yaml"), error.Message);
    }

    [Fact]
    public async Task ANodeThatIsWrittenWrongStopsTheBuild()
    {
        var file = Write("broken.yaml", """
            start: [b]
            nodes:
              b: { agentId: host, agentFile: agents/absent.yaml }
              c: { agent: { name: c, temperature: 1 } }
            edges:
              - { from: b, to: c }
            """);

        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => Builder().AddWorkflow("broken", AgentWorkflow.FromFile(file)).BuildAsync());

        Assert.Contains("Node 'b':", error.Message);
        Assert.Contains("Node 'c': its agent is not valid.", error.Message);
    }

    [Fact]
    public async Task ALoadedFileCanBeSaved_WithItsAgentFilesAsPartOfIt()
    {
        var agent = Write("agents/editor.yaml", """
            name: editor
            systemInstructions: { text: You are the editor. }
            clients: { chat: { provider: { key: test }, modelName: m } }
            """);
        var file = Write("saved.yaml", """
            start: [edit]
            nodes:
              edit: { agentFile: agents/editor.yaml }
            """);
        await using var runtime = await Builder().BuildAsync();

        await runtime.Workflows.CreateAsync("saved", AgentWorkflow.FromFile(file));
        File.Delete(agent);
        var result = await runtime.RunWorkflowAsync("saved", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("You are the editor.", _model.Calls.Single().Options!.Instructions!.Trim());
        Assert.Equal(
            ["edit"],
            AgentWorkflow.Parse("start: [edit]\nnodes:\n  edit: { agentId: host }").Nodes.Keys);
    }

    [Fact]
    public async Task AnAgentFileNeedsAWorkflowFile_ButAWrittenAgentDoesNot()
    {
        var config = HPD.Graph.Abstractions.Serialization.GraphConfigSerializer.DeserializeConfig(
            """
            graphId: w
            name: w
            start: [a]
            nodes:
              a: { agentFile: editor.yaml }
            """,
            HPD.Serialization.HpdConfigFormat.Yaml,
            new() { NodeKinds = [new AgentNodeKind()] })!;

        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => Builder().AddWorkflow("w", config).BuildAsync());

        Assert.Contains("AgentWorkflow.FromFile", error.Message);
    }

    [Fact]
    public async Task AnInlineAgentCannotTakeTheIdOfARegisteredAgent()
    {
        var file = Write("w.yaml", $$"""
            graphId: w
            name: w
            start: [a]
            nodes:
              a: { agent: {{Agent("a")}} }
            """);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Builder()
            .AddAgent("wf.w.a", new AgentConfig { Name = "taken" })
            .AddWorkflow("w", AgentWorkflow.FromFile(file))
            .BuildAsync());

        Assert.Contains("wf.w.a", error.Message);
    }
}
