using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 step 6.7a: <c>execute_tool_graph</c> is background-capable. The model chooses per call through the
/// <c>{arguments, invocation}</c> envelope; a background plan is an operation whose own invocation handle submits the steps.
/// </summary>
public sealed class ToolGraphBackgroundTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheModelChoosesBackground_TheTurnEnds_ThePlanFinishes_AndTheResultIsRetrievable()
    {
        var probe = new Probe();
        var gate = new Gate();
        var echoes = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Gate","args":{}},{"id":"b","call":"Echo","args":{"text":"one"},"after":["a"],"show":true}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, probe, [gate.Tool(), EchoTool(echoes)]);

        var result = await world.RunAsync("go");

        // The turn is over; the plan is running and has not got past its first step.
        Assert.Contains("background", ToolResultText(result, "g1"), StringComparison.OrdinalIgnoreCase);
        var operation = Assert.Single(world.Runtime.ListOperations());
        Assert.Equal(ToolGraphTool.Name, operation.Name);
        await gate.Entered.WaitAsync(Limit);
        Assert.Equal(AgentOperationProviderStatus.Running, world.Status(operation.OperationId));
        Assert.Empty(echoes);

        gate.Release();
        await world.WaitForTerminalAsync(operation.OperationId);

        Assert.Equal(AgentOperationProviderStatus.Completed, world.Status(operation.OperationId));
        Assert.Equal(["one"], echoes);
        using var summary = JsonDocument.Parse(world.Operation(operation.OperationId).Completion!.Summary!);
        Assert.Equal("completed", summary.RootElement.GetProperty("status").GetString());
        // The same result a synchronous run gives the model, retrievable through the operation.
        Assert.Contains("\"one\"", world.Operation(operation.OperationId).Completion!.Summary);

        var outer = Assert.Single(probe.Calls, call => call.Name == ToolGraphTool.Name);
        Assert.Null(outer.Plan);
        var steps = probe.Calls.Where(call => call.Name is "Gate" or "Echo").OrderBy(call => call.Plan!.StepId).ToList();
        Assert.Equal(["a", "b"], steps.Select(call => call.Plan!.StepId));
        Assert.All(steps, call => Assert.Equal(outer.InvocationId, call.ParentInvocationId));
        Assert.All(steps, call => Assert.Equal("g1", call.Plan!.PlanId));
    }

    [Fact]
    public async Task ASynchronousChoiceStillRunsInTheTurn_AndSoDoesAnEnvelopeWithoutAMode()
    {
        foreach (var mode in new string?[] { "synchronous", null })
        {
            var echoes = new List<string>();
            var client = new FakeChatClient();
            client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
                """{"steps":[{"id":"a","call":"Echo","args":{"text":"now"}}]}""", mode));
            client.EnqueueTextResponse("done");
            await using var world = await World.BuildAsync(client, null, [EchoTool(echoes)]);

            var result = await world.RunAsync("go");

            Assert.Equal(["now"], echoes);
            Assert.Contains("completed", ToolResultText(result, "g1"));
            Assert.Empty(world.Runtime.ListOperations());
        }
    }

    [Fact]
    public async Task CancellingTheOperationCancelsThePlan_RunningCallsGetCancellation_UnstartedStepsAreNotRun()
    {
        var gate = new Gate();
        var echoes = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Gate","args":{}},{"id":"b","call":"Echo","args":{"text":"never"},"after":["a"]}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, null, [gate.Tool(), EchoTool(echoes)]);
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;
        await gate.Entered.WaitAsync(Limit);

        await world.Runtime.CancelOperationAsync(id);
        await world.WaitForTerminalAsync(id);

        Assert.True(gate.SawCancellation);
        Assert.Empty(echoes);
        var completion = world.Operation(id).Completion;
        Assert.NotNull(completion);
        using var summary = JsonDocument.Parse(completion!.Summary!);
        Assert.Equal("cancelled", summary.RootElement.GetProperty("status").GetString());
        var stepsById = summary.RootElement.GetProperty("steps").EnumerateArray().ToDictionary(step => step.GetProperty("id").GetString()!);
        // The same result a cancelled foreground plan gives: the running step failed as cancelled, the unstarted one was not run.
        Assert.Equal("failed", stepsById["a"].GetProperty("status").GetString());
        Assert.Equal("cancelled", stepsById["a"].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("not_run", stepsById["b"].GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheBackgroundPlanIsExemptFromTheFunctionTimeout_ItsStepsAreNot()
    {
        // Per-call timeout 1 s. The plan runs two 600 ms steps (1.2 s in all, longer than the timeout) and a 5 s step that times out. The margins are wide so a loaded machine does not tip a step over its timeout.
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Wait","args":{"ms":600}},{"id":"b","call":"Wait","args":{"ms":600},"after":["a"]},{"id":"c","call":"Wait","args":{"ms":5000},"after":["b"],"onError":"continue"}]}""",
            "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(
            client, null, [WaitTool()], configure: config => config = config.WithFunctionTimeout(TimeSpan.FromMilliseconds(1000)));
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        await world.WaitForTerminalAsync(id);

        using var summary = JsonDocument.Parse(world.Operation(id).Completion!.Summary!);
        var steps = summary.RootElement.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal("succeeded", steps[0].GetProperty("status").GetString());
        Assert.Equal("succeeded", steps[1].GetProperty("status").GetString());
        Assert.Equal("failed", steps[2].GetProperty("status").GetString());
        Assert.Equal("partial", summary.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnInvalidPlanChosenForTheBackgroundIsStillReturnedAsInvalidPlan()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope("""{"steps":[{"tool":"Echo","arguments":{"text":"x"}}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        var echoes = new List<string>();
        await using var world = await World.BuildAsync(client, null, [EchoTool(echoes)]);

        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;
        await world.WaitForTerminalAsync(id);

        Assert.Empty(echoes);
        using var json = JsonDocument.Parse(world.Operation(id).Completion!.Summary!);
        Assert.Equal("invalid_plan", Assert.Single(json.RootElement.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ALargeBackgroundPlanResultReachesTheModelCompleteAsValidJson()
    {
        var big = new string('b', 70_000);
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Envelope(
            """{"steps":[{"id":"a","call":"Big","args":{},"show":true},{"id":"b","call":"Echo","args":{"text":"two"},"after":["a"],"show":true}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, null, [BigTool(big), EchoTool([])]);

        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;
        await world.WaitForTerminalAsync(id);
        var deadline = DateTimeOffset.UtcNow + Limit;
        static FunctionResultContent? Notified(IEnumerable<ChatMessage> request) => request
            .Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .FirstOrDefault(c => c.CallId.StartsWith("agent_op_", StringComparison.Ordinal));
        // The model adds to its captured requests while this reads them: read a copy, and try again if the list changed under the copy.
        static IReadOnlyList<IEnumerable<ChatMessage>> Snapshot(Func<IEnumerable<IEnumerable<ChatMessage>>> read)
        {
            while (true)
            {
                try { return [.. read()]; }
                catch (InvalidOperationException) { }
                catch (ArgumentException) { }
            }
        }
        while (!Snapshot(() => client.CapturedRequests).Any(request => Notified(request) is not null) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);

        var notified = Notified(Snapshot(() => client.CapturedRequests).Last(request => Notified(request) is not null))!;
        var result = notified.Result switch { JsonElement element => element.GetRawText(), string text => text, _ => "" };
        using var json = JsonDocument.Parse(result);
        Assert.Equal("completed", json.RootElement.GetProperty("status").GetString());
        // Complete: the large value and the step after it, not a 4096-character cut of the text.
        Assert.Contains(big, result);
        Assert.Contains("two", result);
        Assert.Equal(world.Operation(id).Completion!.ResultPayload!.Text, result);
        Assert.True(world.Operation(id).Completion!.Summary!.Length <= 4096);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static AIFunction BigTool(string value) => HPDAIFunctionFactory.Create(
        (_, _, _) => Task.FromResult<object?>(value),
        new HPDAIFunctionFactoryOptions
        {
            Name = "Big",
            Description = "Returns a large text.",
            ReadOnly = true,
            FunctionPermission = NoPermission("Big"),
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
        });

    private static Dictionary<string, object?> Envelope(string plan, string? mode)
    {
        var json = mode is null
            ? $$"""{"arguments":{{plan}} }"""
            : $$$"""{"arguments":{{{plan}}},"invocation":{"mode":"{{{mode}}}"}}""";
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
    }

    private static string ToolResultText(AgentTurnResult result, string callId) =>
        result.Events.OfType<ToolCallResultEvent>().Single(evt => evt.CallId == callId).Result.Text!;

    private static AIFunctionPermissionDeclaration NoPermission(string name) => new()
    {
        RequiresPermission = false, Authority = "function/" + name, Source = PermissionDeclarationSource.FrameworkDefault
    };

    private static AIFunction EchoTool(List<string> log) => HPDAIFunctionFactory.Create(
        (args, _, _) =>
        {
            var text = args["text"] is JsonElement element ? element.GetString()! : args["text"]!.ToString()!;
            lock (log) log.Add(text);
            return Task.FromResult<object?>(text);
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Echo",
            Description = "Returns its text.",
            ReadOnly = true,
            FunctionPermission = NoPermission("Echo"),
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()
        });

    private static AIFunction WaitTool() => HPDAIFunctionFactory.Create(
        async (args, _, ct) =>
        {
            var ms = args.TryGetValue("ms", out var value) ? Convert.ToInt32(value is JsonElement e ? e.GetInt32() : value) : 0;
            await Task.Delay(ms, ct);
            return "waited";
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Wait",
            Description = "Waits.",
            FunctionPermission = NoPermission("Wait"),
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"ms":{"type":"integer"}},"required":["ms"]}""").RootElement.Clone()
        });

    /// <summary>A tool that blocks until released or cancelled.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public bool SawCancellation { get; private set; }
        public void Release() => _release.TrySetResult();

        public AIFunction Tool() => HPDAIFunctionFactory.Create(
            async (_, _, ct) =>
            {
                _entered.TrySetResult();
                try { await _release.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { SawCancellation = true; throw; }
                return "open";
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Gate",
                Description = "Blocks until released.",
                FunctionPermission = NoPermission("Gate"),
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
            });
    }

    private sealed class Probe : IAgentMiddleware
    {
        public sealed record Call(string Name, string InvocationId, string? ParentInvocationId, PlanLink? Plan);

        public List<Call> Calls { get; } = [];

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var current = context.Group.Current;
            lock (Calls)
                Calls.Add(new Call(current.FunctionName ?? "", current.Identity.InvocationId, current.Identity.ParentInvocationId, current.Identity.Plan));
            return Task.CompletedTask;
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private string _sessionId = "";
        public AgentRuntime Runtime { get; private init; } = null!;

        public static async Task<World> BuildAsync(
            FakeChatClient client, IAgentMiddleware? middleware, AIFunction[] tools, Func<AgentConfig, AgentConfig>? configure = null)
        {
            var config = new AgentConfig { Name = "tg-bg" }.WithToolGraph();
            config = config with { Clients = config.Clients with { Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
                ModelName = "test-model",
                Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
            } } };
            config = config with { MaxAgenticIterations = 10 };
            foreach (var tool in tools)
                config = config with { Functions = config.Functions.Add(tool is HPDAIFunctionFactory.HPDAIFunction ? tool : HPDAIFunctionFactory.Import(tool, explicitlyUngoverned: true)) };
            if (configure is not null) config = configure(config);
            var builder = new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition);
            if (middleware is not null) builder.WithMiddleware(middleware);
            var runtime = await builder.AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
            return new World { Runtime = runtime, _sessionId = (await runtime.CreateSessionAsync()).SessionId };
        }

        public Task<AgentTurnResult> RunAsync(string text) =>
            Runtime.RunAsync(text, _sessionId, cancellationToken: new CancellationTokenSource(Limit).Token);

        public AgentOperationSnapshot Operation(string id) => Runtime.ListOperations().Single(o => o.OperationId == id);

        public AgentOperationProviderStatus Status(string id) => Operation(id).ProviderStatus;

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

        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
}
