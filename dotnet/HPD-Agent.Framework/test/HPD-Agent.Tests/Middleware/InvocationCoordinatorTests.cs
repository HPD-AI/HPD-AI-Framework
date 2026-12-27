using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// The invocation coordinator owns the group lifecycle (proposal 048 §9.1): serial admission in group order,
/// every admission before any body, typed not-run outcomes when admission ends the execution, bounded
/// concurrent bodies, serial completion, one outcome per submitted call.
/// </summary>
public sealed class InvocationCoordinatorTests
{
    // ── Group view ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SingleCall_IsAGroupOfOne()
    {
        var probe = new GroupProbe();
        var (outcomes, _) = await RunAsync(probe, ["Alpha"]);

        var view = Assert.Single(probe.Views).View;
        Assert.Equal(InvocationGroupKind.Single, view.Kind);
        Assert.Equal(0, view.Position);
        Assert.Single(view.Calls);
        Assert.True(view.IsFirst);
        Assert.Null(view.ParentInvocation);
        Assert.Equal("call-Alpha", view.Current.CallId);
        Assert.Equal("Alpha", view.Current.FunctionName);
        Assert.NotNull(view.Current.Function);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(view.GroupId, outcome.Identity!.GroupId);
        Assert.Equal(0, outcome.Identity.GroupOrder);
    }

    [Fact]
    public async Task ModelBatch_ExposesOrderedSiblingsAndPositions()
    {
        var probe = new GroupProbe();
        var (outcomes, _) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"]);

        Assert.Equal(3, probe.Views.Count);
        var groupIds = probe.Views.Select(entry => entry.View.GroupId).Distinct().ToList();
        Assert.Single(groupIds);
        for (var index = 0; index < 3; index++)
        {
            var view = probe.Views[index].View;
            Assert.Equal(InvocationGroupKind.ModelBatch, view.Kind);
            Assert.Equal(index, view.Position);
            Assert.Equal(["Alpha", "Beta", "Gamma"], view.Calls.Select(call => call.FunctionName));
            Assert.Equal(["call-Alpha", "call-Beta", "call-Gamma"], view.Calls.Select(call => call.CallId));
            Assert.All(view.Calls, call => Assert.NotNull(call.Function));
            Assert.All(view.Calls, call => Assert.NotNull(call.Arguments));
            Assert.Equal(index == 0, view.IsFirst);
            Assert.Equal(view.Calls[index], view.Current);
        }

        // Identity: runtime invocation id is distinct from the provider call id, group order matches position.
        Assert.Equal(3, outcomes.Select(o => o.Identity!.InvocationId).Distinct().Count());
        for (var index = 0; index < 3; index++)
        {
            var identity = outcomes[index].Identity!;
            Assert.Equal(index, identity.GroupOrder);
            Assert.Equal(groupIds[0], identity.GroupId);
            Assert.Equal(outcomes[index].CallId, identity.ProviderCallId);
            Assert.NotEqual(identity.ProviderCallId, identity.InvocationId);
            Assert.Null(identity.ParentInvocationId);
        }
    }

    // ── Lifecycle ordering ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AllAdmissionsFinish_BeforeAnyBodyStarts()
    {
        var probe = new GroupProbe { AdmissionDelay = TimeSpan.FromMilliseconds(15) };
        var (_, log) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"], bodyDelay: TimeSpan.FromMilliseconds(5));

        var firstBody = log.FindIndex(entry => entry.StartsWith("body:", StringComparison.Ordinal));
        var lastAdmission = log.FindLastIndex(entry => entry.StartsWith("admit:", StringComparison.Ordinal));
        Assert.True(lastAdmission >= 0 && firstBody > lastAdmission, string.Join(",", log));
        Assert.Equal(["admit:Alpha", "admit:Beta", "admit:Gamma"], log.Where(e => e.StartsWith("admit:")));
        Assert.Equal(["complete:Alpha", "complete:Beta", "complete:Gamma"], log.Where(e => e.StartsWith("complete:")));
    }

