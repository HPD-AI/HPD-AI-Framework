using System.Collections.Concurrent;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>Records the settings a turn runs with.</summary>
public sealed class SettingsProbe : IAgentMiddleware
{
    public ConcurrentQueue<(AgentRunConfig RunConfig, IReadOnlyList<SubAgentRunConfig>? SubAgents)> Seen { get; } = new();

    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        Seen.Enqueue((context.RunConfig, context.SubAgentRunConfigs));
        return Task.CompletedTask;
    }
}

public sealed class WorkflowRunSettingsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static AgentRuntimeBuilder Builder(params (string Name, IChatClient Client)[] agents)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowRunSettingsTests).Assembly.GetName().Name!);
        foreach (var (name, client) in agents)
        {
            builder.AddAgent(
                name,
                new AgentConfig { Name = name, SystemInstructions = $"You are {name}." }.WithChatClient(client),
                isDefault: name == agents[0].Name);
        }

        return builder;
    }

    private static GraphBuilder Chain(Action<AgentNodeSettings>? write = null) => AgentWorkflow.Create("report")
        .AddAgent("research", "researcher")
        .AddAgent("write", "writer", write)
        .Start("research")
        .From("research").To("write").Done();

    [Fact]
    public async Task SettingsStack_AndTheMostSpecificWins()
    {
        var researcher = ContentClient.Text("facts");
        var writer = ContentClient.Text("report");
        var workflow = Chain(node => node.WithRunConfig(new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.2 } },
                SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "Write plainly." }
            }))
            .WithRunConfig(new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.9, TopP = 0.5 } },
                SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "Be brief." }
            });
        await using var runtime = await Builder(("researcher", researcher), ("writer", writer))
            .AddWorkflow("report", workflow)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig { Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { MaxOutputTokens = 100, Seed = 1 } } },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Seed = 7 } },
                    SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "Today only." }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var research = researcher.Calls.Single();
        Assert.Equal(0.9f, research.Options!.Temperature);
        Assert.Equal(0.5f, research.Options.TopP);
        Assert.Equal(100, research.Options.MaxOutputTokens);
        Assert.Equal(1, research.Options.Seed);
        var write = writer.Calls.Single();
        Assert.Equal(0.2f, write.Options!.Temperature);
        Assert.Equal(0.5f, write.Options.TopP);
        Assert.Equal(100, write.Options.MaxOutputTokens);
        Assert.Equal(7, write.Options.Seed);
        // The agent's own instructions come first, then each layer's.
        var instructions = write.Instructions!;
        var order = new[] { "You are writer.", "Be brief.", "Write plainly.", "Today only." }
            .Select(text => instructions.IndexOf(text, StringComparison.Ordinal))
            .ToList();
        Assert.All(order, position => Assert.True(position >= 0, instructions));
        Assert.Equal(order.Order(), order);
        Assert.DoesNotContain("Today only.", research.Instructions);
    }

    [Fact]
    public async Task ToolGraphSetting_ReachesToolGraphNodes_AndIsIgnoredForTheOthers()
    {
        // A workflow's run settings reach every node; a node whose agent does not use ToolGraph runs without the
        // ToolGraph setting instead of failing with toolgraph_not_configured.
        var probe = new SettingsProbe();
        var researcher = ContentClient.Text("facts");
        var writer = ContentClient.Text("report");
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowRunSettingsTests).Assembly.GetName().Name!)
            .AddAgent("researcher", new AgentConfig { Name = "researcher" }.WithChatClient(researcher), isDefault: true)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer).WithToolGraph())
            .WithMiddleware(probe)
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [new WorkflowRunConfig { ToolGraph = new ToolGraphConfigOverrides { MaxSteps = 8 } }]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Single(researcher.Calls);
        Assert.Single(writer.Calls);
        var seen = probe.Seen.Select(static entry => entry.RunConfig.ToolGraph).ToList();
        Assert.Equal(2, seen.Count);
        Assert.Contains(seen, static toolGraph => toolGraph is null);
        Assert.Contains(seen, static toolGraph => toolGraph?.MaxSteps.Value == 8);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"permissionOverrides\":[]}")]
    public async Task WorkflowRunSecurityPreservesDefinitionAndEarlierEntryRestrictions(string security)
    {
        var probe = new SettingsProbe();
        var definitionPermission = new HPD.Agent.Permissions.PermissionOverride(new(FunctionName: "write"), true);
        using var json = System.Text.Json.JsonDocument.Parse($$"""
            [
              { "run": { "security": { "permissionOverrides": [
                { "selector": { "functionName": "publish" }, "requiresPermission": true }
              ] } } },
              { "node": "write", "run": { "security": {{security}} } }
            ]
            """);
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .WithMiddleware(probe)
            .AddWorkflow("report", Chain(node => node.WithRunConfig(new AgentRunConfig
            {
                Security = new AgentSecuritySettingsOverrides
                {
                    Sandbox = new AgentSandboxSettingsOverrides { Escape = AgentSandboxEscapePolicy.Deny },
                    PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(definitionPermission)
                }
            })))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go",
            runConfigs: WorkflowRunConfig.Read(json.RootElement)).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var applied = probe.Seen.Last().RunConfig.EffectiveSecurity();
        Assert.Equal(AgentSandboxEscapePolicy.Deny, applied.Sandbox.Escape);
        Assert.Collection(applied.PermissionOverrides,
            permission => Assert.Equal(definitionPermission, permission),
            permission =>
            {
                Assert.True(permission.RequiresPermission);
                Assert.Equal("publish", permission.Selector.FunctionName);
            });
    }

    // An entry that auto-approves (from code, or from a caller a host's authorizer let through) chooses the approval
    // policy, but it does not lift the definition's sandbox denial or drop its permission overrides.
    [Fact]
    public async Task AutoApprovingEntry_KeepsTheDefinitionsSandboxDenialAndPermissionOverrides()
    {
        var probe = new SettingsProbe();
        var definitionPermission = new HPD.Agent.Permissions.PermissionOverride(new(FunctionName: "write"), true);
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .WithMiddleware(probe)
            .AddWorkflow("report", Chain(node => node.WithRunConfig(new AgentRunConfig
            {
                Security = new AgentSecuritySettingsOverrides
                {
                    Sandbox = new AgentSandboxSettingsOverrides { Escape = AgentSandboxEscapePolicy.Deny },
                    PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(definitionPermission)
                }
            })))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var applied = probe.Seen.Last().RunConfig.EffectiveSecurity();
        Assert.Equal(AgentApprovalPolicy.AutoApprove, applied.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, applied.Sandbox.Escape);
        Assert.Equal([definitionPermission], applied.PermissionOverrides.ToArray());
    }

    [Fact]
    public async Task SecurityComesFromCode_AndANodeCanRestoreTheDefault()
    {
        var probe = new SettingsProbe();
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig
                {
                    Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
                    AllowUserQuestions = false,
                    RuntimeMiddleware = [probe]
                },
                new WorkflowRunConfig
                {
                    // Choosing the default is giving it: an empty security section gives nothing and changes nothing.
                    Target = WorkflowTarget.Node("write"),
                    Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.ReviewProtectedActions }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var turns = probe.Seen.ToList();
        Assert.Equal(AgentApprovalPolicy.AutoApprove, turns[0].RunConfig.EffectiveSecurity().Approval);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, turns[1].RunConfig.EffectiveSecurity().Approval);
        Assert.All(turns, turn => Assert.False(turn.RunConfig.AllowUserQuestions));
    }

    [Fact]
    public async Task SubagentSettingsReachTheNodesAgents_AndANodesListReplacesTheSharedOne()
    {
        var probe = new SettingsProbe();
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig
                {
                    RuntimeMiddleware = [probe],
                    SubAgents = [new SubAgentRunConfig { AllowUserQuestions = true }]
                },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    SubAgents = [new SubAgentRunConfig { AllowUserQuestions = false }]
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal([true, false], probe.Seen.Select(turn => turn.SubAgents!.Single().AllowUserQuestions == true));
    }

    [Fact]
    public async Task CallerSettingsCannotTakeAwayAHandoffTool()
    {
        var triage = ContentClient.Calls_(("handoff_to_tech", "{}"));
        await using var runtime = await Builder(("triage", triage), ("tech", ContentClient.Text("fixed")))
            .AddWorkflow("desk", AgentWorkflow.Create("desk")
                .AddAgent("triage", "triage", node => node.Handoff("tech", "Faults"))
                .AddAgent("tech", "tech")
                .Start("triage")
                .Output("tech")
                .From("triage").To("tech").WhenEquals("handoff_target", "tech").Done())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("desk", "go", runConfigs:
            [
                new WorkflowRunConfig
                {
                    Tools = new AgentToolsSettingsOverrides { Mode = ChatToolMode.None },
                    SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "Be kind." }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var call = triage.Calls.Single();
        Assert.Contains("handoff_to_tech", call.Tools);
        Assert.Equal(ChatToolMode.RequireAny, call.ToolMode);
        Assert.Contains("Be kind.", call.Instructions);
        Assert.Contains("Available Handoffs", call.Instructions);
    }

    private static GraphConfig File(string yaml) => GraphConfigSerializer.DeserializeConfig(
        yaml, HpdConfigFormat.Yaml, new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;

    [Fact]
    public async Task AFileSetsModelAndGeneration()
    {
        var writer = ContentClient.Text("report");
        await using var runtime = await Builder(("writer", writer))
            .AddWorkflow("one", File("""
                graphId: one
                name: one
                start: [write]
                config:
                  run: { clients: { chat: { temperature: 0.4, maxOutputTokens: 50, stopSequences: [END] } } }
                nodes:
                  write:
                    agentId: writer
                    run: { clients: { chat: { modelName: bigger } }, systemInstructions: { append: Be formal. } }
                """))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("one", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var call = writer.Calls.Single();
        Assert.Equal("bigger", call.Options!.ModelId);
        Assert.Equal(0.4f, call.Options.Temperature);
        Assert.Equal(50, call.Options.MaxOutputTokens);
        Assert.Equal(["END"], call.Options.StopSequences);
        Assert.Contains("Be formal.", call.Instructions);
    }

    [Fact]
    public async Task AFileSetsAnythingARunConfigHas()
    {
        var writer = ContentClient.Text("report");
        await using var runtime = await Builder(("writer", writer))
            .AddWorkflow("one", File("""
                graphId: one
                name: one
                start: [write]
                nodes:
                  write:
                    agentId: writer
                    run:
                      security: { approval: 1 }   # AutoApprove, written as core writes it
                      allowUserQuestions: false
                      clients: { chat: { temperature: 0.1 } }
                """))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("one", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(0.1f, writer.Calls.Single().Options!.Temperature);
    }

    [Theory]
    [InlineData("temperature: 0.1", "'temperature' could not be mapped")]
    [InlineData("clients: { chat: { temperatur: 0.1 } }", "temperatur")]
    [InlineData("clients: { chat: { temperature: hot } }", "run config is not valid")]
    public async Task AMistakeInARunConfigIsNamed(string setting, string expected)
    {
        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(async () => await Builder(
                ("writer", ContentClient.Text("x")))
            .AddWorkflow("one", File($$"""
                graphId: one
                name: one
                start: [write]
                nodes:
                  write:
                    agentId: writer
                    run: { {{setting}} }
                """))
            .BuildAsync());

        Assert.True(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
    }

    [Fact]
    public async Task RunConfigsThatMatchNothing_AreRefused()
    {
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var unknown = Assert.Throws<ArgumentException>(() =>
        {
            runtime.RunWorkflowAsync("report", "go",
                runConfigs: [new WorkflowRunConfig { Target = WorkflowTarget.Node("ghost") }]);
        });
        Assert.Contains("ghost", unknown.Message);
        Assert.Throws<ArgumentException>(() =>
        {
            runtime.RunWorkflowAsync("report", "go", runConfigs: [new WorkflowRunConfig(), new WorkflowRunConfig()]);
        });
    }

    [Fact]
    public void LayeringKeepsEverySettingALowerLayerMade()
    {
        var lower = new AgentRunConfig
        {
            AllowUserQuestions = true,
            EnableParentCommunication = true,
            Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
            SystemInstructions = new SystemInstructionsSettingsOverrides { Override = "base", Append = "one" },
            Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.3 } }
        };

        var layered = AgentRunConfig.Layer(
            lower, new AgentRunConfig { SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "two" } });

        Assert.True(layered.AllowUserQuestions);
        Assert.True(layered.EnableParentCommunication);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, layered.EffectiveSecurity().Approval);
        Assert.Equal("base", layered.SystemInstructions!.Override);
        Assert.Equal("one\ntwo", layered.SystemInstructions.Append);
        Assert.Equal(0.3, layered.Clients.Chat.GetValueOrDefault()!.Temperature.GetValueOrDefault());
        Assert.Equal("one", lower.SystemInstructions.Append);
        Assert.NotSame(lower.Clients, layered.Clients);
    }
}
