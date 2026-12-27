using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// 048 step 6.7a: a tool that allows background mode and submits child calls gets an invocation handle owned by the
/// OPERATION (<c>FunctionExecutionContext.Invocations</c>): the same coordinator, hooks, permissions, events and
/// per-call timeout as the turn's, a lane and body budget of its own, and it ends with the operation.
/// </summary>
public sealed class BackgroundInvocationScopeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ABackgroundBodySubmitsChildCalls_ThroughTheHooksAndEvents_AfterTheTurnEnded()
    {
        var probe = new Probe();
        var spawn = new Spawner("Spawn") { Calls = [("Echo", """{"text":"hi"}""")] };
        var client = Script(spawn.Background("s1"), "started", "noted");
        await using var world = await World.BuildAsync(client, [spawn.Tool(), EchoTool()], probe);

        var result = await world.RunAsync("go");

        // The turn is over and the body has not submitted yet.
        Assert.Contains("background", ToolResultText(result, "s1"), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(probe.Calls.Where(call => call.Name == "Echo"));
        var operation = Assert.Single(world.Runtime.ListOperations());
        Assert.Equal(AgentOperationProviderStatus.Running, operation.ProviderStatus);

        spawn.Release();
        await world.WaitForTerminalAsync(operation.OperationId);

        var outer = Assert.Single(probe.Calls, call => call.Name == "Spawn");
        var child = Assert.Single(probe.Calls, call => call.Name == "Echo");
        Assert.Equal(outer.InvocationId, child.ParentInvocationId);
        Assert.Equal(outer.ExecutionId, child.ExecutionId);
        Assert.Equal(AgentOperationProviderStatus.Completed, world.Status(operation.OperationId));
        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(spawn.Results).Outcome.Disposition);
        // The child's audit event reached the agent's event stream after the turn ended.
        Assert.Contains(world.Audits, evt => evt.Invocation.FunctionName == "Echo");
    }

    [Fact]
    public async Task TheHandleEndsWithTheOperation_OnCompletion_Cancellation_AndFailure()
    {
        foreach (var how in new[] { "complete", "cancel", "fail" })
        {
            var spawn = new Spawner("Spawn") { Calls = how == "complete" ? [("Echo", """{"text":"x"}""")] : [], FailAfter = how == "fail", WaitForCancel = how == "cancel" };
            var client = Script(spawn.Background("s1"), "started", "noted");
            await using var world = await World.BuildAsync(client, [spawn.Tool(), EchoTool()]);
            await world.RunAsync("go");
            var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

            if (how == "cancel")
            {
                await spawn.Entered.WaitAsync(Limit);
                await world.Runtime.CancelOperationAsync(id);
            }
            else
            {
                spawn.Release();
            }
            await world.WaitForTerminalAsync(id);

            var handle = spawn.Handle!;
            var closed = await Assert.ThrowsAsync<InvocationScopeClosedException>(
                () => handle.SubmitGroupAsync([new FunctionCallContent("late", "Echo", new Dictionary<string, object?> { ["text"] = "late" })]));
            Assert.Equal("invocation_scope_closed", closed.Code);
            Assert.Equal(how switch { "fail" => AgentOperationProviderStatus.Failed, "cancel" => AgentOperationProviderStatus.Cancelled, _ => AgentOperationProviderStatus.Completed }, world.Status(id));
        }
    }

    [Fact]
    public async Task ThePerCallTimeoutAppliesToTheChildren_NotToTheBackgroundBody()
    {
        var spawn = new Spawner("Spawn") { Calls = [("Slow", "{}")] };
        var client = Script(spawn.Background("s1"), "started", "noted");
        await using var world = await World.BuildAsync(
            client, [spawn.Tool(), SlowTool(TimeSpan.FromSeconds(10))], configure: config => config.WithFunctionTimeout(TimeSpan.FromMilliseconds(300)));
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        // The body outlives the per-call timeout (it only starts its child after a pause); the child is cut by it.
        await Task.Delay(500);
        spawn.Release();
        await world.WaitForTerminalAsync(id);

        Assert.Equal(AgentOperationProviderStatus.Completed, world.Status(id));
        var slow = Assert.Single(spawn.Results);
        Assert.Equal(FunctionInvocationDisposition.TimedOut, slow.Outcome.Disposition);
    }

    [Fact]
    public async Task TwoOperationsRunTheirStepsConcurrently_EvenWithABodyBudgetOfOne()
    {
        // Each operation's child waits for the other's: if both shared one lane/budget of size 1, neither could finish.
        var rendezvous = new Barrier(2);
        var first = new Spawner("SpawnA") { Calls = [("Meet", "{}")] };
        var second = new Spawner("SpawnB") { Calls = [("Meet", "{}")] };
        var client = new FakeChatClient();
        client.EnqueueToolCalls(first.BackgroundCall("a1"), second.BackgroundCall("b1"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(
            client, [first.Tool(), second.Tool(), MeetTool(rendezvous)],
            configure: config => config.AgenticLoop = new AgenticLoopConfig { MaxParallelFunctions = 1 });
        await world.RunAsync("go");
        var ids = world.Runtime.ListOperations().Select(operation => operation.OperationId).ToList();
        Assert.Equal(2, ids.Count);

        first.Release();
        second.Release();
        foreach (var id in ids)
            await world.WaitForTerminalAsync(id);

        Assert.All(ids, id => Assert.Equal(AgentOperationProviderStatus.Completed, world.Status(id)));
        Assert.Equal(2, rendezvous.Arrived);
    }

    [Fact]
    public async Task AnApprovalNeededByAChildIsRaisedAndAnsweredAfterTheTurnEnded()
    {
        var ran = new List<string>();
        var spawn = new Spawner("Spawn") { Calls = [("Guarded", """{"text":"x"}""")] };
        var client = Script(spawn.Background("s1"), "started", "noted");
        await using var world = await World.BuildAsync(client, [spawn.Tool(), GuardedTool(ran)], permissions: true);
        var agent = await world.Runtime.GetAgentAsync();
        using var handler = new MockPermissionHandler(agent, Empty(), answers => answers.AutoApproveAll());

        var result = await world.RunAsync("go");
        Assert.Contains("background", ToolResultText(result, "s1"), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.CapturedRequests);
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        spawn.Release();
        Assert.True(await handler.WaitForRequestsAsync(1, Limit));
        await world.WaitForTerminalAsync(id);

        var request = Assert.Single(handler.CapturedRequests);
        Assert.Equal("function/Guarded", request.Authority);
        Assert.Equal(["x"], ran);
        Assert.Equal(FunctionInvocationDisposition.Success, Assert.Single(spawn.Results).Outcome.Disposition);
    }

    [Fact]
    public async Task ADeniedChildRunsNothing_AndStopsTheOperationsOwnSteps_NotTheNextTurn()
    {
        var ran = new List<string>();
        var spawn = new Spawner("Spawn") { Calls = [("Guarded", """{"text":"x"}""")] };
        var client = Script(spawn.Background("s1"), "started", "noted");
        client.EnqueueTextResponse("second turn works");
        await using var world = await World.BuildAsync(client, [spawn.Tool(), GuardedTool(ran)], permissions: true);
        var agent = await world.Runtime.GetAgentAsync();
        using var handler = new MockPermissionHandler(agent, Empty(), answers => answers.AutoDenyAll("no"));

        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;
        spawn.Release();
        await world.WaitForTerminalAsync(id);

        Assert.Empty(ran);
        Assert.NotEqual(FunctionInvocationDisposition.Success, Assert.Single(spawn.Results).Outcome.Disposition);
        Assert.True(spawn.TerminatedAfter);
        // The operation's own state ended; the turn's did not.
        // The end of the operation starts a turn of its own, the third model call, which answers "noted".
        var deadline = DateTimeOffset.UtcNow + Limit;
        while (client.CapturedRequests.Count < 3 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);
        var next = await world.RunAsync("again");
        Assert.Contains("second turn works", next.Text);
    }

    // ── Tools ────────────────────────────────────────────────────────────────

    /// <summary>A model-choice tool whose body submits its configured calls through <c>context.Invocations</c> once released.</summary>
    private sealed class Spawner(string name)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<(string Tool, string Args)> Calls { get; init; } = [];
        public bool FailAfter { get; init; }
        public bool WaitForCancel { get; init; }
        public List<ToolInvocationResult> Results { get; } = [];
        public IToolInvocationScope? Handle { get; private set; }
        public bool TerminatedAfter { get; private set; }
        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        public Dictionary<string, object?> Background(string callId) => BackgroundArgs();

        public (string FunctionName, string CallId, Dictionary<string, object?>? Arguments) BackgroundCall(string callId) =>
            (name, callId, BackgroundArgs());

        private static Dictionary<string, object?> BackgroundArgs() => JsonSerializer
            .Deserialize<Dictionary<string, JsonElement>>("""{"arguments":{},"invocation":{"mode":"background"}}""")!
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);

        public AIFunction Tool() => HPDAIFunctionFactory.Create(
            async (_, context, ct) =>
            {
                Handle = context.Invocations;
                _entered.TrySetResult();
                if (WaitForCancel)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                await _release.Task.WaitAsync(ct);
                if (FailAfter) throw new InvalidOperationException("boom");
                foreach (var (tool, args) in Calls)
                {
                    var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(args));
                    var results = await context.Invocations.SubmitGroupAsync([call], cancellationToken: ct);
                    Results.AddRange(results);
                }
                if (context.BodyInvocations is { } scope)
                    TerminatedAfter = scope.IsTerminated;
                return "spawned";
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Description = "Submits calls in the background.",
                InvocationModePolicy = AgentInvocationModePolicy.ModelChoice,
                FunctionPermission = NoPermission(name),
                SchemaProvider = () => Schema("""{"type":"object","properties":{}}""")
            });
    }

    private static AIFunction EchoTool() => Tool("Echo", """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
        (_, _) => Task.FromResult<object?>("echo"));

    private static AIFunction SlowTool(TimeSpan delay) => Tool("Slow", """{"type":"object","properties":{}}""",
        async (_, ct) => { await Task.Delay(delay, ct); return "slow"; });

    private static AIFunction MeetTool(Barrier barrier) => Tool("Meet", """{"type":"object","properties":{}}""",
        async (_, ct) => { await barrier.ArriveAsync(ct); return "met"; });

    private static AIFunction GuardedTool(List<string> ran) => HPDAIFunctionFactory.Create(
        (args, _, _) =>
        {
            lock (ran) ran.Add(args["text"] is JsonElement element ? element.GetString()! : args["text"]!.ToString()!);
            return Task.FromResult<object?>("ok");
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Guarded",
            Description = "A guarded tool.",
            FunctionPermission = AIFunctionPermissionDeclaration.Required("Guarded"),
            SchemaProvider = () => Schema("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""")
        });

    private static AIFunction Tool(string name, string schema, Func<AIFunctionArguments, CancellationToken, Task<object?>> body) =>
        HPDAIFunctionFactory.Create(
            (args, _, ct) => body(args, ct),
            new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Description = name,
                FunctionPermission = NoPermission(name),
                SchemaProvider = () => Schema(schema)
            });

    private static AIFunctionPermissionDeclaration NoPermission(string name) => new()
    {
        RequiresPermission = false, Authority = "function/" + name, Source = PermissionDeclarationSource.FrameworkDefault
    };

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class Barrier(int parties)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        public int Arrived => Volatile.Read(ref _arrived);

        public async Task ArriveAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _arrived) >= parties) _all.TrySetResult();
            await _all.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private sealed class Probe : IAgentMiddleware
    {
        public sealed record Call(string Name, string InvocationId, string? ParentInvocationId, string ExecutionId);

        public List<Call> Calls { get; } = [];

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var current = context.Group.Current;
            lock (Calls)
                Calls.Add(new Call(current.FunctionName ?? "", current.Identity.InvocationId, current.Identity.ParentInvocationId, current.Identity.ExecutionId));
            return Task.CompletedTask;
        }
    }

    // ── World ────────────────────────────────────────────────────────────────

    private sealed class World : IAsyncDisposable
    {
        private readonly List<FunctionInvocationAuditedEvent> _results = [];
        private IDisposable? _subscription;
        private string _sessionId = "";

        public AgentRuntime Runtime { get; private init; } = null!;
        public IReadOnlyList<FunctionInvocationAuditedEvent> Audits { get { lock (_results) return _results.ToList(); } }

        public static async Task<World> BuildAsync(
            FakeChatClient client, AIFunction[] tools, IAgentMiddleware? middleware = null, bool permissions = false,
            Action<AgentConfig>? configure = null)
        {
            var config = new AgentConfig { Name = "bg" };
            config.Clients = config.Clients with { Chat = new ChatClientSettings
            {
                Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
                ModelName = "test-model",
                Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
            } };
            config.MaxAgenticIterations = 10;
            foreach (var tool in tools)
                config.Functions.Add(tool is HPDAIFunctionFactory.HPDAIFunction ? tool : HPDAIFunctionFactory.Import(tool, explicitlyUngoverned: true));
            configure?.Invoke(config);
            var builder = new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition);
            if (permissions) builder.WithPermissions();
            if (middleware is not null) builder.WithMiddleware(middleware);
            var runtime = await builder.AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
            var world = new World { Runtime = runtime };
            var agent = await runtime.GetAgentAsync();
            world._subscription = agent.EventCoordinator.Subscribe<FunctionInvocationAuditedEvent>(evt =>
            {
                lock (world._results) world._results.Add(evt);
                return ValueTask.CompletedTask;
            });
            world._sessionId = (await runtime.CreateSessionAsync()).SessionId;
            return world;
        }

        public Task<AgentTurnResult> RunAsync(string text) =>
            Runtime.RunAsync(text, _sessionId, cancellationToken: new CancellationTokenSource(Limit).Token);

        public AgentOperationProviderStatus Status(string id) => Runtime.ListOperations().Single(o => o.OperationId == id).ProviderStatus;

        public async Task WaitForTerminalAsync(string id)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Status(id) is AgentOperationProviderStatus.Completed or AgentOperationProviderStatus.Failed or AgentOperationProviderStatus.Cancelled)
                    return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Operation {id} did not finish.");
        }

        public async ValueTask DisposeAsync()
        {
            _subscription?.Dispose();
            await Runtime.DisposeAsync();
        }
    }

    private static FakeChatClient Script(Dictionary<string, object?> firstCallArgs, params string[] texts)
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Spawn", "s1", firstCallArgs);
        foreach (var text in texts)
            client.EnqueueTextResponse(text);
        return client;
    }

    private static string ToolResultText(AgentTurnResult result, string callId) =>
        result.Events.OfType<ToolCallResultEvent>().Single(evt => evt.CallId == callId).Result.Text!;

    private static async IAsyncEnumerable<AgentEvent> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }
}