    [Fact]
    public async Task Outcomes_AreReturnedInGroupOrder_WhenBodiesFinishOutOfOrder()
    {
        var probe = new GroupProbe();
        // Each body waits for the one after it, so they only end if they run at the same time.
        var endsAfter = new Dictionary<string, string> { ["Alpha"] = "Beta", ["Beta"] = "Gamma" };
        var (outcomes, log) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"], endsAfter: endsAfter);

        Assert.Equal(["call-Alpha", "call-Beta", "call-Gamma"], outcomes.Select(o => o.CallId));
        Assert.All(outcomes, o => Assert.Equal(FunctionInvocationDisposition.Success, o.Outcome.Disposition));
        // Bodies ran concurrently (the slowest started first and finished last); completion stayed serial and ordered.
        var bodyEnds = log.Where(e => e.StartsWith("bodyend:")).ToList();
        Assert.Equal(["bodyend:Gamma", "bodyend:Beta", "bodyend:Alpha"], bodyEnds);
        Assert.Equal(["complete:Alpha", "complete:Beta", "complete:Gamma"], log.Where(e => e.StartsWith("complete:")));
    }

    // ── Set-level decisions ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SetLevelDecision_RecordedOnFirstCall_IsVisibleToLaterCalls()
    {
        var probe = new SetLevelProbe();
        var (outcomes, _) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"]);

        // The first call decided for the whole set from the sibling view and recorded it in middleware state.
        Assert.Equal([true, false, false], probe.DecidedHere);
        Assert.Equal(["set:3", "set:3", "set:3"], probe.DecisionSeen);
        Assert.All(outcomes, o => Assert.Equal(FunctionInvocationDisposition.Success, o.Outcome.Disposition));
    }

    [Fact]
    public async Task SetLevelDecision_CanDenyLaterCalls()
    {
        var probe = new SetLevelProbe { DenySet = true };
        var (outcomes, log) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"]);

        Assert.All(outcomes, o => Assert.Equal(FunctionInvocationDisposition.Denied, o.Outcome.Disposition));
        Assert.DoesNotContain(log, entry => entry.StartsWith("body:", StringComparison.Ordinal));
    }

    // ── Admission ends the execution ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AdmissionTerminatingTheTurn_StartsNoBody_AndRemainingCallsAreNotRun()
    {
        var probe = new GroupProbe { TerminateAt = "Beta" };
        var (outcomes, log) = await RunAsync(probe, ["Alpha", "Beta", "Gamma"]);

        Assert.DoesNotContain(log, entry => entry.StartsWith("body:", StringComparison.Ordinal));
        Assert.Equal(3, outcomes.Count);
        Assert.Equal(["call-Alpha", "call-Beta", "call-Gamma"], outcomes.Select(o => o.CallId));
        Assert.Equal(FunctionInvocationDisposition.Interrupted, outcomes[0].Outcome.Disposition);
        Assert.Equal("admission_interrupted_turn", outcomes[0].Outcome.ReasonCode);
        Assert.Equal(FunctionInvocationDisposition.Denied, outcomes[1].Outcome.Disposition);
        Assert.True(outcomes[1].ShouldTerminate);
        Assert.Equal(FunctionInvocationDisposition.Interrupted, outcomes[2].Outcome.Disposition);
        Assert.Equal("admission_interrupted_turn", outcomes[2].Outcome.ReasonCode);
        Assert.All(outcomes, o => Assert.Equal(FunctionBodySettlement.NotStarted, o.Settlement));
        // Gamma was never admitted: admission stopped at the terminating call.
        Assert.DoesNotContain("admit:Gamma", log);
    }

