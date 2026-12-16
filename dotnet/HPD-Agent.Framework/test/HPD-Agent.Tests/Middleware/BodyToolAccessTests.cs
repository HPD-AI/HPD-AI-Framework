using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Proposal 048 step 6.0: what a function body can see and do through its internal handle: the outer call's tool
/// list by name, activation of collapsed capabilities, and nested groups of an explicit kind with a plan link.
/// </summary>
public sealed class BodyToolAccessTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // ── Tool lookup ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task FindTool_ReturnsTheFunctionOfTheOuterCallsToolList_MergedWithServerTools()
    {
        AIFunction? visible = null, server = null, hidden = null, unknown = null;
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"x":{"type":"string"}}}""").RootElement.Clone();
        var returns = JsonDocument.Parse("""{"type":"object","properties":{"y":{"type":"number"}}}""").RootElement.Clone();
        var echo = HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("e"),
            new HPDAIFunctionFactoryOptions { Name = "Echo", SchemaProvider = () => schema, ReturnJsonSchema = returns });
        var serverTool = Tool("ServerTool");
        var outer = ContextTool("Outer", context =>
        {
            var body = context.BodyInvocations!;
            visible = body.FindTool("Echo");
            server = body.FindTool("ServerTool");
            hidden = body.FindTool("Add");
            unknown = body.FindTool("Nope");
            return Task.CompletedTask;
        });
        var (container, members) = Math(new List<string>());
        var coordinator = new InvocationCoordinator(
            new FunctionExecutionCore(new AgentMiddlewarePipeline([]), serverConfiguredTools: [serverTool]));

        var outcomes = await coordinator.ExecuteGroupAsync(
            Group("Outer"), new ChatOptions { Tools = [outer, echo, container] },
            new AgentRunConfig(), CreateAgentContext(), CancellationToken.None).WaitAsync(Limit);

        Assert.True(outcomes[0].Outcome.Disposition == FunctionInvocationDisposition.Success, outcomes[0].Exception?.ToString() + outcomes[0].Result);
        Assert.Same(echo, visible);
        Assert.True(visible!.ReturnJsonSchema!.Value.GetProperty("properties").TryGetProperty("y", out _));
        Assert.True(visible.JsonSchema.GetProperty("properties").TryGetProperty("x", out _));
        Assert.Same(serverTool, server);
        Assert.Null(hidden);
        Assert.Null(unknown);
    }

    [Fact]
    public async Task BodyHandle_RejectsLookupAndActivationAfterTheCallCompleted()
    {
        BodyInvocationScope? captured = null;
        var outer = ContextTool("Outer", context =>
        {
            captured = context.BodyInvocations;
            return Task.CompletedTask;
        });

        await Run(Coordinator(), Group("Outer"), [outer], CreateAgentContext()).WaitAsync(Limit);

        Assert.Throws<InvocationScopeClosedException>(() => captured!.FindTool("Outer"));
        await Assert.ThrowsAsync<InvocationScopeClosedException>(() => captured!.ActivateAsync(["Add"]));
    }

    // ── Activation ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Activate_HiddenToolsAndTheCapability_ActivatesOnce_AndStartsNothing()
    {
        var log = new List<string>();
        var fixture = Collapsed(log);
        var context = CreateAgentContext();
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        var outer = ContextTool("Outer", async body =>
            outcomes = await body.BodyInvocations!.ActivateAsync(["Add", "Subtract", "MathHarness", "Add", "Echo"]));

        await fixture.Run(Group("Outer"), outer, context).WaitAsync(Limit);

        // One activation for the whole request, however many names pointed at the capability.
        Assert.Equal([new ActivationOutcome("MathHarness", ActivationStatus.Activated)], outcomes);
        Assert.Empty(log);
        Assert.Contains("MathHarness", ExpandedContainers(context));
        Assert.Equal(context.GetInvocationScope().MaxConcurrentBodies, context.GetInvocationScope().AvailableBodyPermits);
    }

    [Fact]
    public async Task Activate_AnAlreadyActiveCapability_IsReportedAsSuch()
    {
        var fixture = Collapsed(new List<string>());
        var context = CreateAgentContext();
        ExpandedContainers(context, expand: "MathHarness");
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        var outer = ContextTool("Outer", async body =>
            outcomes = await body.BodyInvocations!.ActivateAsync(["Add", "MathHarness"]));

        await fixture.Run(Group("Outer"), outer, context).WaitAsync(Limit);

        Assert.Equal([new ActivationOutcome("MathHarness", ActivationStatus.AlreadyActive)], outcomes);
    }

    [Fact]
    public async Task Activate_UnknownQualifiedAndInexactNames_NeverExpand()
    {
        var fixture = Collapsed(new List<string>());
        var context = CreateAgentContext();
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        var outer = ContextTool("Outer", async body =>
            outcomes = await body.BodyInvocations!.ActivateAsync(
                ["NoSuchTool", "MathHarness.Add", "MathHarness:Add", "add", "mathharness", "Echo", "Outer", ""]));

        await fixture.Run(Group("Outer"), outer, context).WaitAsync(Limit);

        Assert.Empty(outcomes!);
        Assert.Empty(ExpandedContainers(context));
    }

    [Fact]
    public async Task Activate_HiddenToolNeedsRecovery_WhichTheRunConfigCanDisable()
    {
        var fixture = Collapsed(new List<string>());
        var context = CreateAgentContext();
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        var outer = ContextTool("Outer", async body =>
            outcomes = await body.BodyInvocations!.ActivateAsync(["Add"]));
        var noRecovery = new AgentRunConfig { Collapsing = new CollapsingConfigOverrides { EnableErrorRecovery = false } };

        await fixture.Coordinator.ExecuteGroupAsync(
            Group("Outer"), new ChatOptions { Tools = [outer, .. fixture.Visible] },
            noRecovery, context, CancellationToken.None).WaitAsync(Limit);

        Assert.Empty(outcomes!);
        Assert.Empty(ExpandedContainers(context));
    }

    [Fact]
    public async Task Activate_WithoutCollapsing_DoesNothing()
    {
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        var outer = ContextTool("Outer", async body =>
            outcomes = await body.BodyInvocations!.ActivateAsync(["Add"]));

        await Run(Coordinator(), Group("Outer"), [outer], CreateAgentContext()).WaitAsync(Limit);

        Assert.Empty(outcomes!);
    }

    [Fact]
    public async Task Activate_RunsAlongsideTheLane_WithTheOnlyBodyPermitHeld()
    {
        var log = new List<string>();
        var fixture = Collapsed(log, maxParallel: 1);
        var context = CreateAgentContext();
        IReadOnlyList<ActivationOutcome>? outcomes = null;
        IReadOnlyList<ToolInvocationResult>? nested = null;
        var outer = ContextTool("Outer", async body =>
        {
            outcomes = await body.BodyInvocations!.ActivateAsync(["Add"]);
            nested = await body.Invocations.SubmitGroupAsync(
                [new FunctionCallContent("n", "Echo", new Dictionary<string, object?>())]);
        });

        // Neither a lane deadlock nor a lane re-entry: the body does not hold the lane.
        await fixture.Run(Group("Outer"), outer, context).WaitAsync(Limit);

        Assert.Equal(ActivationStatus.Activated, Assert.Single(outcomes!).Status);
        Assert.True(Assert.Single(nested!).Succeeded);
        Assert.Equal(["echo"], log);
    }

    // ── Group kinds and plan link ────────────────────────────────────────────────────────────

    [Fact]
    public async Task NestedGroupKind_AndPlanLinks_AreVisibleInBeforeAndAfterFunction()
    {
        var probe = new Probe();
        var links = new PlanLink?[] { new("plan-1", "step-a", null, 0), new("plan-1", "step-b", "item-3", 2) };
        IReadOnlyList<ToolInvocationResult>? nested = null;
        InvocationIdentity? outerIdentity = null;
        var outer = ContextTool("Outer", async body =>
        {
            outerIdentity = body.InvocationIdentity;
            nested = await body.BodyInvocations!.SubmitGroupAsync(
                InvocationGroupKind.EachItems,
                [Call("A"), Call("B")], links);
        });
        var coordinator = Coordinator(probe);

        await Run(coordinator, Group("Outer"), [outer, Tool("A"), Tool("B")], CreateAgentContext()).WaitAsync(Limit);

        Assert.Equal(links, nested!.Select(result => result.Identity!.Plan));
        Assert.Equal(links, probe.Before.Where(p => p.Name is "A" or "B").Select(p => p.View.Current.Identity.Plan));
        Assert.Equal(links, probe.After.Where(p => p.Name is "A" or "B").Select(p => p.Identity.Plan));
        Assert.All(probe.Before.Where(p => p.Name is "A" or "B"), p =>
        {
            Assert.Equal(InvocationGroupKind.EachItems, p.View.Kind);
            Assert.Equal(outerIdentity!.InvocationId, p.View.ParentInvocation!.InvocationId);
        });
        Assert.All(probe.After.Where(p => p.Name is "A" or "B"), p => Assert.Equal(InvocationGroupKind.EachItems, p.Group.Kind));

        // The outer call and its model group are unchanged: a model batch of one, no plan link.
        var outerBefore = probe.Before.Single(p => p.Name == "Outer");
        Assert.Equal(InvocationGroupKind.Single, outerBefore.View.Kind);
        Assert.Null(outerBefore.View.Current.Identity.Plan);
    }

    [Fact]
    public async Task NestedPlanLayer_MayCarryLinksForSomeCallsOnly()
    {
        var probe = new Probe();
        IReadOnlyList<ToolInvocationResult>? nested = null;
        var outer = ContextTool("Outer", async body =>
            nested = await body.BodyInvocations!.SubmitGroupAsync(
                InvocationGroupKind.PlanLayer, [Call("A"), Call("B")],
                [new PlanLink("p", "s", null, 0), null]));

        await Run(Coordinator(probe), Group("Outer"), [outer, Tool("A"), Tool("B")], CreateAgentContext()).WaitAsync(Limit);

        Assert.Equal(new PlanLink("p", "s", null, 0), nested![0].Identity!.Plan);
        Assert.Null(nested[1].Identity!.Plan);
        Assert.All(probe.Before.Where(p => p.Name is "A" or "B"), p => Assert.Equal(InvocationGroupKind.PlanLayer, p.View.Kind));
    }

    [Fact]
    public async Task ModelCallsAndPublicNestedSubmissions_KeepTheirKinds_AndHaveNoPlanLink()
    {
        var probe = new Probe();
        IReadOnlyList<ToolInvocationResult>? nested = null;
        var outer = ContextTool("Outer", async body =>
            nested = await body.Invocations.SubmitGroupAsync([Call("A"), Call("B")]));
        var tools = new[] { outer, Tool("A"), Tool("B"), Tool("M1"), Tool("M2") };
        var coordinator = Coordinator(probe);

        await Run(coordinator, Group("Outer"), tools, CreateAgentContext()).WaitAsync(Limit);
        await Run(coordinator, Group("M1", "M2"), tools, CreateAgentContext()).WaitAsync(Limit);

        Assert.All(nested!, result => Assert.Null(result.Identity!.Plan));
        Assert.All(probe.Before.Where(p => p.Name is "A" or "B"), p => Assert.Equal(InvocationGroupKind.ModelBatch, p.View.Kind));
        Assert.All(probe.Before.Where(p => p.Name is "M1" or "M2"), p =>
        {
            Assert.Equal(InvocationGroupKind.ModelBatch, p.View.Kind);
            Assert.Null(p.View.ParentInvocation);
        });
        Assert.All(probe.Before, p => Assert.Null(p.View.Current.Identity.Plan));
        Assert.All(probe.After, p => Assert.Null(p.Identity.Plan));
    }

    [Fact]
    public async Task NestedPlanLinks_MustMatchTheCalls()
    {
        Exception? failure = null;
        var outer = ContextTool("Outer", async body =>
        {
            try
            {
                await body.BodyInvocations!.SubmitGroupAsync(
                    InvocationGroupKind.PlanLayer, [Call("A"), Call("B")], [new PlanLink("p", "s", null, 0)]);
            }
            catch (Exception exception) { failure = exception; }
        });

        await Run(Coordinator(), Group("Outer"), [outer, Tool("A"), Tool("B")], CreateAgentContext()).WaitAsync(Limit);

        Assert.IsType<ArgumentException>(failure);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static ImmutableHashSet<string> ExpandedContainers(AgentContext context, string? expand = null)
    {
        var view = context.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), [], new AgentRunConfig());
        if (expand is not null)
            view.UpdateMiddlewareState<ContainerMiddlewareState>(
                state => (state ?? new ContainerMiddlewareState()).WithExpandedContainer(expand));
        return view.GetMiddlewareState<ContainerMiddlewareState>()?.ExpandedContainers ?? ImmutableHashSet<string>.Empty;
    }

    private static (AIFunction Container, AIFunction[] Members) Math(List<string> log)
    {
        var members = new[] { "Add", "Subtract" }.Select(name =>
            CollapsedToolHarnessTestHelper.CreateToolHarnessMemberFunction(
                name, $"{name} function",
                (_, _) => { lock (log) log.Add(name.ToLowerInvariant()); return Task.FromResult<object?>($"{name} result"); },
                "MathHarness")).ToArray();
        return (CollapsedToolHarnessTestHelper.CreateContainerFunction("MathHarness", "Math", members), members);
    }

    private sealed record CollapsedFixture(InvocationCoordinator Coordinator, AITool[] Visible)
    {
        public Task Run(InvocationGroup group, AIFunction outer, AgentContext context) =>
            Coordinator.ExecuteGroupAsync(
                group, new ChatOptions { Tools = [outer, .. Visible] }, new AgentRunConfig(), context, CancellationToken.None);
    }

    private static CollapsedFixture Collapsed(List<string> log, int maxParallel = 2)
    {
        var (container, members) = Math(log);
        var echo = HPDAIFunctionFactory.Create(
            (_, _, _) => { lock (log) log.Add("echo"); return Task.FromResult<object?>("echo result"); },
            new HPDAIFunctionFactoryOptions { Name = "Echo" });
        var all = new List<AITool> { container, members[0], members[1], echo };
        var containerMiddleware = new ContainerMiddleware(all, ImmutableHashSet<string>.Empty,
            config: new CollapsingConfig { Enabled = true });
        var coordinator = new InvocationCoordinator(
            new FunctionExecutionCore(new AgentMiddlewarePipeline([containerMiddleware])),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = maxParallel });
        // The turn's tools: the collapsed container and the visible function; the members are hidden.
        return new CollapsedFixture(coordinator, [container, echo]);
    }

    private static FunctionCallContent Call(string name) =>
        new($"call-{name}", name, new Dictionary<string, object?>());

    private static InvocationGroup Group(params string[] names) =>
        InvocationGroup.ForModelCalls(
            names.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(Call(name))).ToList(),
            "execution-1");

    private static InvocationCoordinator Coordinator(params IAgentMiddleware[] middlewares) =>
        new(new FunctionExecutionCore(new AgentMiddlewarePipeline(middlewares)),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = 4 });

    private static Task<IReadOnlyList<FunctionExecutionOutcome>> Run(
        InvocationCoordinator coordinator, InvocationGroup group, IEnumerable<AIFunction> tools, AgentContext context) =>
        coordinator.ExecuteGroupAsync(
            group, new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), context, CancellationToken.None);

    private static AIFunction Tool(string name) =>
        HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>($"{name} result"),
            new HPDAIFunctionFactoryOptions { Name = name });

    private static AIFunction ContextTool(string name, Func<FunctionExecutionContext, Task> body) =>
        HPDAIFunctionFactory.Create(
            async (_, context, _) =>
            {
                await body(context);
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private sealed class Probe : IAgentMiddleware
    {
        public List<(string Name, InvocationGroupView View)> Before { get; } = [];
        public List<(string Name, InvocationGroupView Group, InvocationIdentity Identity)> After { get; } = [];

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            lock (Before) Before.Add((context.Group.Current.FunctionName!, context.Group));
            return Task.CompletedTask;
        }

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            lock (After) After.Add((context.Group.Current.FunctionName!, context.Group, context.InvocationIdentity));
            return Task.CompletedTask;
        }
    }
}
