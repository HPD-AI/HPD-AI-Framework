using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Proposal 048 phase 1d: the body-facing invocation handle, the captured catalog, revocation, whole-group
/// collapsing recovery (<c>replan_required</c>), the excluded-function set and derived plan input.
/// </summary>
public sealed class InvocationCatalogAndRecoveryTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static readonly InvocationIdentity Parent = new("parent-invocation", "execution-1", null, "parent-call", "parent-group", 0);

    // ── Body-facing handle ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task BodySubmission_UsesTheTurnsLaneAndBudget_AndLinksChildrenToTheOuterCall()
    {
        var probe = new Probe();
        var active = 0;
        var maxActive = 0;
        InvocationIdentity? outerIdentity = null;
        InvocationGroupResult? nested = null;
        var tools = new List<AIFunction>
        {
            Tool("ChildA", () => Track()),
            Tool("ChildB", () => Track()),
        };
        tools.Add(ContextTool("Orchestrator", async context =>
        {
            outerIdentity = context.InvocationIdentity;
            // The only body permit is held by this body; the nested group still progresses.
            nested = await context.Invocations.SubmitGroupAsync(
            [
                new FunctionCallContent("n-1", "ChildA", new Dictionary<string, object?>()),
                new FunctionCallContent("n-2", "ChildB", new Dictionary<string, object?>())
            ]);
        }));
        async Task Track()
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref active);
        }
        var coordinator = Coordinator([probe], maxParallel: 1);
        var context = CreateAgentContext();

        var outcomes = await Run(coordinator, Group("Orchestrator"), tools, context).WaitAsync(Limit);

        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(outcomes).Outcome.Disposition);
        Assert.NotNull(nested);
        Assert.Equal(["n-1", "n-2"], nested!.Select(r => r.CallId));
        Assert.All(nested, result =>
        {
            Assert.True(result.Succeeded);
            Assert.Equal(outerIdentity!.InvocationId, result.Identity!.ParentInvocationId);
            Assert.Equal(outerIdentity.ExecutionId, result.Identity.ExecutionId);
            Assert.NotEqual(outerIdentity.InvocationId, result.Identity.InvocationId);
        });
        Assert.Null(nested.ReplanRequired);
        // One lane and one budget: concurrency one, and no phases overlapped.
        Assert.Equal(1, maxActive);
        Assert.Equal(1, probe.MaxActivePhases);
        Assert.Equal(1, context.GetInvocationScope().AvailableBodyPermits);

        // The admission views of the children name the outer call as parent invocation and share one group.
        var childViews = probe.Views.Where(v => v.Name.StartsWith("Child", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, childViews.Count);
        Assert.All(childViews, v => Assert.Equal(outerIdentity!.InvocationId, v.View.ParentInvocation!.InvocationId));
        Assert.Equal(InvocationGroupKind.PlanLayer, childViews[0].View.Kind);
        Assert.Equal(childViews[0].View.GroupId, childViews[1].View.GroupId);
        Assert.NotEqual(Probe.GroupOf(probe, "Orchestrator"), childViews[0].View.GroupId);
    }

    [Fact]
    public async Task BodyHandle_RejectsUseAfterTheOuterCallCompleted()
    {
        IToolInvocationScope? captured = null;
        var tools = new List<AIFunction>
        {
            Tool("Child", null),
            ContextTool("Outer", context =>
            {
                captured = context.Invocations;
                return Task.CompletedTask;
            })
        };
        var coordinator = Coordinator([new Probe()], maxParallel: 2);

        await Run(coordinator, Group("Outer"), tools, CreateAgentContext()).WaitAsync(Limit);

        var closed = await Assert.ThrowsAsync<InvocationScopeClosedException>(() => captured!.SubmitGroupAsync(
            [new FunctionCallContent("late", "Child", new Dictionary<string, object?>())]));
        Assert.Equal(InvocationScopeClosedException.ClosedCode, closed.Code);
    }

    [Fact]
    public async Task BodyHandle_ResolvesNestedNamesAgainstTheCatalogCapturedForTheOuterCall()
    {
        InvocationGroupResult? nested = null;
        var tools = new List<AIFunction>
        {
            Tool("InCatalog", null),
            ContextTool("Outer", async context =>
            {
                nested = await context.Invocations.SubmitGroupAsync(
                [
                    new FunctionCallContent("a", "InCatalog", new Dictionary<string, object?>()),
                    new FunctionCallContent("b", "NotInCatalog", new Dictionary<string, object?>())
                ]);
            })
        };
        var coordinator = Coordinator([new Probe()], maxParallel: 2);

        await Run(coordinator, Group("Outer"), tools, CreateAgentContext()).WaitAsync(Limit);

        Assert.True(nested![0].Succeeded);
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, nested[1].Outcome.Disposition);
    }

    [Fact]
    public async Task BodyHandle_RejectsAForeignParentInvocation()
    {
        Exception? failure = null;
        var tools = new List<AIFunction>
        {
            Tool("Child", null),
            ContextTool("Outer", async context =>
            {
                try
                {
                    await context.Invocations.SubmitGroupAsync(
                        [new FunctionCallContent("x", "Child", new Dictionary<string, object?>())],
                        parentInvocation: Parent);
                }
                catch (Exception exception) { failure = exception; }
            })
        };

        await Run(Coordinator([new Probe()], 2), Group("Outer"), tools, CreateAgentContext()).WaitAsync(Limit);

        Assert.IsType<ArgumentException>(failure);
    }

    // ── Catalog revocation ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RevokedFunction_IsNeverAdmitted_AndEndsUnknownTarget()
    {
        var log = new List<string>();
        var context = CreateAgentContext();
        var probe = new Probe { OnAdmit = name => { if (name == "Alpha") context.GetInvocationScope().RevokeCatalogEntries(["Beta"]); } };
        var tools = new[] { Tool("Alpha", () => Log(log, "Alpha")), Tool("Beta", () => Log(log, "Beta")) };

        var outcomes = await Run(Coordinator([probe], 4), Group("Alpha", "Beta"), tools, context);

        Assert.Equal(FunctionInvocationDisposition.Success, outcomes[0].Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcomes[1].Outcome.Disposition);
        Assert.Equal("catalog_revoked", outcomes[1].Outcome.ReasonCode);
        Assert.Equal(["Alpha"], log);
        Assert.DoesNotContain("Beta", probe.Admitted);
    }

    [Fact]
    public async Task FunctionRevokedAfterAdmission_DoesNotRun()
    {
        var log = new List<string>();
        var context = CreateAgentContext();
        // Gamma is admitted last; by then Alpha is admitted. Revoking Alpha then stops it before its body.
        var probe = new Probe { OnAdmit = name => { if (name == "Gamma") context.GetInvocationScope().RevokeCatalogEntries(["Alpha"]); } };
        var tools = new[] { Tool("Alpha", () => Log(log, "Alpha")), Tool("Gamma", () => Log(log, "Gamma")) };

        var outcomes = await Run(Coordinator([probe], 4), Group("Alpha", "Gamma"), tools, context);

        Assert.Equal("catalog_revoked", outcomes[0].Outcome.ReasonCode);
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcomes[0].Outcome.Disposition);
        Assert.Equal(FunctionBodySettlement.NotStarted, outcomes[0].Settlement);
        Assert.Equal(FunctionInvocationDisposition.Success, outcomes[1].Outcome.Disposition);
        Assert.Equal(["Gamma"], log);
    }

    // ── Excluded functions ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GroupUnderAParent_RejectsExcludedFunctions_WithTypedInvalidInput()
    {
        var log = new List<string>();
        var tools = new[]
        {
            Tool("execute_tool_graph", () => Log(log, "graph")),
            Tool("Parent", () => Log(log, "parent")),
            Tool("HostExcluded", () => Log(log, "host")),
            Tool("Fine", () => Log(log, "fine"))
        };
        var coordinator = Coordinator([new Probe()], 4, excluded: ["HostExcluded"]);

        var result = await coordinator.ExecuteGroupWithResultAsync(
            NestedGroup("execute_tool_graph", "Parent", "HostExcluded", "Fine"),
            new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);

        Assert.Null(result.ReplanRequired);
        foreach (var index in new[] { 0, 1, 2 })
        {
            Assert.Equal(FunctionInvocationDisposition.InvalidInput, result.Outcomes[index].Outcome.Disposition);
            Assert.Equal("excluded_tool", result.Outcomes[index].Outcome.ReasonCode);
        }
        Assert.Equal(FunctionInvocationDisposition.Success, result.Outcomes[3].Outcome.Disposition);
        Assert.Equal(["fine"], log);
    }

    [Fact]
    public async Task ModelBatches_AreNotAffectedByTheExclusionSet()
    {
        var tools = new[] { Tool("Parent", null), Tool("HostExcluded", null) };

        var outcomes = await Run(Coordinator([new Probe()], 4, excluded: ["HostExcluded"]),
            Group("Parent", "HostExcluded"), tools, CreateAgentContext());

        Assert.All(outcomes, outcome => Assert.Equal(FunctionInvocationDisposition.Success, outcome.Outcome.Disposition));
    }

    // ── Collapsing recovery ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GroupNamingCollapsedCapabilities_ReturnsReplanRequired_AndStartsNothing()
    {
        var log = new List<string>();
        var fixture = Collapsed(log);
        var context = CreateAgentContext();

        var result = await fixture.Coordinator.ExecuteGroupWithResultAsync(
            NestedGroup("Add", "Echo", "Subtract", "MathHarness"),
            fixture.Options, new AgentRunConfig(), context, CancellationToken.None);

        // Not even the valid independent call ran.
        Assert.Empty(log);
        Assert.All(result.Outcomes, outcome =>
        {
            Assert.Equal(FunctionInvocationDisposition.ShortCircuited, outcome.Outcome.Disposition);
            Assert.Equal("replan_required", outcome.Outcome.ReasonCode);
            Assert.Equal(FunctionBodySettlement.NotStarted, outcome.Settlement);
            Assert.NotNull(outcome.Identity);
        });
        var replan = result.ReplanRequired!;
        // One activation for the whole group, however many calls named the capability.
        var activation = Assert.Single(replan.Activations);
        Assert.Equal(new ActivationOutcome("MathHarness", ActivationStatus.Activated), activation);
        Assert.Equal(["Add", "Subtract", "MathHarness"], replan.AffectedCalls.Select(call => call.FunctionName));
        Assert.Equal(
            [ReplanTargetKind.HiddenTool, ReplanTargetKind.HiddenTool, ReplanTargetKind.ActivationCapability],
            replan.AffectedCalls.Select(call => call.Kind));
        Assert.All(replan.AffectedCalls, call => Assert.Equal("MathHarness", call.Capability));
        Assert.Equal(
            result.Outcomes.Where(o => o.CallId != "call-Echo").Select(o => o.Identity!.InvocationId),
            replan.AffectedCalls.Select(call => call.Identity!.InvocationId));

        var state = context.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), [], new AgentRunConfig())
            .GetMiddlewareState<ContainerMiddlewareState>()!;
        Assert.Contains("MathHarness", state.ExpandedContainers);
    }

    [Fact]
    public async Task UnknownQualifiedAndInexactNames_NeverAuthorizeExpansion()
    {
        var log = new List<string>();
        var fixture = Collapsed(log);
        var context = CreateAgentContext();

        var result = await fixture.Coordinator.ExecuteGroupWithResultAsync(
            NestedGroup("Echo", "NoSuchTool", "MathHarness.Add", "add"),
            fixture.Options, new AgentRunConfig(), context, CancellationToken.None);

        Assert.Null(result.ReplanRequired);
        Assert.Equal(["echo"], log);
        Assert.Equal(FunctionInvocationDisposition.Success, result.Outcomes[0].Outcome.Disposition);
        Assert.All(result.Outcomes.Skip(1), outcome =>
            Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcome.Outcome.Disposition));
        var state = context.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), [], new AgentRunConfig())
            .GetMiddlewareState<ContainerMiddlewareState>();
        Assert.True(state is null || state.ExpandedContainers.IsEmpty);
    }

    [Fact]
    public async Task ExcludedNames_NeverAuthorizeExpansion()
    {
        var log = new List<string>();
        var fixture = Collapsed(log, excluded: ["Add"]);
        var context = CreateAgentContext();

        var result = await fixture.Coordinator.ExecuteGroupWithResultAsync(
            NestedGroup("Add"), fixture.Options, new AgentRunConfig(), context, CancellationToken.None);

        Assert.Null(result.ReplanRequired);
        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(FunctionInvocationDisposition.InvalidInput, outcome.Outcome.Disposition);
        Assert.Equal("excluded_tool", outcome.Outcome.ReasonCode);
        var state = context.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), [], new AgentRunConfig())
            .GetMiddlewareState<ContainerMiddlewareState>();
        Assert.True(state is null || state.ExpandedContainers.IsEmpty);
    }

    [Fact]
    public async Task OrdinaryModelBatch_DoesNotRunGroupRecovery()
    {
        var log = new List<string>();
        var fixture = Collapsed(log);

        var outcomes = await fixture.Coordinator.ExecuteGroupAsync(
            Group("Add", "Echo"), fixture.Options, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);

        // Model batches keep their ContainerMiddleware behavior; the coordinator itself neither activates nor stops them.
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcomes[0].Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Success, outcomes[1].Outcome.Disposition);
        Assert.Equal(["echo"], log);
    }

    [Fact]
    public async Task AlreadyActiveCapability_NeedsNoReplan()
    {
        var log = new List<string>();
        var fixture = Collapsed(log);
        var context = CreateAgentContext();
        context.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), [], new AgentRunConfig())
            .UpdateMiddlewareState<ContainerMiddlewareState>(state => (state ?? new ContainerMiddlewareState()).WithExpandedContainer("MathHarness"));

        var result = await fixture.Coordinator.ExecuteGroupWithResultAsync(
            NestedGroup("MathHarness", "Echo"), fixture.Options, new AgentRunConfig(), context, CancellationToken.None);

        Assert.Null(result.ReplanRequired);
        Assert.All(result.Outcomes, outcome => Assert.Equal(FunctionInvocationDisposition.Success, outcome.Outcome.Disposition));
    }

    // ── Input preparation ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NestedCalls_CarryDerivedPlanInputProvenance_ModelCallsDoNot()
    {
        var probe = new Probe();
        var tools = new[] { Tool("Nested", null), Tool("Model", null) };
        var coordinator = Coordinator([probe], 4);

        await coordinator.ExecuteGroupWithResultAsync(NestedGroup("Nested"),
            new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);
        await Run(coordinator, Group("Model"), tools, CreateAgentContext());

        Assert.Equal(FunctionArgumentIngressProvenance.DerivedPlanInput, probe.Provenance["Nested"]);
        Assert.NotEqual(FunctionArgumentIngressProvenance.DerivedPlanInput, probe.Provenance["Model"]);
    }

    [Fact]
    public void DerivedPlanInput_IsDetachedAndDeepFrozen()
    {
        var inner = new Dictionary<string, object?> { ["x"] = 1 };
        var list = new List<object?> { 1, 2 };
        var source = new Dictionary<string, object?> { ["inner"] = inner, ["list"] = list, ["text"] = "a" };

        var frozen = FunctionExecutionCore.FreezeDerivedPlanInput(new FunctionCallContent("c", "F", source));
        inner["x"] = 99;
        list.Add(3);
        source["text"] = "changed";
        source["added"] = true;

        var arguments = Assert.IsType<AIFunctionArguments>(frozen.Arguments);
        Assert.Equal(FunctionArgumentIngressProvenance.DerivedPlanInput, arguments.GetIngressProvenance());
        using var expected = JsonDocument.Parse("""{"inner":{"x":1},"list":[1,2],"text":"a"}""");
        Assert.True(JsonElement.DeepEquals(expected.RootElement, arguments.GetJson()));
        Assert.All(arguments.Values, value => Assert.IsType<JsonElement>(value));
        Assert.False(arguments.ContainsKey("added"));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static (InvocationCoordinator Coordinator, ChatOptions Options) Collapsed(
        List<string> log, IEnumerable<string>? excluded = null)
    {
        var members = new[] { "Add", "Subtract" }.Select(name =>
            CollapsedToolHarnessTestHelper.CreateToolHarnessMemberFunction(
                name, $"{name} function",
                (_, _) => { lock (log) log.Add(name.ToLowerInvariant()); return Task.FromResult<object?>($"{name} result"); },
                "MathHarness")).ToArray();
        var container = CollapsedToolHarnessTestHelper.CreateContainerFunction("MathHarness", "Math", members);
        var echo = HPDAIFunctionFactory.Create(
            (_, _, _) => { lock (log) log.Add("echo"); return Task.FromResult<object?>("echo result"); },
            new HPDAIFunctionFactoryOptions { Name = "Echo" });
        var all = new List<AITool> { container, members[0], members[1], echo };
        var containerMiddleware = new ContainerMiddleware(all, ImmutableHashSet<string>.Empty,
            config: new CollapsingConfig { Enabled = true });
        var pipeline = new AgentMiddlewarePipeline([containerMiddleware]);
        var coordinator = new InvocationCoordinator(
            new FunctionExecutionCore(pipeline), groupExcludedFunctions: excluded);
        // The turn's tools: the collapsed container and the visible function; the members are hidden.
        return (coordinator, new ChatOptions { Tools = [container, echo] });
    }

    private static InvocationGroup NestedGroup(params string[] names) =>
        new(Guid.NewGuid().ToString("N"), names.Length == 1 ? InvocationGroupKind.Single : InvocationGroupKind.PlanLayer,
            names.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(
                    new FunctionCallContent($"call-{name}", name, new Dictionary<string, object?>())))
                .ToList(),
            "execution-1", Parent);

    private static InvocationGroup Group(params string[] names) =>
        InvocationGroup.ForModelCalls(
            names.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(
                    new FunctionCallContent($"call-{name}", name, new Dictionary<string, object?>())))
                .ToList(),
            "execution-1");

    private static InvocationCoordinator Coordinator(
        IReadOnlyList<IAgentMiddleware> middlewares, int maxParallel, IEnumerable<string>? excluded = null) =>
        new(new FunctionExecutionCore(new AgentMiddlewarePipeline(middlewares)),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = maxParallel },
            groupExcludedFunctions: excluded);

    private static Task<IReadOnlyList<FunctionExecutionOutcome>> Run(
        InvocationCoordinator coordinator, InvocationGroup group, IEnumerable<AIFunction> tools, AgentContext context) =>
        coordinator.ExecuteGroupAsync(
            group, new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), context, CancellationToken.None);

    private static AIFunction Tool(string name, Func<Task>? body) =>
        HPDAIFunctionFactory.Create(
            async (_, _, _) =>
            {
                if (body is not null) await body();
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private static AIFunction ContextTool(string name, Func<FunctionExecutionContext, Task> body) =>
        HPDAIFunctionFactory.Create(
            async (_, context, _) =>
            {
                await body(context);
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private static Task Log(List<string> log, string entry)
    {
        lock (log) log.Add(entry);
        return Task.CompletedTask;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do { current = Volatile.Read(ref target); }
        while (value > current && Interlocked.CompareExchange(ref target, value, current) != current);
    }

    private sealed class Probe : IAgentMiddleware
    {
        private int _active;
        private int _max;
        public Action<string>? OnAdmit { get; init; }
        public List<(string Name, InvocationGroupView View)> Views { get; } = [];
        public List<string> Admitted { get; } = [];
        public Dictionary<string, FunctionArgumentIngressProvenance> Provenance { get; } = [];
        public int MaxActivePhases => Volatile.Read(ref _max);

        public static string GroupOf(Probe probe, string name) => probe.Views.First(v => v.Name == name).View.GroupId;

        public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var name = context.Group.Current.FunctionName!;
            InterlockedMax(ref _max, Interlocked.Increment(ref _active));
            try
            {
                lock (Views) { Views.Add((name, context.Group)); Admitted.Add(name); }
                if (context.InvocationMode is { } mode) lock (Views) Provenance[name] = mode.IngressProvenance;
                OnAdmit?.Invoke(name);
                await Task.Delay(5, cancellationToken);
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public async Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            InterlockedMax(ref _max, Interlocked.Increment(ref _active));
            try { await Task.Delay(5, cancellationToken); }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
