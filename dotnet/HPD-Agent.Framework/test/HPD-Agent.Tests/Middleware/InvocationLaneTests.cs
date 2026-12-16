using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Infrastructure;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Proposal 048 section 9.1 and 9.8: one serialized admission/completion lane and one body budget per
/// invocation scope, lane re-entry diagnostics, client tool dispatch in the body, coordinator-only child
/// contexts and scoped invocation.
/// </summary>
public sealed class InvocationLaneTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // ── Serialized lane ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SharedContext_AdmissionAndCompletionNeverOverlap_AcrossConcurrentGroups()
    {
        var probe = new LaneProbe { PhaseDelay = TimeSpan.FromMilliseconds(15) };
        var barrier = new BodyRendezvous(2);
        var tools = new[] { Tool("A1", barrier.ArriveAsync), Tool("A2", barrier.ArriveAsync), Tool("B1", null), Tool("B2", null) };
        var coordinator = Coordinator(probe, maxParallel: 8);
        var context = CreateAgentContext();

        var groupA = Group("A1", "A2");
        var groupB = Group("B1", "B2");
        await Task.WhenAll(
            Run(coordinator, groupA, tools, context),
            Run(coordinator, groupB, tools, context)).WaitAsync(Limit);

        Assert.Equal(1, probe.MaxActivePhases);
        Assert.Equal(4, probe.Admissions);
        Assert.Equal(4, probe.Completions);
        Assert.False(context.GetInvocationScope().IsLaneHeld);
    }

    [Fact]
    public async Task Lane_IsNotHeldWhileABodyRuns()
    {
        // Body A1 only finishes once group B has been admitted and completed, which needs the lane.
        var probe = new LaneProbe();
        var bAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.OnAdmit = name => { if (name == "B1") bAdmitted.TrySetResult(); };
        var tools = new[] { Tool("A1", () => bAdmitted.Task), Tool("B1", null) };
        var coordinator = Coordinator(probe, maxParallel: 4);
        var context = CreateAgentContext();

        var groupA = Run(coordinator, Group("A1"), tools, context);
        await probe.AdmittedAsync("A1").WaitAsync(Limit);
        var groupB = Run(coordinator, Group("B1"), tools, context);
        await Task.WhenAll(groupA, groupB).WaitAsync(Limit);

        Assert.Equal(1, probe.MaxActivePhases);
    }

    [Fact]
    public async Task LaneReentry_FromAnAdmissionHook_IsRejectedWithAStableCode()
    {
        var probe = new LaneProbe();
        var tools = new[] { Tool("Outer", null), Tool("Inner", null) };
        var coordinator = Coordinator(probe, maxParallel: 4);
        var context = CreateAgentContext();
        probe.OnAdmitAsync = async name =>
        {
            if (name != "Outer") return;
            try
            {
                await Run(coordinator, Group("Inner"), tools, context);
            }
            catch (Exception exception)
            {
                probe.Reentry = exception;
            }
        };

        var outcomes = await Run(coordinator, Group("Outer"), tools, context).WaitAsync(Limit);

        var reentry = Assert.IsType<InvocationLaneReentryException>(probe.Reentry);
        Assert.Equal("invocation_lane_reentry", reentry.Code);
        Assert.Contains("invocation_lane_reentry", reentry.Message);
        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(outcomes).Outcome.Disposition);

        // The lane was released: the same context runs another group.
        probe.OnAdmitAsync = null;
        Assert.Single(await Run(coordinator, Group("Inner"), tools, context).WaitAsync(Limit));
    }

    [Fact]
    public async Task LaneReentry_FromACompletionHook_IsRejectedWithAStableCode()
    {
        var probe = new LaneProbe();
        var tools = new[] { Tool("Outer", null), Tool("Inner", null) };
        var coordinator = Coordinator(probe, maxParallel: 4);
        var context = CreateAgentContext();
        probe.OnCompleteAsync = async name =>
        {
            if (name != "Outer") return;
            try
            {
                await Run(coordinator, Group("Inner"), tools, context);
            }
            catch (Exception exception)
            {
                probe.Reentry = exception;
            }
        };

        await Run(coordinator, Group("Outer"), tools, context).WaitAsync(Limit);

        Assert.Equal("invocation_lane_reentry", Assert.IsType<InvocationLaneReentryException>(probe.Reentry).Code);
    }

    // ── Body budget ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task BodyBudget_IsSharedByConcurrentGroupsOnOneContext()
    {
        var probe = new LaneProbe();
        var gauge = new ConcurrencyGauge();
        var tools = new[] { "A1", "A2", "A3", "B1", "B2", "B3" }
            .Select(name => Tool(name, () => gauge.RunAsync(TimeSpan.FromMilliseconds(40))))
            .ToArray();
        var coordinator = Coordinator(probe, maxParallel: 2);
        var context = CreateAgentContext();

        await Task.WhenAll(
            Run(coordinator, Group("A1", "A2", "A3"), tools, context),
            Run(coordinator, Group("B1", "B2", "B3"), tools, context)).WaitAsync(Limit);

        // A per-group budget would allow four concurrent bodies.
        Assert.Equal(2, gauge.Max);
        Assert.Equal(2, context.GetInvocationScope().MaxConcurrentBodies);
        Assert.Equal(2, context.GetInvocationScope().AvailableBodyPermits);
    }

    [Fact]
    public async Task ConcurrencyOne_MakesProgress_WithBodiesThatSubmitNothingNested()
    {
        var probe = new LaneProbe();
        var gauge = new ConcurrencyGauge();
        var tools = new[] { "A", "B", "C", "D" }
            .Select(name => Tool(name, () => gauge.RunAsync(TimeSpan.FromMilliseconds(5))))
            .ToArray();
        var coordinator = Coordinator(probe, maxParallel: 1);
        var context = CreateAgentContext();

        var results = await Task.WhenAll(
            Run(coordinator, Group("A", "B"), tools, context),
            Run(coordinator, Group("C", "D"), tools, context)).WaitAsync(Limit);

        Assert.All(results.SelectMany(r => r), outcome =>
            Assert.Equal(FunctionInvocationDisposition.Success, outcome.Outcome.Disposition));
        Assert.Equal(1, gauge.Max);
        Assert.Equal(1, context.GetInvocationScope().AvailableBodyPermits);
    }

    [Fact]
    public async Task ConcurrencyOne_MakesProgress_WhenABodySubmitsNestedWork()
    {
        var probe = new LaneProbe();
        var tools = new List<AIFunction>();
        var coordinator = Coordinator(probe, maxParallel: 1);
        var context = CreateAgentContext();
        tools.Add(Tool("Child", null));
        IReadOnlyList<FunctionExecutionOutcome>? nested = null;
        tools.Add(Tool("Orchestrator", async () =>
        {
            // The orchestrating body holds the only permit; its child body needs one.
            nested = await Run(coordinator, Group("Child"), tools, context);
        }));

        var outcomes = await Run(coordinator, Group("Orchestrator"), tools, context).WaitAsync(Limit);

        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(outcomes).Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(nested!).Outcome.Disposition);
        Assert.Equal(1, context.GetInvocationScope().AvailableBodyPermits);
    }

    [Fact]
    public async Task ABodyPermit_IsNotHeldWhileWaitingForTheLane()
    {
        var probe = new LaneProbe();
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestratorSubmitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tools = new List<AIFunction>();
        var coordinator = Coordinator(probe, maxParallel: 1);
        var context = CreateAgentContext();
        var scope = context.GetInvocationScope(maxConcurrentBodies: 1);
        // Group "Blocker" holds the lane in its admission hook until released.
        probe.OnAdmitAsync = async name =>
        {
            if (name == "Blocker") await releaseBlocker.Task;
        };
        tools.Add(Tool("Blocker", null));
        tools.Add(Tool("Child", null));
        var permitsWhileWaiting = -1;
        var laneHeldWhileWaiting = false;
        tools.Add(Tool("Orchestrator", async () =>
        {
            var blocker = Run(coordinator, Group("Blocker"), tools, context);
            await probe.AdmittedAsync("Blocker");
            var child = Run(coordinator, Group("Child"), tools, context);
            // The child submission waits for the lane that Blocker holds; the orchestrator's permit is lent out.
            await WaitUntil(() => scope.AvailableBodyPermits == 1 && scope.IsLaneHeld);
            await Task.Delay(100); // let the child submission reach its wait for the lane
            permitsWhileWaiting = scope.AvailableBodyPermits;
            laneHeldWhileWaiting = scope.IsLaneHeld;
            orchestratorSubmitting.SetResult();
            releaseBlocker.SetResult();
            await Task.WhenAll(blocker, child);
        }));

        await Run(coordinator, Group("Orchestrator"), tools, context).WaitAsync(Limit);

        Assert.Equal(1, permitsWhileWaiting);
        Assert.True(laneHeldWhileWaiting);
        Assert.True(orchestratorSubmitting.Task.IsCompleted);
        Assert.Equal(1, scope.AvailableBodyPermits);
    }

    // ── Client tool dispatch ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ClientToolAdmission_DoesNotAwaitTheClient()
    {
        using var events = new EventCoordinator();
        await using var inbox = events.CreateInbox<ClientToolInvokeRequestEvent>();
        var probe = new LaneProbe();
        var tools = new[]
        {
            ClientTool("client_one"),
            ClientTool("client_two"),
            Tool("Plain", null)
        };
        var coordinator = Coordinator([new ClientToolMiddleware(), probe], maxParallel: 4);
        var state = AgentLoopState.InitialSafe(Array.Empty<ChatMessage>(), "run", "TestAgent");
        var context = new AgentContext("TestAgent", state, events, session: null, thread: null, CancellationToken.None);

        var clientGroup = Run(coordinator, Group("client_one", "client_two"), tools, context);
        var first = await inbox.Reader.ReadAsync(TestCancellationToken);

        // The first client request exists only because both admissions finished without the client answering.
        Assert.Equal(["client_one", "client_two"], probe.AdmissionOrder);
        Assert.False(clientGroup.IsCompleted);

        // With the client still silent, the lane is free: another group is admitted, run and completed.
        var plain = await Run(coordinator, Group("Plain"), tools, context).WaitAsync(Limit);
        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(plain).Outcome.Disposition);
        Assert.False(clientGroup.IsCompleted);

        var second = await inbox.Reader.ReadAsync(TestCancellationToken);
        foreach (var request in new[] { first, second })
        {
            events.Respond(new ClientToolInvokeOutcomeEvent
            {
                RequestId = request.RequestId,
                Outcome = ClientToolInvokeOutcomeKind.Completed,
                Content = [new HPD.Agent.ClientTools.TextContent($"done {request.ToolName}")]
            });
        }

        var outcomes = await clientGroup.WaitAsync(Limit);
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, outcome =>
            Assert.Equal(FunctionInvocationDisposition.Success, outcome.Outcome.Disposition));
        Assert.Equal(FunctionBodySettlement.Settled, outcomes[0].Settlement);
    }

    [Fact]
    public async Task ClientToolRejection_IsATypedDeniedOutcome_ThroughTheBodyPath()
    {
        using var events = new EventCoordinator();
        await using var inbox = events.CreateInbox<ClientToolInvokeRequestEvent>();
        var coordinator = Coordinator([new ClientToolMiddleware()], maxParallel: 4);
        var state = AgentLoopState.InitialSafe(Array.Empty<ChatMessage>(), "run", "TestAgent");
        var context = new AgentContext("TestAgent", state, events, session: null, thread: null, CancellationToken.None);

        var run = Run(coordinator, Group("client_one"), [ClientTool("client_one")], context);
        var request = await inbox.Reader.ReadAsync(TestCancellationToken);
        events.Respond(new ClientToolInvokeOutcomeEvent
        {
            RequestId = request.RequestId,
            Outcome = ClientToolInvokeOutcomeKind.Rejected,
            ErrorMessage = "no"
        });

        var outcome = Assert.Single(await run.WaitAsync(Limit));
        Assert.Equal(FunctionInvocationDisposition.Denied, outcome.Outcome.Disposition);
        Assert.Equal("client_tool_rejected", outcome.Outcome.ReasonCode);
        Assert.Equal(FunctionBodySettlement.NotStarted, outcome.Settlement);
    }

    // ── Child contexts ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EachInvocation_GetsItsOwnChildContext_WithItsOwnIdentityAndMetadata()
    {
        var probe = new LaneProbe();
        var seen = new List<FunctionExecutionContext>();
        var tools = new[] { "First", "Second", "Third" }
            .Select(name => ContextTool(name, ctx => { lock (seen) seen.Add(ctx); }))
            .ToArray();
        var coordinator = Coordinator(probe, maxParallel: 4);

        var outcomes = await Run(coordinator, Group("First", "Second", "Third"), tools, CreateAgentContext());

        Assert.Equal(3, seen.Count);
        Assert.Equal(3, seen.Select(ctx => ctx.InvocationIdentity.InvocationId).Distinct().Count());
        Assert.Equal(3, seen.Select(ctx => ctx.CallId).Distinct().Count());
        Assert.Equal(3, seen.Distinct().Count());
        Assert.Equal(3, seen.Select(ctx => ctx.ResultMetadata).Distinct().Count());
        Assert.Equal(3, seen.Select(ctx => ctx.Outputs).Distinct().Count());
        Assert.Equal(3, seen.Select(ctx => ctx.Permission).Distinct().Count());
        Assert.Single(seen.Select(ctx => ctx.InvocationIdentity.GroupId).Distinct());
        Assert.Equal([0, 1, 2], seen.OrderBy(ctx => ctx.InvocationIdentity.GroupOrder).Select(ctx => ctx.InvocationIdentity.GroupOrder));
        foreach (var ctx in seen)
        {
            var outcome = outcomes.Single(o => o.CallId == ctx.CallId);
            Assert.Equal(outcome.Identity!.InvocationId, ctx.InvocationIdentity.InvocationId);
            Assert.NotEqual(ctx.CallId, ctx.InvocationIdentity.InvocationId);
        }
    }

    [Fact]
    public async Task ChildContext_CarriesTheParentLink_OfASubmittedGroup()
    {
        var parent = new InvocationIdentity("parent-invocation", "execution-1", null, "parent-call", "group-0", 0);
        FunctionExecutionContext? seen = null;
        var tools = new[] { ContextTool("Child", ctx => seen = ctx) };
        var coordinator = Coordinator(new LaneProbe(), maxParallel: 2);
        var group = InvocationGroup.ForModelCalls(
            [FunctionExecutionCore.NormalizeProviderFunctionCall(
                new FunctionCallContent("call-Child", "Child", new Dictionary<string, object?>()))],
            "execution-1",
            parent);

        await coordinator.ExecuteGroupAsync(
            group, new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);

        Assert.Equal("parent-invocation", seen!.InvocationIdentity.ParentInvocationId);
    }

    [Fact]
    public void ChildContextFactory_KeepsEachPermissionGrantWithItsOwnContext()
    {
        var function = Tool("Granted", null);
        var state = AgentLoopState.InitialSafe(Array.Empty<ChatMessage>(), "run", "TestAgent");
        var agentContext = CreateAgentContext();
        FunctionExecutionContext Child(string callId, FunctionPermissionGrant grant)
        {
            var before = agentContext.AsBeforeFunction(
                function, callId, new Dictionary<string, object?>(), new AgentRunConfig());
            return FunctionExecutionContext.CreateChild(before, new FunctionRequest
            {
                Function = function,
                CallId = callId,
                Arguments = new Dictionary<string, object?>(),
                State = state,
                PermissionRequired = true,
                PermissionGrant = grant,
                ResultMetadata = new ToolResultMetadata()
            });
        }

        var grantA = Grant("call-a");
        var grantB = Grant("call-b");
        var a = Child("call-a", grantA);
        var b = Child("call-b", grantB);

        Assert.Same(grantA, a.Permission.Grant);
        Assert.Same(grantB, b.Permission.Grant);
        Assert.NotSame(a.Permission, b.Permission);
        Assert.NotEqual(a.InvocationIdentity.InvocationId, b.InvocationIdentity.InvocationId);
        Assert.NotSame(a.ResultMetadata, b.ResultMetadata);
        Assert.NotSame(a.Outputs, b.Outputs);
    }

    [Fact]
    public void FunctionExecutionContext_HasNoPublicConstructor_AndNoOtherCreationPath()
    {
        var type = typeof(FunctionExecutionContext);
        Assert.Empty(type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance));
        Assert.Empty(type.GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Where(ctor => ctor.IsAssembly || ctor.IsFamilyOrAssembly));
        var factories = type.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Where(method => method.ReturnType == type)
            .ToList();
        Assert.Equal(["CreateChild"], factories.Select(method => method.Name));
        Assert.All(factories, method => Assert.True(method.IsAssembly));
    }

    // ── Scoped invocation capability ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ScopedInvocation_SharesOneLaneAndBudgetAcrossSubmissions()
    {
        var probe = new LaneProbe { PhaseDelay = TimeSpan.FromMilliseconds(10) };
        var gauge = new ConcurrencyGauge();
        var tools = new[] { "Alpha", "Beta", "Gamma", "Delta" }
            .Select(name => Tool(name, () => gauge.RunAsync(TimeSpan.FromMilliseconds(40))))
            .ToArray();
        var config = new AgentConfig { Name = "invocation-scope-test", AgenticLoop = new AgenticLoopConfig { MaxParallelFunctions = 1 } }
            .WithChatClient(new FakeChatClient());
        foreach (var tool in tools) config = config with { Functions = config.Functions.Add(tool) };
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        var build = new AgentInstanceBuilder(config, runtime, config.Name, sourceDirectory: null);
        probe.Capture = true;
        build._middlewares.Add(probe);
        var agent = await build.BuildAsync();
        await agent.StartAsync();
        try
        {
            var scope = Assert.IsAssignableFrom<IToolInvocationScope>(probe.RuntimeScope);
            var first = scope.SubmitGroupAsync(
            [
                new FunctionCallContent("s-1", "Alpha", new Dictionary<string, object?>()),
                new FunctionCallContent("s-2", "Beta", new Dictionary<string, object?>())
            ]);
            var second = scope.SubmitGroupAsync(
            [
                new FunctionCallContent("s-3", "Gamma", new Dictionary<string, object?>()),
                new FunctionCallContent("s-4", "Delta", new Dictionary<string, object?>())
            ]);

            var results = await Task.WhenAll(first, second).WaitAsync(Limit);

            Assert.All(results.SelectMany(r => r), result => Assert.True(result.Succeeded));
            Assert.Equal(["s-1", "s-2"], results[0].Select(r => r.CallId));
            Assert.Equal(["s-3", "s-4"], results[1].Select(r => r.CallId));
            Assert.Equal(1, gauge.Max);
            Assert.Equal(1, probe.MaxActivePhases);
            // Each runtime call is its own single-call group.
            Assert.Equal(4, probe.GroupIds.Distinct().Count());
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
            await agent.DisposeAsync();
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static InvocationCoordinator Coordinator(LaneProbe probe, int maxParallel) =>
        Coordinator([probe], maxParallel);

    private static InvocationCoordinator Coordinator(IReadOnlyList<IAgentMiddleware> middlewares, int maxParallel) =>
        new(new FunctionExecutionCore(new AgentMiddlewarePipeline(middlewares)),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = maxParallel });

    private static InvocationGroup Group(params string[] names) =>
        InvocationGroup.ForModelCalls(
            names.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(
                    new FunctionCallContent($"call-{name}", name, new Dictionary<string, object?>())))
                .ToList(),
            "execution-1");

    private static Task<IReadOnlyList<FunctionExecutionOutcome>> Run(
        InvocationCoordinator coordinator,
        InvocationGroup group,
        IEnumerable<AIFunction> tools,
        AgentContext context) =>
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

    private static AIFunction ContextTool(string name, Action<FunctionExecutionContext> capture) =>
        HPDAIFunctionFactory.Create(
            async (_, context, _) =>
            {
                capture(context);
                await Task.Delay(5);
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private static AIFunction ClientTool(string name) =>
        ClientToolMiddleware.ConvertToolToAIFunction(
            new ClientToolDefinition
            {
                Name = name,
                Description = "A client tool",
                ParametersSchema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement
            },
            "client_harness",
            providerBinding: null);

    private static FunctionPermissionGrant Grant(string callId) => new()
    {
        RequestId = $"permission-{callId}",
        CallId = callId,
        FunctionName = "Granted",
        Key = new PermissionDecisionKey("Granted", "authority", null, "hpd.permission.default.v1"),
        ChoiceId = "allow_once",
        GrantedAt = DateTimeOffset.UtcNow,
        Source = PermissionGrantSource.UserDecision,
        Authority = new PermissionAuthorityStamp
        {
            CanonicalArguments = JsonSerializer.SerializeToElement(new Dictionary<string, object?>()),
            Declaration = new AIFunctionPermissionDeclaration
            {
                RequiresPermission = true,
                Authority = "authority",
                PolicyDescriptorId = "hpd.permission.default.v1",
                Source = PermissionDeclarationSource.ActionOverride
            },
            PolicyDescriptorId = "hpd.permission.default.v1",
            Mode = AgentInvocationMode.Synchronous,
            InvocationPolicy = AgentInvocationModePolicy.SynchronousOnly,
            InvocationHandling = AgentInvocationModeHandling.Runtime,
            ContractFingerprint = null
        }
    };

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not met.");
            await Task.Delay(5);
        }
    }

    private static CancellationToken TestCancellationToken => new CancellationTokenSource(Limit).Token;

    /// <summary>Counts concurrent runs and remembers the maximum.</summary>
    private sealed class ConcurrencyGauge
    {
        private int _active;
        private int _max;

        public int Max => Volatile.Read(ref _max);

        public async Task RunAsync(TimeSpan duration)
        {
            var now = Interlocked.Increment(ref _active);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)))
                Interlocked.CompareExchange(ref _max, now, seen);
            try { await Task.Delay(duration); }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    /// <summary>Releases its participants only once all have arrived, proving the bodies ran together.</summary>
    private sealed class BodyRendezvous(int participants)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= participants) _all.TrySetResult();
            await _all.Task.WaitAsync(Limit);
        }
    }

    /// <summary>Records admission and completion phases and the maximum number running at once.</summary>
    private sealed class LaneProbe : IAgentMiddleware
    {
        private int _active;
        private int _maxActive;
        private int _admissions;
        private int _completions;
        private readonly List<string> _admissionOrder = [];
        private readonly Dictionary<string, TaskCompletionSource> _admitted = new();

        public bool Capture { get; set; }
        public TimeSpan PhaseDelay { get; init; }
        public Action<string>? OnAdmit { get; set; }
        public Func<string, Task>? OnAdmitAsync { get; set; }
        public Func<string, Task>? OnCompleteAsync { get; set; }
        public Exception? Reentry { get; set; }
        public IToolInvocationScope? RuntimeScope { get; private set; }
        public List<string> GroupIds { get; } = [];

        public int MaxActivePhases => Volatile.Read(ref _maxActive);
        public int Admissions => Volatile.Read(ref _admissions);
        public int Completions => Volatile.Read(ref _completions);
        public IReadOnlyList<string> AdmissionOrder { get { lock (_admissionOrder) return [.. _admissionOrder]; } }

        public Task AdmittedAsync(string name)
        {
            lock (_admitted) return Signal(name).Task;
        }

        private TaskCompletionSource Signal(string name)
        {
            if (!_admitted.TryGetValue(name, out var signal))
                _admitted[name] = signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return signal;
        }

        public Task AfterStartedAsync(AfterStartedContext context, CancellationToken cancellationToken)
        {
            if (Capture && context.RuntimeCapabilities.TryGet<IToolInvocationScope>(out var scope))
                RuntimeScope = scope;
            return Task.CompletedTask;
        }

        public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var name = context.Function?.Name ?? "?";
            Enter();
            try
            {
                Interlocked.Increment(ref _admissions);
                lock (_admissionOrder) _admissionOrder.Add(name);
                lock (GroupIds) GroupIds.Add(context.Group.GroupId);
                lock (_admitted) Signal(name).TrySetResult();
                OnAdmit?.Invoke(name);
                if (OnAdmitAsync is not null) await OnAdmitAsync(name);
                if (PhaseDelay > TimeSpan.Zero) await Task.Delay(PhaseDelay, cancellationToken);
            }
            finally { Exit(); }
        }

        public async Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            Enter();
            try
            {
                Interlocked.Increment(ref _completions);
                if (OnCompleteAsync is not null) await OnCompleteAsync(context.Function?.Name ?? "?");
                if (PhaseDelay > TimeSpan.Zero) await Task.Delay(PhaseDelay, cancellationToken);
            }
            finally { Exit(); }
        }

        private void Enter()
        {
            var now = Interlocked.Increment(ref _active);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxActive)))
                Interlocked.CompareExchange(ref _maxActive, now, seen);
        }

        private void Exit() => Interlocked.Decrement(ref _active);
    }
}