    [Fact]
    public async Task SingleCall_DeniedAdmission_UsesTheSameNotRunPath()
    {
        var probe = new GroupProbe { TerminateAt = "Alpha" };
        var (outcomes, log) = await RunAsync(probe, ["Alpha"]);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(FunctionInvocationDisposition.Denied, outcome.Outcome.Disposition);
        Assert.True(outcome.ShouldTerminate);
        Assert.DoesNotContain(log, entry => entry.StartsWith("body:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownFunction_GetsImmediateTypedOutcome_AndSiblingsStillRun()
    {
        var probe = new GroupProbe();
        var (outcomes, log) = await RunAsync(probe, ["Alpha", "Missing", "Gamma"], registered: ["Alpha", "Gamma"]);

        Assert.Equal(3, outcomes.Count);
        Assert.Equal(FunctionInvocationDisposition.Success, outcomes[0].Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcomes[1].Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Success, outcomes[2].Outcome.Disposition);
        Assert.Contains("body:Alpha", log);
        Assert.Contains("body:Gamma", log);
        // The unresolved call is still part of the group view.
        Assert.Equal(["Alpha", "Missing", "Gamma"], probe.Views[0].View.Calls.Select(c => c.FunctionName));
        Assert.Null(probe.Views[0].View.Calls[1].Function);
    }

    // ── Scoped invocation ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RuntimeScope_SubmitsItsCallsSequentiallyAsSingleCallGroups()
    {
        var probe = new GroupProbe();
        var tools = new[] { Tool("Alpha", null), Tool("Beta", null) };
        var config = new AgentConfig { Name = "runtime-executor-group-test" }
            .WithChatClient(new FakeChatClient());
        foreach (var tool in tools) config.Functions.Add(tool);
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        var build = new AgentInstanceBuilder(config, runtime, config.Name, sourceDirectory: null);
        build._middlewares.Add(probe);
        var agent = await build.BuildAsync();
        await agent.StartAsync();
        try
        {
            var scope = Assert.IsAssignableFrom<IToolInvocationScope>(probe.RuntimeScope);
            var results = await scope.SubmitGroupAsync(
            [
                new FunctionCallContent("rt-1", "Alpha", new Dictionary<string, object?>()),
                new FunctionCallContent("rt-2", "Beta", new Dictionary<string, object?>())
            ]);

            Assert.Equal(["rt-1", "rt-2"], results.Select(r => r.CallId));
            Assert.All(results, r => Assert.True(r.Succeeded));
            Assert.Equal(2, probe.Views.Count);
            // Runtime callers run sequentially: each call is its own single-call group.
            Assert.All(probe.Views, v => Assert.Equal(InvocationGroupKind.Single, v.View.Kind));
            Assert.NotEqual(probe.Views[0].View.GroupId, probe.Views[1].View.GroupId);
            Assert.Equal([0, 0], probe.Views.Select(v => v.View.Position));
            Assert.Equal(["Alpha", "Beta"], probe.Views.Select(v => v.View.Current.FunctionName));
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
            await agent.DisposeAsync();
        }
    }

    [Fact]
    public async Task RuntimeScope_CallsNeverOverlapAndEarlierEffectsAreVisibleToLaterCalls()
    {
        var order = new List<string>();
        var inFlight = 0;
        var maxInFlight = 0;
        var probe = new GroupProbe();
        var seenByBeta = new List<string>();
        var tools = new[]
        {
            Tool("Alpha", async () => await Track("Alpha")),
            Tool("Beta", async () => { lock (order) seenByBeta.AddRange(order); await Track("Beta"); })
        };
        async Task Track(string name)
        {
            lock (order) { maxInFlight = Math.Max(maxInFlight, ++inFlight); order.Add($"body:{name}"); }
            await Task.Delay(50);
            lock (order) { inFlight--; order.Add($"bodyend:{name}"); }
        }
        var config = new AgentConfig { Name = "runtime-sequential-test" }.WithChatClient(new FakeChatClient());
        foreach (var tool in tools) config.Functions.Add(tool);
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        var build = new AgentInstanceBuilder(config, runtime, config.Name, sourceDirectory: null);
        build._middlewares.Add(probe);
        build._middlewares.Add(new CompletionRecorder(order));
        var agent = await build.BuildAsync();
        await agent.StartAsync();
        try
        {
            var scope = Assert.IsAssignableFrom<IToolInvocationScope>(probe.RuntimeScope);
            var results = await scope.SubmitGroupAsync(
            [
                new FunctionCallContent("rt-1", "Alpha", new Dictionary<string, object?>()),
                new FunctionCallContent("rt-2", "Beta", new Dictionary<string, object?>())
            ]);

            Assert.All(results, r => Assert.True(r.Succeeded));
            Assert.Equal(1, maxInFlight);
            // Call 1's body and its completion hook finished before call 2's body started.
            Assert.Equal(["body:Alpha", "bodyend:Alpha", "complete:Alpha"], seenByBeta);
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
            await agent.DisposeAsync();
        }
    }

    private sealed class CompletionRecorder(List<string> order) : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            lock (order) order.Add($"complete:{context.Function?.Name}");
            return Task.CompletedTask;
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static AIFunction Tool(string name, Func<Task>? body) =>
        HPDAIFunctionFactory.Create(
            async (_, _, _) =>
            {
                if (body is not null) await body();
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private static async Task<(IReadOnlyList<FunctionExecutionOutcome> Outcomes, List<string> Log)> RunAsync(
        IAgentMiddleware middleware,
        string[] calls,
        string[]? registered = null,
        TimeSpan? bodyDelay = null,
        Dictionary<string, string>? endsAfter = null)
    {
        var log = new List<string>();
        var probe = middleware as GroupProbe ?? ((SetLevelProbe)middleware).Inner;
        probe.Log = log;
        var ended = calls.Distinct().ToDictionary(
            name => name, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var tools = (registered ?? calls)
            .Select(name => Tool(name, async () =>
            {
                lock (log) log.Add($"bodyend-pending:{name}");
                if (endsAfter?.GetValueOrDefault(name) is { } earlier)
                    await ended[earlier].Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (bodyDelay is { } delay) await Task.Delay(delay);
                lock (log) log.Add($"bodyend:{name}");
                ended.GetValueOrDefault(name)?.TrySetResult();
            }))
            .ToList();
        var pipeline = new AgentMiddlewarePipeline([middleware]);
        var coordinator = new InvocationCoordinator(new FunctionExecutionCore(pipeline));
        var context = CreateAgentContext();
        var group = InvocationGroup.ForModelCalls(
            calls.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(
                    new FunctionCallContent($"call-{name}", name, new Dictionary<string, object?>())))
                .ToList(),
            "execution-1");

        var outcomes = await coordinator.ExecuteGroupAsync(
            group, new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), context, CancellationToken.None);
        log.RemoveAll(entry => entry.StartsWith("bodyend-pending:", StringComparison.Ordinal));
        return (outcomes, log);
    }

    private class GroupProbe : IAgentMiddleware
    {
        public List<string> Log { get; set; } = [];
        public List<(string Name, InvocationGroupView View)> Views { get; } = [];
        public TimeSpan AdmissionDelay { get; init; }
        public string? TerminateAt { get; init; }
        public IToolInvocationScope? RuntimeScope { get; private set; }

        public Task AfterStartedAsync(AfterStartedContext context, CancellationToken cancellationToken)
        {
            if (context.RuntimeCapabilities.TryGet<IToolInvocationScope>(out var scope))
                RuntimeScope = scope;
            return Task.CompletedTask;
        }

        public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var name = context.Group.Current.FunctionName!;
            lock (Log) Log.Add($"admit:{name}");
            lock (Views) Views.Add((name, context.Group));
            if (AdmissionDelay > TimeSpan.Zero) await Task.Delay(AdmissionDelay, cancellationToken);
            await AdmitAsync(context, cancellationToken);
            if (name == TerminateAt)
            {
                context.Block(FunctionInvocationOutcome.Denied("test_denied"), "Denied by test policy.");
                context.UpdateState(state => state with { IsTerminated = true, TerminationReason = "test_denied" });
            }
        }

        protected virtual Task AdmitAsync(BeforeFunctionContext context, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task<object?> WrapFunctionCallAsync(
            FunctionRequest request,
            Func<FunctionRequest, Task<object?>> handler,
            CancellationToken cancellationToken)
        {
            lock (Log) Log.Add($"body:{request.Function.Name}");
            return await handler(request);
        }

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            lock (Log) Log.Add($"complete:{context.Function?.Name ?? "?"}");
            return Task.CompletedTask;
        }
    }

    private sealed record SetDecision(string Decision);

    /// <summary>Decides for the whole set when admitting the first call; later calls read the decision from state.</summary>
    private sealed class SetLevelProbe : IAgentMiddleware
    {
        private const string StateKey = "tests.set-decision";
        private readonly Probe _inner = new();

        public GroupProbe Inner => _inner;
        public bool DenySet { get; init; }
        public List<bool> DecidedHere { get; } = [];
        public List<string> DecisionSeen { get; } = [];

        public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var decidedHere = false;
            if (context.Group.IsFirst)
            {
                decidedHere = true;
                var decision = new SetDecision($"{(DenySet ? "deny" : "set")}:{context.Group.Calls.Count}");
                context.UpdateState(state => state with
                {
                    MiddlewareState = state.MiddlewareState.SetState(StateKey, decision)
                });
            }
            var seen = context.State.MiddlewareState.GetState<SetDecision>(StateKey)?.Decision ?? "none";
            DecidedHere.Add(decidedHere);
            DecisionSeen.Add(seen);
            if (seen.StartsWith("deny", StringComparison.Ordinal))
                context.Block(FunctionInvocationOutcome.Denied("set_denied"), "The set was denied.");
            await _inner.BeforeFunctionAsync(context, cancellationToken);
        }

        public Task<object?> WrapFunctionCallAsync(
            FunctionRequest request,
            Func<FunctionRequest, Task<object?>> handler,
            CancellationToken cancellationToken) =>
            _inner.WrapFunctionCallAsync(request, handler, cancellationToken);

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken) =>
            _inner.AfterFunctionAsync(context, cancellationToken);

        private sealed class Probe : GroupProbe;
    }
}
