using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using HPD.Graph.Core.Journal;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 step 6.7c with real runtimes: a background plan that the process stopped is carried on by a runtime built over the same store. The
/// store is a <see cref="FileSessionStore"/> (the thread journal and the plan's journals live in its directory); a crash is a copy of the
/// directory taken while the plan runs, so the second process sees exactly what was on disk at that moment and the first one can end without
/// writing to it.
/// </summary>
public sealed class ToolGraphResumeRuntimeTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly List<string> _directories = [];

    public void Dispose()
    {
        foreach (var directory in _directories)
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    private string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hpd-toolgraph-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _directories.Add(directory);
        return directory;
    }

    // What was on disk at this moment, as another process would find it. A claim the first process holds would only expire after its lease.
    private string Crash(string directory)
    {
        var copy = NewDirectory();
        CopyDirectory(directory, copy);
        foreach (var claim in Directory.EnumerateFiles(copy, "claim.json", SearchOption.AllDirectories))
            File.Delete(claim);
        return copy;
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            FileStream input;
            try
            {
                input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileNotFoundException)
            {
                // The store is in use: a temporary file it wrote has been moved to its place since the files were listed.
                continue;
            }
            using (input)
            {
                using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
                input.CopyTo(output);
            }
        }
    }

    // ── Tests ────────────────────────────────────────────────────────────────

    [Fact(Timeout = 120_000)]
    public async Task ABackgroundPlanTheProcessStopped_ResumesWhenTheThreadIsRestored_CompletedStepsAreNotRun_ARunningWriteIsEffectUnknown()
    {
        var world = new World();
        var gate = world.Gate("Write");
        var directory = NewDirectory();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Echo","args":{"text":"one"}},{"id":"w","call":"Write","args":{"text":"two"},"after":["a"]},{"id":"z","call":"Echo","args":{"text":"three"},"after":["w"]}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        string operationId;
        string sessionId;
        string threadId;
        string disk;
        await using (var first = await Process.StartAsync(directory, client, [world.Echo(), gate.Tool(world.Writes, "Write")]))
        {
            await first.RunAsync("go");
            operationId = Assert.Single(first.Runtime.ListOperations()).OperationId;
            (sessionId, threadId) = (first.SessionId, first.ThreadId);
            await gate.Entered.WaitAsync(Limit);
            disk = Crash(directory);
            await first.EndAsync(operationId);
        }

        // Another process: same store as it was when the first one died.
        var again = new FakeChatClient();
        again.EnqueueTextResponse("noted");
        await using var second = await Process.OpenAsync(disk, again, [world.Echo(), gate.Tool(world.Writes, "Write")], sessionId, threadId);
        Assert.Equal(AgentOperationProviderStatus.Running, second.Runtime.ListOperations().SingleOrDefault()?.ProviderStatus ?? AgentOperationProviderStatus.Running);
        await second.Runtime.RestoreThreadAsync(sessionId, threadId);
        await second.WaitForTerminalAsync(operationId);

        var operation = second.Operation(operationId);
        Assert.Equal(AgentOperationProviderStatus.Completed, operation.ProviderStatus);
        using var summary = JsonDocument.Parse(operation.Completion!.ResultPayload!.Text!);
        var steps = summary.RootElement.GetProperty("steps").EnumerateArray().ToDictionary(step => step.GetProperty("id").GetString()!);
        Assert.Equal("succeeded", steps["a"].GetProperty("status").GetString());
        Assert.Equal("effect_unknown", steps["w"].GetProperty("status").GetString());
        Assert.Equal("effect_unknown", steps["w"].GetProperty("reason").GetString());
        Assert.Equal("effect_unknown", steps["w"].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("skipped", steps["z"].GetProperty("status").GetString());
        Assert.Equal("partial", summary.RootElement.GetProperty("status").GetString());
        // What really ran, over both lives: a once (not run again), the write once (not run again), z never.
        Assert.Equal(["one"], world.Echoes.ToArray());
        Assert.Equal(["two"], world.Writes.ToArray());
        var ledger = await ToolGraphPlanLedger.OpenAsync(ToolGraphJournals.For(second.Store), operationId);
        Assert.True(ledger!.Ended);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnApprovalWaitWhileTheProcessStops_IsAskedAgainAfterTheRestart_AndAnsweringItLetsThePlanContinue()
    {
        var world = new World();
        var guarded = new ConcurrentQueue<string>();
        var directory = NewDirectory();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Echo","args":{"text":"one"}},{"id":"g","call":"Guarded","args":{"text":"two"},"after":["a"]},{"id":"z","call":"Echo","args":{"text":"three"},"after":["g"]}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        string operationId, sessionId, threadId, disk;
        string firstRequest;
        await using (var first = await Process.StartAsync(directory, client, [world.Echo(), world.Guarded(guarded)]))
        {
            using var requests = new Requests(first.Agent);
            await first.RunAsync("go");
            operationId = Assert.Single(first.Runtime.ListOperations()).OperationId;
            (sessionId, threadId) = (first.SessionId, first.ThreadId);
            firstRequest = (await requests.NextAsync()).RequestId;
            await first.WaitForStatusAsync(operationId, AgentOperationProviderStatus.InputRequired);
            disk = Crash(directory);
            await first.EndAsync(operationId);
        }
        Assert.Empty(guarded);

        var again = new FakeChatClient();
        again.EnqueueTextResponse("noted");
        await using var second = await Process.OpenAsync(disk, again, [world.Echo(), world.Guarded(guarded)], sessionId, threadId);
        using var asked = new Requests(second.Agent);
        await second.Runtime.RestoreThreadAsync(sessionId, threadId);

        // The resumed plan asks again (the first request died with the process); the plan waits, and shows it.
        var request = await asked.NextAsync();
        Assert.NotEqual(firstRequest, request.RequestId);
        Assert.Equal("Guarded", request.FunctionName);
        await second.WaitForStatusAsync(operationId, AgentOperationProviderStatus.InputRequired);
        Assert.Empty(guarded);
        // The request of the process that died is ended in the thread's journal; only the new one is open.
        var journal = await second.Store.CollectThreadEventsAsync(new ThreadKey(sessionId, threadId));
        var open = AgentRequestProjector.ProjectPending(journal!, request.ThreadExecutionId).OfType<PermissionRequestEvent>().Select(open => open.RequestId).ToArray();
        Assert.Equal([request.RequestId], open);
        asked.Answer(request, allow: true);
        await second.WaitForTerminalAsync(operationId);

        Assert.Equal(AgentOperationProviderStatus.Completed, second.Operation(operationId).ProviderStatus);
        using var result = JsonDocument.Parse(second.Operation(operationId).Completion!.ResultPayload!.Text!);
        Assert.Equal("completed", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(["two"], guarded.ToArray());
        Assert.Equal(["one", "three"], world.Echoes.ToArray());
    }

    [Fact(Timeout = 120_000)]
    public async Task ACancelledPlanOperation_IsTerminal_AndIsNotResumedByTheRestart()
    {
        var world = new World();
        var gate = world.Gate("Write");
        var directory = NewDirectory();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"w","call":"Write","args":{"text":"one"}},{"id":"z","call":"Echo","args":{"text":"two"},"after":["w"]}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        string operationId, sessionId, threadId;
        await using (var first = await Process.StartAsync(directory, client, [world.Echo(), gate.Tool(world.Writes, "Write")]))
        {
            await first.RunAsync("go");
            operationId = Assert.Single(first.Runtime.ListOperations()).OperationId;
            (sessionId, threadId) = (first.SessionId, first.ThreadId);
            await gate.Entered.WaitAsync(Limit);
            await first.EndAsync(operationId);
        }

        var again = new FakeChatClient();
        again.EnqueueTextResponse("noted");
        await using var second = await Process.OpenAsync(directory, again, [world.Echo(), gate.Tool(world.Writes, "Write")], sessionId, threadId);
        await second.Runtime.RestoreThreadAsync(sessionId, threadId);
        await Task.Delay(300);

        // The plan was cancelled, so it stays cancelled: nothing ran again.
        Assert.Equal(["one"], world.Writes.ToArray());
        Assert.Empty(world.Echoes);
        var ledger = await ToolGraphPlanLedger.OpenAsync(ToolGraphJournals.For(second.Store), operationId);
        Assert.True(ledger!.Ended);
        Assert.NotEqual(AgentOperationProviderStatus.Running, second.Operation(operationId).ProviderStatus);
    }

    [Fact(Timeout = 120_000)]
    public async Task APlanWhoseRecordIsGone_FailsItsOperation_WithAClearCode()
    {
        var world = new World();
        var gate = world.Gate("Write");
        var directory = NewDirectory();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope("""{"steps":[{"id":"w","call":"Write","args":{"text":"one"}}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        string operationId, sessionId, threadId, disk;
        await using (var first = await Process.StartAsync(directory, client, [gate.Tool(world.Writes, "Write")]))
        {
            await first.RunAsync("go");
            operationId = Assert.Single(first.Runtime.ListOperations()).OperationId;
            (sessionId, threadId) = (first.SessionId, first.ThreadId);
            await gate.Entered.WaitAsync(Limit);
            disk = Crash(directory);
            await first.EndAsync(operationId);
        }
        Directory.Delete(Path.Combine(disk, "toolgraph"), recursive: true);

        var again = new FakeChatClient();
        again.EnqueueTextResponse("noted");
        await using var second = await Process.OpenAsync(disk, again, [gate.Tool(world.Writes, "Write")], sessionId, threadId);
        await second.Runtime.RestoreThreadAsync(sessionId, threadId);

        var operation = second.Operation(operationId);
        Assert.Equal(AgentOperationProviderStatus.Failed, operation.ProviderStatus);
        Assert.Equal("plan_not_resumable", operation.Failure!.Code);
        Assert.Equal(["one"], world.Writes.ToArray());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Envelope(string plan, string? mode)
    {
        var json = mode is null
            ? $$"""{"arguments":{{plan}} }"""
            : $$$"""{"arguments":{{{plan}}},"invocation":{"mode":"{{{mode}}}"}}""";
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
    }

    [Fact(Timeout = 120_000)]
    public async Task APlanOfARunThatAsks_AsksAgainAfterARestart_AlsoWhenTheAgentApprovesByItself()
    {
        var world = new World();
        var directory = NewDirectory();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope("""{"steps":[{"id":"g","call":"Guarded","args":{"text":"one"}}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        var approves = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove };
        string operationId;
        string sessionId;
        string threadId;
        string disk;
        await using (var first = await Process.StartAsync(directory, client, [world.Guarded(world.Writes)], approves))
        {
            using var requests = new Requests(first.Agent);
            await first.RunAsync("go", new AgentRunConfig { Security = new() { Approval = AgentApprovalPolicy.ReviewProtectedActions } });
            await requests.NextAsync();
            operationId = Assert.Single(first.Runtime.ListOperations()).OperationId;
            (sessionId, threadId) = (first.SessionId, first.ThreadId);
            await first.WaitForStatusAsync(operationId, AgentOperationProviderStatus.InputRequired);
            disk = Crash(directory);
            await first.EndAsync(operationId);
        }

        var again = new FakeChatClient();
        again.EnqueueTextResponse("noted");
        await using var second = await Process.OpenAsync(disk, again, [world.Guarded(world.Writes)], sessionId, threadId, approves);
        using var asked = new Requests(second.Agent);
        await second.Runtime.RestoreThreadAsync(sessionId, threadId);
        await Task.WhenAny(asked.NextAsync(), second.WaitForTerminalAsync(operationId));

        Assert.Empty(world.Writes);
        asked.Answer(await asked.NextAsync(), allow: true);
        await second.WaitForTerminalAsync(operationId);
        Assert.Equal(["one"], world.Writes.ToArray());
    }

    private static AIFunctionPermissionDeclaration NoPermission(string name) => new()
    {
        RequiresPermission = false, Authority = "function/" + name, Source = PermissionDeclarationSource.FrameworkDefault
    };

    private static readonly JsonElement TextSchema = JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone();

    /// <summary>The outside world the tools act on: it survives the "processes" like the real one does.</summary>
    private sealed class World
    {
        public ConcurrentQueue<string> Echoes { get; } = new();
        public ConcurrentQueue<string> Writes { get; } = new();
        public Hold Gate(string name) => new();

        /// <summary>A write that asks for an approval first; the log records the bodies that ran.</summary>
        public AIFunction Guarded(ConcurrentQueue<string> log) => HPDAIFunctionFactory.Create(
            (args, _, _) =>
            {
                log.Enqueue(TextOf(args));
                return Task.FromResult<object?>("done");
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Guarded", Description = "A guarded write.", Replay = ReplayPolicy.Never,
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Guarded"), SchemaProvider = () => TextSchema
            });

        public AIFunction Echo() => HPDAIFunctionFactory.Create(
            (args, _, _) =>
            {
                var text = TextOf(args);
                Echoes.Enqueue(text);
                return Task.FromResult<object?>(text);
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Echo", Description = "Returns its text.", ReadOnly = true, Replay = ReplayPolicy.Idempotent,
                FunctionPermission = NoPermission("Echo"), SchemaProvider = () => TextSchema
            });
    }

    private static string TextOf(IDictionary<string, object?> args) => args["text"] is JsonElement element ? element.GetString()! : args["text"]!.ToString()!;

    /// <summary>A tool that blocks (the body is running) until released or cancelled; the first process dies with it blocked.</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _first = 1;
        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        // The first body to run blocks (the process stops there); a body that runs later answers at once.
        public AIFunction Tool(ConcurrentQueue<string> log, string name, bool requiresPermission = false) => HPDAIFunctionFactory.Create(
            async (args, _, ct) =>
            {
                log.Enqueue(TextOf(args));
                if (Interlocked.Exchange(ref _first, 0) == 1)
                {
                    _entered.TrySetResult();
                    await _release.Task.WaitAsync(ct);
                }
                return "done";
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = name, Description = "A write.", Replay = ReplayPolicy.Never,
                FunctionPermission = requiresPermission ? AIFunctionPermissionDeclaration.Required(name) : NoPermission(name),
                SchemaProvider = () => TextSchema
            });
    }

    /// <summary>The approval requests of an agent, for the test to answer.</summary>
    private sealed class Requests : IDisposable
    {
        private readonly Agent _agent;
        private readonly IDisposable _subscription;
        private readonly TaskCompletionSource<PermissionRequestEvent> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Requests(Agent agent)
        {
            _agent = agent;
            _subscription = agent.EventCoordinator.Subscribe<PermissionRequestEvent>(request =>
            {
                _first.TrySetResult(request);
                return ValueTask.CompletedTask;
            });
        }

        public Task<PermissionRequestEvent> NextAsync() => _first.Task.WaitAsync(Limit);

        public void Answer(PermissionRequestEvent request, bool allow)
        {
            var choice = request.Choices.First(c => c.Kind == (allow ? PermissionDecisionKind.Allow : PermissionDecisionKind.Deny));
            _agent.AnswerRequestAsync(new PermissionResponseEvent(request.RequestId, request.SourceName, choice.Id)).GetAwaiter().GetResult();
        }

        public void Dispose() => _subscription.Dispose();
    }

    private sealed class Process : IAsyncDisposable
    {
        public AgentRuntime Runtime { get; private init; } = null!;
        public Agent Agent { get; private init; } = null!;
        public FileSessionStore Store { get; private init; } = null!;
        public string SessionId { get; private init; } = "";
        public string ThreadId { get; private init; } = "";

        public static Task<Process> StartAsync(string directory, FakeChatClient client, AIFunction[] tools, AgentSecuritySettings? security = null) =>
            BuildAsync(directory, client, tools, null, null, security);

        public static Task<Process> OpenAsync(string directory, FakeChatClient client, AIFunction[] tools, string sessionId, string threadId, AgentSecuritySettings? security = null) =>
            BuildAsync(directory, client, tools, sessionId, threadId, security);

        private static async Task<Process> BuildAsync(string directory, FakeChatClient client, AIFunction[] tools, string? sessionId, string? threadId, AgentSecuritySettings? security)
        {
            var config = new AgentConfig { Name = "tg-resume" }.WithToolGraph();
            config.Clients = config.Clients with { Chat = new ChatClientSettings
            {
                Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
                ModelName = "test-model",
                Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
            } };
            config.MaxAgenticIterations = 10;
            if (security is not null) config.Security = security;
            foreach (var tool in tools)
                config.Functions.Add(tool);
            var store = new FileSessionStore(directory, TestEventApplication.Codec);
            var runtime = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition)
                .WithSessionStore(store)
                .WithPermissions()
                .AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
            var agent = await runtime.GetAgentAsync();
            if (sessionId is null)
            {
                var created = await runtime.CreateSessionAsync();
                (sessionId, threadId) = (created.SessionId, created.ThreadId);
            }
            return new Process { Runtime = runtime, Agent = agent, Store = store, SessionId = sessionId, ThreadId = threadId! };
        }

        public Task<AgentTurnResult> RunAsync(string text, AgentRunConfig? run = null) =>
            Runtime.RunAsync(text, SessionId, runConfig: run, cancellationToken: new CancellationTokenSource(Limit).Token);

        public AgentOperationSnapshot Operation(string id) => Runtime.ListOperations().Single(o => o.OperationId == id);

        public async Task WaitForTerminalAsync(string id)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Runtime.ListOperations().FirstOrDefault(o => o.OperationId == id)?.ProviderStatus is AgentOperationProviderStatus.Completed or AgentOperationProviderStatus.Failed or AgentOperationProviderStatus.Cancelled)
                    return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Operation {id} did not finish.");
        }

        public async Task WaitForStatusAsync(string id, AgentOperationProviderStatus status)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Runtime.ListOperations().FirstOrDefault(o => o.OperationId == id)?.ProviderStatus == status)
                    return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Operation {id} did not reach {status}.");
        }

        // The first process ends after the disk was copied: what it does from here is not on the copy.
        public async Task EndAsync(string operationId)
        {
            await Runtime.CancelOperationAsync(operationId);
            await WaitForTerminalAsync(operationId);
        }

        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
}
