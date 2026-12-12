using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Proposal 048 phase 1d: the body-facing invocation handle (nested groups submitted from a function body) and the
/// detached, frozen input of nested calls.
/// </summary>
public sealed class BodyInvocationHandleTests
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
        IReadOnlyList<ToolInvocationResult>? nested = null;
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
        // One lane and one budget: concurrency one, and no phases overlapped.
        Assert.Equal(1, maxActive);
        Assert.Equal(1, probe.MaxActivePhases);
        Assert.Equal(1, context.GetInvocationScope().AvailableBodyPermits);

        // The admission views of the children name the outer call as parent invocation and share one group.
        var childViews = probe.Views.Where(v => v.Name.StartsWith("Child", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, childViews.Count);
        Assert.All(childViews, v => Assert.Equal(outerIdentity!.InvocationId, v.View.ParentInvocation!.InvocationId));
        Assert.Equal(InvocationGroupKind.ModelBatch, childViews[0].View.Kind);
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
    public async Task BodyHandle_ResolvesNestedNamesAgainstTheOuterCallsToolList()
    {
        IReadOnlyList<ToolInvocationResult>? nested = null;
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

    // ── Nested call input ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NestedCalls_CarryTheSameProvenanceAsModelCalls()
    {
        var probe = new Probe();
        var tools = new[] { Tool("Nested", null), Tool("Model", null) };
        var coordinator = Coordinator([probe], 4);

        await coordinator.ExecuteGroupAsync(NestedGroup("Nested"),
            new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);
        await Run(coordinator, Group("Model"), tools, CreateAgentContext());

        Assert.Equal(FunctionArgumentIngressProvenance.Canonicalized, probe.Provenance["Nested"]);
        Assert.Equal(probe.Provenance["Model"], probe.Provenance["Nested"]);
    }

    [Fact]
    public void NestedPlanInput_IsDetachedAndDeepFrozen()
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
        Assert.Equal(FunctionArgumentIngressProvenance.Canonicalized, arguments.GetIngressProvenance());
        using var expected = JsonDocument.Parse("""{"inner":{"x":1},"list":[1,2],"text":"a"}""");
        Assert.True(JsonElement.DeepEquals(expected.RootElement, arguments.GetJson()));
        Assert.All(arguments.Values, value => Assert.IsType<JsonElement>(value));
        Assert.False(arguments.ContainsKey("added"));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static InvocationGroup NestedGroup(params string[] names) =>
        new(Guid.NewGuid().ToString("N"), names.Length == 1 ? InvocationGroupKind.Single : InvocationGroupKind.ModelBatch,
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
        IReadOnlyList<IAgentMiddleware> middlewares, int maxParallel) =>
        new(new FunctionExecutionCore(new AgentMiddlewarePipeline(middlewares)),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = maxParallel });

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
