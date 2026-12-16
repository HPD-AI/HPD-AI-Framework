using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>
/// A workflow node's run config is written as exactly what it gives (with its resets), refuses what exists only in code, and
/// the six workflow layers fold with the same generated layering a subagent uses.
/// </summary>
public sealed class WorkflowLayeringTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static GraphChain Chain(Action<AgentNodeSettings>? write = null) => new(write);

    private sealed class GraphChain(Action<AgentNodeSettings>? write = null)
    {
        public HPD.Graph.Core.Builders.GraphBuilder Build() => AgentWorkflow.Create("report")
            .AddAgent("research", "researcher")
            .AddAgent("write", "writer", write)
            .Start("research")
            .From("research").To("write").Done();
    }

    private static AgentRuntimeBuilder Builder(IChatClient researcher, IChatClient writer, SettingsProbe? probe = null)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowLayeringTests).Assembly.GetName().Name!)
            .AddAgent("researcher", new AgentConfig { Name = "researcher" }.WithChatClient(researcher), isDefault: true)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer));
        return probe is null ? builder : builder.WithMiddleware(probe);
    }

    [Fact]
    public void ANodeConfigIsWrittenAsExactlyTheMembersItGives_AndTheirResets()
    {
        var config = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides
            {
                Chat = new ChatClientConfigOverrides { Temperature = 0.2, Resets = ["/topP"] }
            },
            Security = new AgentSecuritySettingsOverrides(),
            ToolOutputs = new ToolOutputConfigOverrides { Resets = ["/failureMode"] }
        };

        var written = NodeRunConfigs.Write(config, providers: null);

        Assert.Equal(["clients", "security", "toolOutputs"], written.Select(member => member.Key).Order());
        Assert.Equal(0.2, written["clients"]!["chat"]!["temperature"]!.GetValue<double>());
        Assert.Equal("/topP", written["clients"]!["chat"]!["resets"]![0]!.GetValue<string>());
        Assert.Equal("/failureMode", written["toolOutputs"]!["resets"]![0]!.GetValue<string>());
        // Giving security, even as an empty section, is choosing it; not giving it writes nothing.
        Assert.NotNull(written["security"]);
        Assert.Empty(NodeRunConfigs.Write(new AgentRunConfig(), providers: null));
        var untouched = NodeRunConfigs.Write(new AgentRunConfig { AllowUserQuestions = false }, providers: null);
        Assert.Equal(["allowUserQuestions"], untouched.Select(member => member.Key));
    }

    [Fact]
    public void ARunConfigWithARuntimeOnlyMemberIsRefused_NotSilentlyDropped()
    {
        var withFunction = new AgentRunConfig { Tools = new AgentToolsSettingsOverrides { Additional = System.Collections.Immutable.ImmutableArray.Create<AIFunction>(AIFunctionFactory.Create(() => "x", "t")) } };
        var withCallback = new AgentRunConfig { Streaming = new StreamingSettingsOverrides { Callback = OverrideValue<Func<HPD.Agent.AgentEvent, Task>?>.Of(_ => Task.CompletedTask) } };

        var error = Assert.Throws<AgentRunConfigurationException>(() => NodeRunConfigs.Write(withFunction, providers: null));

        Assert.Contains("tools.additional", error.Message);
        Assert.Equal("streaming.callback", NodeRunConfigs.RuntimeOnlyMember(withCallback));
        Assert.Throws<AgentRunConfigurationException>(() => NodeRunConfigs.Write(withCallback, providers: null));
        // A graph built in code keeps such a config as the object it was given and says so in its data.
        var kept = NodeRunConfigs.Keep(new GraphChain().Build(), "n", withFunction);
        Assert.Equal(NodeRunConfigs.InCode, kept.GetValue<string>());
    }

    [Fact]
    public void AnEntryReadFromDataIsWhatWasWritten_IncludingInheritanceAndResets()
    {
        using var json = JsonDocument.Parse("""
            [ { "node": "write",
                "run": { "clients": { "chat": { "modelName": "m", "resets": ["/temperature"] } }, "allowUserQuestions": true },
                "clientInheritance": { "chat": "useOwn", "decision": "fallbackToParent" } } ]
            """);

        var entries = WorkflowRunConfig.Read(json.RootElement);
        var written = JsonNode.Parse(RunConfigData.TryWrite(entries, providers: null)!)!.AsArray();

        var entry = Assert.Single(entries);
        Assert.Equal("m", entry.Clients.Chat.Value!.ModelName.Value);
        Assert.Equal(new[] { "/temperature" }, entry.Clients.Chat.Value.Resets.ToArray());
        Assert.True(entry.AllowUserQuestions);
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, entry.ClientInheritance!.For(ProviderClientFamily.Chat));
        Assert.True(entry.ClientInheritance.Gives(ProviderClientFamily.Decision));
        Assert.Equal("write", written[0]!["node"]!.GetValue<string>());
        Assert.Equal(["allowUserQuestions", "clients"], written[0]!["run"]!.AsObject().Select(member => member.Key).Order());
        Assert.Equal("useOwn", written[0]!["clientInheritance"]!["chat"]!.GetValue<string>());
        Assert.Equal("/temperature", written[0]!["run"]!["clients"]!["chat"]!["resets"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task ANodesResetsReturnItToItsAgentsDefinition_IgnoringWorkflowWideSettings()
    {
        var researcher = ContentClient.Text("facts");
        var writer = ContentClient.Text("report");
        var workflow = new GraphChain(node => node.WithRunConfig(new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Resets = ["/temperature"] } }
            }))
            .Build()
            .WithRunConfig(new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.9, TopP = 0.5 } }
            });
        await using var runtime = await Builder(researcher, writer).AddWorkflow("report", workflow).BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(0.9f, researcher.Calls.Single().Options!.Temperature);
        // The writer's own definition gives no temperature; the workflow-wide 0.9 is undone, the unrelated top-p stays.
        Assert.Null(writer.Calls.Single().Options!.Temperature);
        Assert.Equal(0.5f, writer.Calls.Single().Options!.TopP);
    }

    [Fact]
    public async Task ASandboxDenialCannotBeLiftedByALaterEntry_AndTheErrorNamesTheItemAndTheEntry()
    {
        var workflow = new GraphChain().Build();
        await using var runtime = await Builder(ContentClient.Text("facts"), ContentClient.Text("report"))
            .AddWorkflow("report", workflow).BuildAsync();

        var error = await Record.ExceptionAsync(() => runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig { Security = new AgentSecuritySettingsOverrides { Sandbox = new AgentSandboxSettingsOverrides { Escape = AgentSandboxEscapePolicy.Deny } } },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Security = new AgentSecuritySettingsOverrides { Sandbox = new AgentSandboxSettingsOverrides { Escape = AgentSandboxEscapePolicy.Ask } }
                }
            ]).Completion.WaitAsync(Wait));

        var configuration = Assert.IsType<AgentRunConfigurationException>(Unwrap(error));
        Assert.Equal("override_narrow_violation", configuration.Code);
        Assert.Contains("\"Deny\"", configuration.Message);
        Assert.Contains("workflowRunConfigs[0]", configuration.Message);
        Assert.Contains("workflowRunConfigs[1]", configuration.Message);
    }

    [Fact]
    public async Task ClientInheritanceFoldsAcrossEntries_AndAMoreSpecificEntryCanGoBackToFallingBack()
    {
        var workflow = new GraphChain().Build();
        var probe = new SettingsProbe();
        await using var runtime = await Builder(ContentClient.Text("facts"), ContentClient.Text("report"), probe)
            .AddWorkflow("report", workflow).BuildAsync();

        // Both entries are read; the node's entry returns chat to falling back to the parent, which the old merge could not do.
        var entries = new[]
        {
            new WorkflowRunConfig { ClientInheritance = new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.UseOwn, Decision = ClientFamilyInheritanceMode.UseOwn } },
            new WorkflowRunConfig { Target = WorkflowTarget.Node("write"), ClientInheritance = new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.FallbackToParent } }
        };
        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs: entries).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var layered = AgentClientInheritance.Layer(entries[0].ClientInheritance!, entries[1].ClientInheritance!, "workflowRunConfigs[0]", "workflowRunConfigs[1]");
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, layered.For(ProviderClientFamily.Chat));
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, layered.For(ProviderClientFamily.Decision));
    }

    private static Exception? Unwrap(Exception? error)
    {
        while (error is AggregateException { InnerExceptions.Count: 1 } aggregate)
            error = aggregate.InnerException;
        while (error is not null and not AgentRunConfigurationException && error.InnerException is not null)
            error = error.InnerException;
        return error;
    }
}
