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
                Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.2 } },
                SystemInstructions = new SystemInstructionsSettings { Append = "Write plainly." }
            }))
            .WithRunConfig(new AgentRunConfig
            {
                Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.9, TopP = 0.5 } },
                SystemInstructions = new SystemInstructionsSettings { Append = "Be brief." }
            });
        await using var runtime = await Builder(("researcher", researcher), ("writer", writer))
            .AddWorkflow("report", workflow)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig { Clients = new ClientsSettings { Chat = new ChatClientSettings { MaxOutputTokens = 100, Seed = 1 } } },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Clients = new ClientsSettings { Chat = new ChatClientSettings { Seed = 7 } },
                    SystemInstructions = new SystemInstructionsSettings { Append = "Today only." }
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
        // The agent's own instructions come first. Append is a replaced setting (059): the most specific layer's text wins,
        // the less specific layers' text is not joined to it.
        var instructions = write.Instructions!;
        Assert.True(instructions.IndexOf("You are writer.", StringComparison.Ordinal) >= 0, instructions);
        Assert.True(instructions.IndexOf("Today only.", StringComparison.Ordinal) > instructions.IndexOf("You are writer.", StringComparison.Ordinal), instructions);
        Assert.DoesNotContain("Be brief.", instructions);
        Assert.DoesNotContain("Write plainly.", instructions);
        Assert.DoesNotContain("Today only.", research.Instructions);
        Assert.Contains("Be brief.", research.Instructions);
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
            [new WorkflowRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 8 } }]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Single(researcher.Calls);
        Assert.Single(writer.Calls);
        var seen = probe.Seen.Select(static entry => entry.RunConfig.ToolGraph).ToList();
        Assert.Equal(2, seen.Count);
        Assert.Contains(seen, static toolGraph => toolGraph is null);
        Assert.Contains(seen, static toolGraph => toolGraph?.MaxSteps == 8);
    }

    [Fact]
    public async Task AnEntrysReset_ReturnsOnlyItsNodeToTheDefinition()
    {
        var probe = new SettingsProbe();
        var workflow = Chain(node => node.WithRunConfig(new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 2 } }))
            .WithRunConfig(new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 1 } });
        await using var runtime = await Builder(("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .WithMiddleware(probe)
            .AddWorkflow("report", workflow)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [new WorkflowRunConfig { Target = WorkflowTarget.Node("write"), Resets = ["/toolOutputs/maxInlineResultBytes"] }]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var seen = probe.Seen.Select(static entry => entry.RunConfig).ToList();
        Assert.Contains(seen, static run => run.ToolOutputs?.MaxInlineResultBytes == 1 && run.Resets is null);
        Assert.Contains(seen, static run => run.ToolOutputs?.MaxInlineResultBytes is null && run.Resets?.SequenceEqual(["/toolOutputs/maxInlineResultBytes"]) == true);
    }

    [Fact]
    public async Task AnEntrysReset_CannotLiftWhatAnEarlierLayerNarrowed()
    {
        await using var runtime = await Builder(("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain(node => node.WithRunConfig(new AgentRunConfig
            {
                Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } }
            })))
            .BuildAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
                [new WorkflowRunConfig { Target = WorkflowTarget.Node("write"), Resets = ["/security/sandbox/escape"] }]).Completion.WaitAsync(Wait);
            if (!result.Success) throw new InvalidOperationException(result.Error);
        });
        Assert.Contains("security.sandbox.escape", error.ToString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"permissionOverrides\":[{\"selector\":{\"functionName\":\"write\"},\"requiresPermission\":true},{\"selector\":{\"functionName\":\"publish\"},\"requiresPermission\":true}]}")]
    public async Task WorkflowRunSecurityPreservesDefinitionAndEarlierEntryRestrictions(string security)
    {
        // permissionOverrides is Narrow: an entry that sets the list restates the definition's overrides and may add to them.
        var probe = new SettingsProbe();
        var definitionPermission = new HPD.Agent.Permissions.PermissionOverride(new(FunctionName: "write"), true);
        using var json = System.Text.Json.JsonDocument.Parse($$"""
            [
              { "node": "write", "run": { "security": { "permissionOverrides": [
                { "selector": { "functionName": "write" }, "requiresPermission": true },
                { "selector": { "functionName": "publish" }, "requiresPermission": true }
              ] } } },
              { "workflow": "report", "node": "write", "run": { "security": {{security}} } }
            ]
            """);
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .WithMiddleware(probe)
            .AddWorkflow("report", Chain(node => node.WithRunConfig(new AgentRunConfig
            {
                Security = new AgentSecuritySettings
                {
                    Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny },
                    PermissionOverrides = [definitionPermission]
                }
            })))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go",
            runConfigs: WorkflowRunConfig.Read(json.RootElement)).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var applied = probe.Seen.Last().RunConfig.Security!;
        Assert.Equal(AgentSandboxEscapePolicy.Deny, applied.Sandbox.Escape);
        Assert.Collection(applied.PermissionOverrides,
            permission => Assert.Equal(definitionPermission, permission),
            permission =>
            {
                Assert.True(permission.RequiresPermission);
                Assert.Equal("publish", permission.Selector.FunctionName);
            });
    }

    [Theory]
    [InlineData("{\"permissionOverrides\":[]}")]
    [InlineData("{\"permissionOverrides\":[{\"selector\":{\"functionName\":\"publish\"},\"requiresPermission\":true}]}")]
    public async Task WorkflowRunSecurity_ThatDropsAnEarlierEntrysOverride_IsRefused(string security)
    {
        using var json = System.Text.Json.JsonDocument.Parse($$"""
            [
              { "node": "write", "run": { "security": { "permissionOverrides": [
                { "selector": { "functionName": "write" }, "requiresPermission": true }
              ] } } },
              { "workflow": "report", "node": "write", "run": { "security": {{security}} } }
            ]
            """);
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var result = await runtime.RunWorkflowAsync("report", "go",
                runConfigs: WorkflowRunConfig.Read(json.RootElement)).Completion.WaitAsync(Wait);
            if (!result.Success) throw new InvalidOperationException(result.Error);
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
                Security = new AgentSecuritySettings
                {
                    Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny },
                    PermissionOverrides = [definitionPermission]
                }
            })))
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var applied = probe.Seen.Last().RunConfig.Security!;
        Assert.Equal(AgentApprovalPolicy.AutoApprove, applied.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, applied.Sandbox.Escape);
        Assert.Equal([definitionPermission], applied.PermissionOverrides.ToArray());
    }

    [Fact]
    public async Task SecurityComesFromCode_AndEachNodeSetsItsOwn()
    {
        var probe = new SettingsProbe();
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("report", "go", runConfigs:
            [
                new WorkflowRunConfig { AllowUserQuestions = false, RuntimeMiddleware = [probe] },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("research"),
                    Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
                },
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("write"),
                    Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.ReviewProtectedActions }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        var turns = probe.Seen.ToList();
        Assert.Equal(AgentApprovalPolicy.AutoApprove, turns[0].RunConfig.Security!.Approval);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, turns[1].RunConfig.Security!.Approval);
        Assert.All(turns, turn => Assert.False(turn.RunConfig.AllowUserQuestions));
    }

    private static readonly AgentSecuritySettings AutoApprove = new() { Approval = AgentApprovalPolicy.AutoApprove };

    // A config for every node cannot carry security, whichever workflow it names: a node's permissions are its agent's own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEntryForEveryNode_ThatSetsSecurity_IsRefusedWithATypedCode(bool named)
    {
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();
        var entry = new WorkflowRunConfig { Security = AutoApprove };
        if (named)
            entry.Workflow = WorkflowSelector.Registered("report");

        var refused = Assert.Throws<AgentRunConfigurationException>(() => runtime.RunWorkflowAsync("report", "go", runConfigs: [entry]));
        Assert.Equal("override_section_not_workflow_settable", refused.Code);
        Assert.Equal("run.security", refused.Path);
        await Assert.ThrowsAsync<AgentRunConfigurationException>(async () => await runtime.QueueWorkflowAsync(
            "report", "go", new WorkflowQueueOptions { RunConfigs = [entry] }));
    }

    [Fact]
    public async Task AnEntryForEveryNode_ThatResetsSecurity_IsRefused()
    {
        await using var runtime = await Builder(
                ("researcher", ContentClient.Text("facts")), ("writer", ContentClient.Text("report")))
            .AddWorkflow("report", Chain())
            .BuildAsync();

        var refused = Assert.Throws<AgentRunConfigurationException>(() => runtime.RunWorkflowAsync("report", "go",
            runConfigs: [new WorkflowRunConfig { Resets = ["/security/sandbox/escape"] }]));
        Assert.Equal("override_section_not_workflow_settable", refused.Code);
    }

    [Theory]
    [InlineData("""[{ "run": { "security": { "approval": "autoApprove" } } }]""")]
    [InlineData("""[{ "workflow": "report", "run": { "security": { "permissionOverrides": [] } } }]""")]
    [InlineData("""[{ "run": { "resets": ["/security/approval"] } }]""")]
    public void TheJsonReadPath_RefusesSecurityForEveryNode_WithTheSameCode(string json)
    {
        var refused = Assert.Throws<AgentRunConfigurationException>(
            () => WorkflowRunConfig.Read(System.Text.Json.JsonDocument.Parse(json).RootElement));
        Assert.Equal("override_section_not_workflow_settable", refused.Code);
    }

    [Fact]
    public void TheJsonReadPath_AcceptsSecurityForOneNode_AndEveryNodeStillTakesOtherSections()
    {
        var read = WorkflowRunConfig.Read(System.Text.Json.JsonDocument.Parse("""
            [
              { "run": { "clients": { "chat": { "temperature": 0.2 } } } },
              { "node": "write", "run": { "security": { "approval": "autoApprove" } } },
              { "workflow": "report", "node": "write", "run": { "security": { "approval": "autoApprove" } } }
            ]
            """).RootElement);

        Assert.Equal(3, read.Count);
        Assert.Null(read[0].Security);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, read[1].Security!.Approval);
        Assert.Equal("report", read[2].Workflow.Id);
    }

    [Fact]
    public void TheWorkflowsSharedRunConfig_CannotSetSecurity_InCode()
    {
        var refused = Assert.Throws<AgentRunConfigurationException>(() => Chain().WithRunConfig(new AgentRunConfig { Security = AutoApprove }));
        Assert.Equal("override_section_not_workflow_settable", refused.Code);
        Assert.Equal("workflow.run.security", refused.Path);
        Assert.Throws<AgentRunConfigurationException>(() => Chain().WithRunConfig(new AgentRunConfig { Resets = ["/security/approval"] }));
        _ = Chain(node => node.WithRunConfig(new AgentRunConfig { Security = AutoApprove }));
    }

    [Fact]
    public async Task TheWorkflowsSharedRunConfig_CannotSetSecurity_InAFile()
    {
        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(async () => await Builder(("writer", ContentClient.Text("x")))
            .AddWorkflow("one", File("""
                graphId: one
                name: one
                start: [write]
                config:
                  run: { security: { approval: autoApprove } }
                nodes:
                  write:
                    agentId: writer
                """))
            .BuildAsync());

        Assert.Contains("override_section_not_workflow_settable", error.Message);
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
                    Tools = new AgentToolsSettings { Mode = ChatToolMode.None },
                    SystemInstructions = new SystemInstructionsSettings { Append = "Be kind." }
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

    // The node's gate is the workflow's own setting, written beside the node, not in its run config.
    [Fact]
    public async Task AFileCanAutoApproveTheNodesGate()
    {
        var asked = new ConcurrentQueue<WorkflowApprovalRequestedEvent>();
        await using var runtime = await Builder(("writer", ContentClient.Text("report")))
            .AddWorkflow("one", File("""
                graphId: one
                name: one
                start: [write]
                nodes:
                  write:
                    agentId: writer
                    approval: { message: Ship it?, autoApprove: true }
                """))
            .BuildAsync();
        using var subscription = runtime.Subscribe<WorkflowApprovalRequestedEvent>(asked.Enqueue);
        var passed = new TaskCompletionSource<WorkflowApprovalAutoApprovedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var passes = runtime.Subscribe<WorkflowApprovalAutoApprovedEvent>(evt => passed.TrySetResult(evt));

        var result = await runtime.RunWorkflowAsync("one", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Empty(asked);
        Assert.Equal("Ship it?", (await passed.Task.WaitAsync(Wait)).Message);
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
                      security: { approval: autoApprove }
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
            Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove },
            SystemInstructions = new SystemInstructionsSettings { Text = "base", Append = "one" },
            Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.3 } }
        };

        var layered = AgentRunConfig.Layer(
            lower, new AgentRunConfig { SystemInstructions = new SystemInstructionsSettings { Append = "two" } });

        Assert.True(layered.AllowUserQuestions);
        Assert.True(layered.EnableParentCommunication);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, layered.Security.Approval);
        Assert.Equal("base", layered.SystemInstructions!.Text);
        Assert.Equal("two", layered.SystemInstructions.Append);
        Assert.Equal(0.3, layered.Clients.Chat!.Temperature);
        Assert.Equal("one", lower.SystemInstructions.Append);
        Assert.NotSame(lower.Clients, layered.Clients);
    }
}
