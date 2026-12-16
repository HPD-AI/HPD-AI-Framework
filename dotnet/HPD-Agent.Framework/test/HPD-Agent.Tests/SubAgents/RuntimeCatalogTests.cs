using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

public sealed class RuntimeCatalogTests
{
    [Fact]
    public async Task HarnessSubAgent_RunsThroughTheRuntimeWithItsPermissions_InAPlainApp()
    {
        // One queue serves the parent and the child: both resolve the "test" provider to it.
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "support_escalation",
                    ["input"] = "help with this order"
                }
            }
        });
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");

        var agentStore = new InMemoryAgentStore();
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig()
                .WithToolHarness<CatalogTestHarness>())
            .BuildAsync();
        var first = (await agent.CreateSessionAsync()).Key;
        var sessionId = first.SessionId;

        await agent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Please escalate this.")],
            SessionId = sessionId,
            ThreadId = first.ThreadId,
            RunConfig = new AgentRunConfig { Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove } }
        });

        var parentEvents = await agent.SessionStore.CollectThreadEventsAsync(first);
        var invocation = Assert.Single(parentEvents!.OfType<SubAgentInvocationStartedEvent>());
        Assert.Equal("test/support-escalation", invocation.ChildAgentId);
        Assert.Contains(parentEvents!.OfType<SubAgentInvocationCompletedEvent>(), evt => evt.InvocationId == invocation.InvocationId);

        // The child was built by the runtime from its code definition plus the runtime's permissions.
        var child = await agent.Catalog.GetOrBuildAsync("test/support-escalation", CancellationToken.None);
        Assert.NotSame(agent, child);
        // Permissions are ordinary builder middleware: the child shares the runtime's instance.
        Assert.Same(
            (await agent.GetAgentAsync()).Middlewares.OfType<PermissionMiddleware>().Single(),
            child.Middlewares.OfType<PermissionMiddleware>().Single());
        Assert.Equal("Support Escalation", child.Config!.Name);
        Assert.Null(await agentStore.LoadAsync("test/support-escalation"));
    }

    [Fact]
    public async Task BuildAsync_KeepsHarnessSubAgentsOutOfTheAgentStore()
    {
        var agentStore = new InMemoryAgentStore();
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig()
                .WithToolHarness<CatalogTestHarness>())
            .BuildWithDefaultAgentAsync();

        Assert.Null(await agentStore.LoadAsync("test/support-escalation"));
        Assert.True(agent.Catalog.IsCodeOwned("test/support-escalation", out var owner));
        Assert.StartsWith("subagent:", owner);
    }

    [Fact]
    public async Task Disposal_DisposesTheAgentsTheRuntimeBuilt()
    {
        var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig()
                .WithToolHarness<CatalogTestHarness>())
            .BuildWithDefaultAgentAsync();
        var child = await agent.Catalog.GetOrBuildAsync("test/support-escalation", CancellationToken.None);

        await agent.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await child.RunAsync("after disposal"));
    }

    [Fact]
    public async Task TwoAgentsAnswerAlternateTurnsOnOneThread()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("from the default agent");
        client.EnqueueTextResponse("from the planner");
        client.EnqueueTextResponse("default again");
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent
        {
            Id = "planner",
            Config = new AgentConfig
            {
                Name = "Planner",
                SystemInstructions = "Plan the next step.",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }
        });
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();
        var seen = new List<string>();
        using var subscription = agent.Subscribe<TextDeltaEvent>(evt => { lock (seen) seen.Add(evt.Text); });

        var first = await agent.RunAsync("hello");
        var second = await agent.RunAsync("plan it", sessionId: first.Thread!.Value.SessionId, agentId: "planner");
        var third = await agent.RunAsync("thanks", sessionId: first.Thread!.Value.SessionId);

        Assert.Equal("from the planner", second.Text);
        Assert.Equal(first.Thread, second.Thread);
        Assert.Equal(first.Thread, third.Thread);
        var events = await agent.SessionStore.CollectThreadEventsAsync(first.Thread!.Value);
        var answeredBy = events!.OfType<ThreadExecutionStartedEvent>().Select(evt => evt.AgentId).ToList();
        Assert.Equal([(await agent.GetAgentAsync()).AgentId, "planner", (await agent.GetAgentAsync()).AgentId], answeredBy);
        lock (seen) Assert.Contains("from the planner", string.Concat(seen));
    }

    [Fact]
    public async Task RunningAnUnknownAgentId_Fails()
    {
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await agent.RunAsync("hi", agentId: "missing"));
    }

    [Fact]
    public async Task Definitions_ListCodeAndStoredWithTheirSource()
    {
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent { Id = "planner", Config = new AgentConfig { Name = "Planner" } });
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig()
                .WithToolHarness<CatalogTestHarness>())
            .BuildWithDefaultAgentAsync();

        var definitions = await agent.Agents.ListAsync();

        Assert.Equal(
            [((await agent.GetAgentAsync()).AgentId, AgentDefinitionSource.Code), ("test/support-escalation", AgentDefinitionSource.Code), ("planner", AgentDefinitionSource.Stored)],
            definitions.Select(definition => (definition.Id, definition.Source)));
        Assert.False(definitions[1].IsEditable);
        Assert.True(definitions[2].IsEditable);
    }

    [Fact]
    public async Task Definitions_RejectCodeOwnedIds()
    {
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig()
                .WithToolHarness<CatalogTestHarness>())
            .BuildAsync();

        // Harness subagents are declared when the declaring agent is built.
        var defaultAgent = await agent.GetAgentAsync();
        var harness = await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(() =>
            agent.Agents.CreateAsync("test/support-escalation", new AgentConfig()));
        var self = await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(() =>
            agent.Agents.UpdateAsync(defaultAgent.AgentId, new AgentConfig()));
        var delete = await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(() =>
            agent.Agents.DeleteAsync(defaultAgent.AgentId));
        Assert.Equal("test/support-escalation", harness.AgentId);
        Assert.Equal(AgentRuntimeCatalog.RuntimeOwner, self.Owner);
        Assert.Equal(defaultAgent.AgentId, delete.AgentId);
    }

    [Fact]
    public async Task Definitions_CreateRefusesATakenId()
    {
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();
        var config = new AgentConfig { Name = "Planner", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } };
        await agent.Agents.CreateAsync("planner", config);

        var taken = await Assert.ThrowsAsync<AgentDefinitionExistsException>(() =>
            agent.Agents.CreateAsync("planner", config));

        Assert.Equal("planner", taken.AgentId);
    }

    [Fact]
    public async Task Definitions_ValidateWithTheRuntimesLimits()
    {
        var limits = new HPD.Agent.Validation.AgentConfigValidationLimits { MaximumAgenticIterations = 20 };
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithDefinitionValidationLimits(limits)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();
        static AgentConfig Planner(int iterations) => new()
        {
            Name = "Planner",
            MaxAgenticIterations = iterations,
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        };
        var tooMany = Planner(50);

        Assert.NotEmpty(agent.Agents.Validate(tooMany));
        var create = await Assert.ThrowsAsync<HPD.Agent.Validation.ValidationException>(() =>
            agent.Agents.CreateAsync("planner", tooMany));
        Assert.NotEmpty(create.Errors);
        Assert.Null(await agent.Agents.GetAsync("planner"));

        await agent.Agents.CreateAsync("planner", Planner(10));
        await Assert.ThrowsAsync<HPD.Agent.Validation.ValidationException>(() =>
            agent.Agents.UpdateAsync("planner", tooMany));
    }

    [Fact]
    public async Task Definitions_UpdateTakesEffectOnTheNextRun()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("first");
        client.EnqueueTextResponse("second");
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();
        await agent.Agents.CreateAsync("planner", new AgentConfig
        {
            Name = "Planner v1",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        });
        await agent.RunAsync("plan", agentId: "planner");
        var before = await agent.Catalog.GetOrBuildAsync("planner", CancellationToken.None);

        await agent.Agents.UpdateAsync("planner", new AgentConfig
        {
            Name = "Planner v2",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        });
        await agent.RunAsync("plan again", agentId: "planner");
        var after = await agent.Catalog.GetOrBuildAsync("planner", CancellationToken.None);

        Assert.Equal("Planner v1", before.Config!.Name);
        Assert.Equal("Planner v2", after.Config!.Name);
        Assert.True(await agent.Agents.DeleteAsync("planner"));
        Assert.Null(await agent.Agents.GetAsync("planner"));
    }

    [Fact]
    public async Task BuilderMiddleware_ReachesEveryAgent_AndStartsAndStopsOnce()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("from the planner");
        var probe = new LifecycleProbe();
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent
        {
            Id = "planner",
            Config = new AgentConfig { Name = "Planner", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }
        });
        var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .WithMiddleware(probe)
            .AddAgent("HPD-Agent", ParentConfig())
            .BuildAsync();

        await agent.RunAsync("plan", agentId: "planner");
        var planner = await agent.Catalog.GetOrBuildAsync("planner", CancellationToken.None);
        await agent.DisposeAsync();

        Assert.Same(probe, planner.Middlewares.OfType<LifecycleProbe>().Single());
        Assert.Equal(["Planner"], probe.TurnsBy);
        Assert.Equal(1, probe.Starts);
        Assert.Equal(1, probe.Stops);
    }

    private sealed class LifecycleProbe : HPD.Agent.Middleware.IAgentMiddleware
    {
        public int Starts;
        public int Stops;
        public List<string> TurnsBy { get; } = [];

        public Task BeforeStartAsync(HPD.Agent.Middleware.BeforeStartContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Starts);
            return Task.CompletedTask;
        }

        public Task AfterStoppedAsync(HPD.Agent.Middleware.AfterStoppedContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }

        public Task BeforeMessageTurnAsync(HPD.Agent.Middleware.BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            lock (TurnsBy) TurnsBy.Add(context.AgentName);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task FromAgentId_NamesACodeAgent_WithoutAnAgentStore()
    {
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig().WithToolHarness<RuntimeAgentSubAgentHarness>(), isDefault: true)
            .AddAgent("planner", new AgentConfig
            {
                Name = "Planner",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

        var capabilities = await runtime.InspectCapabilitiesAsync("HPD-Agent");

        Assert.NotNull(capabilities);
    }

    [Fact]
    public async Task FromAgentId_NamesAStoredAgent()
    {
        var agentStore = new InMemoryAgentStore();
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig().WithToolHarness<RuntimeAgentSubAgentHarness>())
            .BuildAsync();
        await runtime.Agents.CreateAsync("planner", new AgentConfig
        {
            Name = "Planner",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        });

        var capabilities = await runtime.InspectCapabilitiesAsync("HPD-Agent");

        Assert.NotNull(capabilities);
    }

    [Fact]
    public async Task FromAgentId_NamingAnUnknownAgent_FailsTheParentBuild()
    {
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(new InMemoryAgentStore())
            .WithHostAutoApproval()
            .AddAgent("HPD-Agent", ParentConfig().WithToolHarness<RuntimeAgentSubAgentHarness>())
            .BuildAsync();

        var failure = await Assert.ThrowsAsync<AgentBuildFailedException>(
            () => runtime.InspectCapabilitiesAsync("HPD-Agent").AsTask());

        Assert.Contains("'planner'", failure.ToString());
        Assert.Contains("neither a code agent of this runtime nor a stored agent", failure.ToString());
    }

    private static AgentConfig ParentConfig() => new()
    {
        Name = "Support Parent",
        MaxAgenticIterations = 5,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };
}

/// <summary>Declares one code-owned subagent that runs on the parent's model client.</summary>
public sealed class CatalogTestHarness
{
    [SubAgent]
    public static SubAgent EscalationAgent() => SubAgent.FromConfig(
        "test/support-escalation",
        "support_escalation",
        "Escalates support questions to a specialist.",
        new AgentConfig { Name = "Support Escalation", SystemInstructions = "You are a support escalation specialist." },
        SubAgentContextPolicy.Fresh);
}

/// <summary>Declares a subagent that runs the runtime's agent "planner", whichever kind it is.</summary>
public sealed class RuntimeAgentSubAgentHarness
{
    [SubAgent]
    public static SubAgent Planner() => SubAgent.FromAgentId(
        "planner",
        "ask_planner",
        "Asks the planner for a plan.");
}
