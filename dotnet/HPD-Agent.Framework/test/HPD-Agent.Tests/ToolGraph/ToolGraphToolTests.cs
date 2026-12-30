using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 step 6.6: <c>execute_tool_graph</c> registered as an ordinary tool of an agent that sets
/// <see cref="AgentConfig.ToolGraph"/>, run through the real agent pipeline with a scripted model.
/// </summary>
public sealed class ToolGraphToolTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // ── Registration ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ToolGraphIsOffByDefault_AndRegistersTheToolWhenConfigured()
    {
        var off = await BuildAsync(new AgentConfig { Name = "off" }, new FakeChatClient());
        Assert.DoesNotContain(ToolGraphTool.Name, FunctionNames(off));

        var on = await BuildAsync(new AgentConfig { Name = "on" }.WithToolGraph(), new FakeChatClient());
        Assert.Contains(ToolGraphTool.Name, FunctionNames(on));
    }

    [Fact]
    public async Task TheDescriptionIsTheDiagram_AndTheSchemaIsMinimalUnlessFullIsSet()
    {
        var minimal = ToolOf(await BuildAsync(new AgentConfig { Name = "m" }.WithToolGraph(), new FakeChatClient()));
        Assert.Equal(ToolGraphInstructions.Render(ToolGraphOperatorSet.Default), minimal.Description);
        // The model chooses synchronous or background per call, so the plan sits under "arguments" of the envelope.
        Assert.Equal(
            FunctionInvocationEnvelope.CreateSchema(ToolGraphSchema.Compose(ToolGraphPlan.AIContract.JsonSchema)).GetRawText(),
            minimal.JsonSchema.GetRawText());

        var full = ToolOf(await BuildAsync(
            new AgentConfig { Name = "f" }.WithToolGraph(g => g with { FullSchema = true }), new FakeChatClient()));
        var composed = ToolGraphSchema.Compose(
            ToolGraphPlan.AIContract.JsonSchema, mode: ToolGraphSchemaMode.Full);
        Assert.Equal(FunctionInvocationEnvelope.CreateSchema(composed).GetRawText(), full.JsonSchema.GetRawText());
        Assert.True(full.JsonSchema.GetRawText().Length > minimal.JsonSchema.GetRawText().Length);
        Assert.DoesNotContain("\"description\"", full.JsonSchema.GetRawText());
    }

    [Fact]
    public async Task TheMathOperatorsAndHostFunctionsReachTheSchemaAndTheDescription()
    {
        var host = new DoubleFunction();
        var plain = ToolOf(await BuildAsync(new AgentConfig { Name = "p" }.WithToolGraph(g => g with { FullSchema = true }), new FakeChatClient()));
        var configured = ToolOf(await BuildAsync(
            new AgentConfig { Name = "c" }.WithToolGraph(g => g with { FullSchema = true, IncludeMathOperators = true }),
            new FakeChatClient(), host));

        Assert.DoesNotContain("op.sqrt", plain.JsonSchema.GetRawText());
        Assert.Contains("op.sqrt", configured.JsonSchema.GetRawText());
        Assert.Contains("op.triple", configured.JsonSchema.GetRawText());
        Assert.Contains("triple", configured.Description);
        Assert.Contains("Math extras", configured.Description);
        Assert.DoesNotContain("Math extras", plain.Description);
    }

    [Fact]
    public async Task TheToolIsNotIdempotentNotReadOnlyAndExemptFromTheFunctionTimeout()
    {
        var tool = Assert.IsAssignableFrom<HPDAIFunctionFactory.HPDAIFunction>(
            ToolOf(await BuildAsync(new AgentConfig { Name = "d" }.WithToolGraph(), new FakeChatClient())));

        Assert.Equal(ReplayPolicy.Never, tool.Replay);
        Assert.False(tool.ReadOnly);
        Assert.Equal(AgentInvocationModePolicy.ModelChoice, tool.InvocationModePolicy);
        Assert.Equal(true, tool.AdditionalProperties[HPD.Agent.Middleware.Function.FunctionTimeoutMiddleware.ExemptKey]);
        Assert.False(tool.PermissionDeclaration!.RequiresPermission);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutBackground_TheToolIsSynchronousOnlyAndTakesThePlanItself(bool full)
    {
        var tool = Assert.IsAssignableFrom<HPDAIFunctionFactory.HPDAIFunction>(ToolOf(await BuildAsync(
            new AgentConfig { Name = "sync" }.WithToolGraph(g => g with { AllowBackground = false, FullSchema = full }),
            new FakeChatClient())));
        var plain = ToolGraphSchema.Compose(
            ToolGraphPlan.AIContract.JsonSchema, mode: full ? ToolGraphSchemaMode.Full : ToolGraphSchemaMode.Minimal);

        Assert.Equal(AgentInvocationModePolicy.SynchronousOnly, tool.InvocationModePolicy);
        Assert.Equal(plain.GetRawText(), tool.JsonSchema.GetRawText());
        Assert.DoesNotContain("\"invocation\"", tool.JsonSchema.GetRawText());
        Assert.False(tool.UsesInvocationEnvelope);

        var on = ToolOf(await BuildAsync(
            new AgentConfig { Name = "bg" }.WithToolGraph(g => g with { FullSchema = full }), new FakeChatClient()));
        Assert.Contains("\"invocation\"", on.JsonSchema.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDescriptionMatchesTheInputContract_ForBothBackgroundSettings(bool allowBackground)
    {
        var tool = Assert.IsAssignableFrom<HPDAIFunctionFactory.HPDAIFunction>(ToolOf(await BuildAsync(
            new AgentConfig { Name = "desc" }.WithToolGraph(g => g with { AllowBackground = allowBackground }), new FakeChatClient())));
        var description = tool.Description;
        var schema = tool.JsonSchema.GetRawText();

        if (allowBackground)
        {
            // The envelope: {"arguments": plan, "invocation"?: {"mode"}}, and the background sentence says so.
            Assert.Contains("\"arguments\"", schema);
            Assert.Contains("\"invocation\"", schema);
            Assert.Contains("send it as {#quot;arguments#quot;: plan}", description);
            Assert.Contains("run it in the background", description);
            Assert.Equal(ToolGraphInstructions.Render(new ToolGraphOperatorSet(false), []), description);
        }
        else
        {
            // The plan itself: no envelope in the schema, none in the description, no background sentence.
            Assert.False(tool.UsesInvocationEnvelope);
            Assert.DoesNotContain("\"invocation\"", schema);
            Assert.DoesNotContain("arguments#quot;: plan", description);
            Assert.DoesNotContain("invocation", description);
            Assert.DoesNotContain("background", description);
            Assert.DoesNotContain("notification", description);
            Assert.Contains("send the plan itself as the arguments", description);
            // The sentence is the only difference from the default text.
            Assert.Equal(
                ToolGraphInstructions.Render(new ToolGraphOperatorSet(false), []).Replace(
                    "send it as {#quot;arguments#quot;: plan} · add #quot;invocation#quot;: {#quot;mode#quot;: #quot;background#quot;} to run it in the background; its result then arrives later as a notification",
                    "send the plan itself as the arguments", StringComparison.Ordinal),
                description);
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(200)]
    public async Task TheDescriptionShowsTheConfiguredMaxSteps(int maxSteps)
    {
        var tool = ToolOf(await BuildAsync(
            new AgentConfig { Name = "steps" }.WithToolGraph(g => g with { MaxSteps = maxSteps }), new FakeChatClient()));

        Assert.Contains($"at most {maxSteps} steps", tool.Description);
        if (maxSteps != 64)
            Assert.DoesNotContain("at most 64 steps", tool.Description);
        // The default is the embedded diagram as shipped; only that phrase changes otherwise.
        Assert.Equal(
            ToolGraphInstructions.Render(new ToolGraphOperatorSet(false), []).Replace("at most 64 steps", $"at most {maxSteps} steps", StringComparison.Ordinal),
            tool.Description);
    }

    [Fact]
    public void TheRenderedText_OfTheDefault_IsTheEmbeddedDiagramAndOnlyTheBackgroundSentenceChangesWithoutBackground()
    {
        var on = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default);
        var off = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, allowBackground: false);
        Assert.Equal(ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, null, true), on);
        Assert.NotEqual(on, off);
        Assert.Equal(on.Split('\n').Length, off.Split('\n').Length);
        Assert.Equal(1, on.Split('\n').Zip(off.Split('\n')).Count(static pair => pair.First != pair.Second));
    }

    [Fact]
    public async Task WithoutBackground_APlanCallStillRuns_AndABackgroundRequestIsNotOffered()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", PlainPlan(
            """{"steps":[{"id":"a","call":"Echo","args":{"text":"one"},"show":true}]}"""));
        client.EnqueueTextResponse("done");
        var echoes = new List<string>();
        var runtime = await BuildRuntimeAsync(
            new AgentConfig { Name = "sync-run" }.WithToolGraph(g => g with { AllowBackground = false }), client, tools: [Echo(echoes)]);

        var result = await RunAsync(runtime, "go");

        Assert.Equal(["one"], echoes);
        Assert.Contains("completed", ToolResultText(result, "g1"));
        Assert.Empty(runtime.ListOperations());
        Assert.DoesNotContain("background", ToolOf(await runtime.GetAgentAsync()).JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // ── A step is never a background operation ───────────────────────────────

    private static AIFunction Tool(string name, AgentInvocationModePolicy policy) => HPDAIFunctionFactory.Create(
        async (_, _, ct) => { await Task.Delay(20, ct); return "done"; },
        new HPDAIFunctionFactoryOptions
        {
            Name = name,
            Description = "A tool with an invocation mode policy.",
            ReadOnly = true,
            InvocationModePolicy = policy,
            FunctionPermission = new AIFunctionPermissionDeclaration { RequiresPermission = false, Authority = "function/" + name, Source = PermissionDeclarationSource.FrameworkDefault },
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()
        });

    private static async Task<(string Result, AgentRuntime Runtime)> RunPlanAsync(AIFunction tool, string steps)
    {
        AIFunction[] tools = [tool, Echo([])];
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan($$"""{"steps":{{steps}}}"""));
        client.EnqueueTextResponse("done");
        var runtime = await BuildRuntimeAsync(new AgentConfig { Name = "bg-step" }.WithToolGraph(), client, tools: tools);
        var result = await RunAsync(runtime, "go");
        return (ToolResultText(result, "g1"), runtime);
    }

    [Theory]
    [InlineData("""{"arguments":{"text":"x"}}""")]
    [InlineData("""{"arguments":{"text":"x"},"invocation":{"mode":"synchronous"}}""")]
    [InlineData("""{"arguments":{"text":"x"},"invocation":{"mode":"background"}}""")]
    public async Task AStepOfABackgroundCapableTool_AlwaysRunsAsANormalStep_WhateverModeItAsksFor(string args)
    {
        var (result, runtime) = await RunPlanAsync(Tool("Bg", AgentInvocationModePolicy.ModelChoice), $$"""[{"id":"a","call":"Bg","args":{{args}},"show":true}]""");

        // The step ran inside the plan and gave its real result; no operation was started for it.
        Assert.Empty(runtime.ListOperations());
        Assert.Contains("\"completed\"", result);
        Assert.Contains("\"output\":\"done\"", result);
    }

    [Fact]
    public async Task AToolThatOnlyRunsInTheBackground_IsANormalStepInAPlan()
    {
        var (result, runtime) = await RunPlanAsync(
            Tool("OnlyBg", AgentInvocationModePolicy.BackgroundOnly),
            """[{"id":"a","call":"OnlyBg","args":{"text":"x"},"show":true},{"call":"Echo","args":{"text":"${a}"},"show":true}]""");

        Assert.Empty(runtime.ListOperations());
        Assert.Contains("\"completed\"", result);
        Assert.Contains("\"output\":\"done\"", result);
    }

    [Fact]
    public async Task ABackgroundModeComputedFromAReference_AlsoRunsAsANormalStep()
    {
        var (result, runtime) = await RunPlanAsync(Tool("Bg", AgentInvocationModePolicy.ModelChoice),
            """[{"id":"m","value":"background"},{"id":"a","call":"Bg","args":{"arguments":{"text":"x"},"invocation":{"mode":"${m}"}},"show":true}]""");

        Assert.Empty(runtime.ListOperations());
        Assert.Contains("\"completed\"", result);
        Assert.Contains("\"output\":\"done\"", result);
    }

    [Fact]
    public async Task OnlyThePlanCallAsAWholeCanRunInTheBackground_ItsStepsStillRunInsideIt()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"OnlyBg","args":{"text":"x"},"show":true}]}""", mode: "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted"); // The plan can finish while the turn still runs.
        var runtime = await BuildRuntimeAsync(new AgentConfig { Name = "whole" }.WithToolGraph(), client, tools: [Tool("OnlyBg", AgentInvocationModePolicy.BackgroundOnly)]);
        await RunAsync(runtime, "go");

        // One operation: the plan. Its step is a child call inside it, not a second operation.
        var operation = Assert.Single(runtime.ListOperations());
        Assert.Equal(ToolGraphTool.Name, operation.Name);
    }

    [Fact]
    public async Task ABarePlanWithoutTheEnvelope_IsRefused_WhenBackgroundIsAllowed()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", PlainPlan("""{"steps":[{"id":"a","call":"Echo","args":{"text":"one"},"show":true}]}"""));
        client.EnqueueTextResponse("done");
        var echoes = new List<string>();
        var runtime = await BuildRuntimeAsync(new AgentConfig { Name = "bare" }.WithToolGraph(), client, tools: [Echo(echoes)]);

        var result = await RunAsync(runtime, "go");

        // With AllowBackground the tool takes the envelope {"arguments": plan, "invocation"?}; a bare plan is refused before anything runs.
        Assert.Empty(echoes);
        var text = ToolResultText(result, "g1");
        Assert.Contains("invalid_invocation_envelope", text);
        Assert.Contains("arguments", text);
    }

    [Fact]
    public async Task AToolNamedLikeTheGraphToolIsRejected()
    {
        var client = new FakeChatClient();
        var impostor = AIFunctionFactory.Create(() => "x", ToolGraphTool.Name);
        await Assert.ThrowsAnyAsync<Exception>(() => BuildAsync(new AgentConfig { Name = "clash" }.WithToolGraph(), client, tools: [impostor]));
    }

    [Fact]
    public void ConfigFieldsHaveTheirDefaults_AndRoundTripThroughJson()
    {
        var config = new ToolGraphSettings();
        Assert.False(config.FullSchema);
        Assert.False(config.IncludeMathOperators);
        Assert.Empty(config.ExcludedTools);
        Assert.Equal(ToolGraphSettings.DefaultTimeout, config.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(30), ToolGraphSettings.DefaultTimeout);

        var set = config with { FullSchema = true, IncludeMathOperators = true, ExcludedTools = ["Danger"] };
        var run = RunSections.ToolGraph.Resolve(set, new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 3 } });
        Assert.True(run.FullSchema);
        Assert.True(run.IncludeMathOperators);
        Assert.Equal(["Danger"], run.ExcludedTools.ToArray());
        Assert.Equal(3, run.MaxSteps);
        Assert.Contains(
            "ExcludedTools",
            Assert.Single((set with { ExcludedTools = [" "] }).Validate("ToolGraph")));
    }

    // ── Through the agent ────────────────────────────────────────────────────

    [Fact]
    public async Task AValidPlanRunsItsStepsAsChildCalls_UnderTheSameHooks()
    {
        var probe = new Probe();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Echo","args":{"text":"one"},"show":true},{"id":"b","call":"Echo","args":{"text":"${a}"},"show":true}]}"""));
        client.EnqueueTextResponse("done");
        var echoes = new List<string>();
        var runtime = await BuildRuntimeAsync(
            new AgentConfig { Name = "run" }.WithToolGraph(), client, middlewares: [probe], tools: [Echo(echoes)]);

        var result = await RunAsync(runtime, "go");

        Assert.Equal(["one", "one"], echoes);
        var calls = probe.Calls.Where(call => call.Name == "Echo").OrderBy(call => call.Plan!.StepId).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(["a", "b"], calls.Select(call => call.Plan!.StepId));
        Assert.All(calls, call => Assert.NotNull(call.ParentInvocationId));
        var outer = Assert.Single(probe.Calls, call => call.Name == ToolGraphTool.Name);
        Assert.Null(outer.Plan);
        Assert.All(calls, call => Assert.Equal(outer.InvocationId, call.ParentInvocationId));
        Assert.Contains("completed", ToolResultText(result, "g1"));
    }

    [Fact]
    public async Task AnInvalidPlanReturnsOneInvalidPlanErrorWithTheCorrection_AndRunsNothing()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"tool":"Echo","arguments":{"text":"x"}}]}"""));
        client.EnqueueTextResponse("done");
        var echoes = new List<string>();
        var runtime = await BuildRuntimeAsync(new AgentConfig { Name = "bad" }.WithToolGraph(), client, tools: [Echo(echoes)]);

        var result = await RunAsync(runtime, "go");

        Assert.Empty(echoes);
        using var json = JsonDocument.Parse(ToolResultText(result, "g1"));
        var error = Assert.Single(json.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal("invalid_plan", error.GetProperty("code").GetString());
        var corrected = error.GetProperty("corrected");
        Assert.Equal("Echo", corrected.GetProperty("steps")[0].GetProperty("call").GetString());
        Assert.Equal("x", corrected.GetProperty("steps")[0].GetProperty("args").GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExcludedToolsAreRefused_TheGraphToolItself_AndTheHostsList()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"call":"execute_tool_graph","args":{"steps":[]}},{"call":"Echo","args":{"text":"x"}}]}"""));
        client.EnqueueToolCall(ToolGraphTool.Name, "g2", Plan("""{"steps":[{"call":"Echo","args":{"text":"x"}}]}"""));
        client.EnqueueTextResponse("done");
        var echoes = new List<string>();
        var runtime = await BuildRuntimeAsync(
            new AgentConfig { Name = "ex" }.WithToolGraph(g => g with { ExcludedTools = ["Echo"] }), client, tools: [Echo(echoes)]);

        var result = await RunAsync(runtime, "go");

        Assert.Empty(echoes);
        Assert.Contains("excluded_tool", ToolResultText(result, "g1"));
        Assert.Contains("excluded_tool", ToolResultText(result, "g2"));
    }

    [Fact]
    public async Task AHostFunctionIsUsableInAPlan()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Echo","args":{"text":"x"}},{"id":"v","value":{"triple":[7]},"show":true}]}"""));
        client.EnqueueTextResponse("done");
        var runtime = await BuildRuntimeAsync(new AgentConfig { Name = "host" }.WithToolGraph(), client, new DoubleFunction(), tools: [Echo([])]);

        var result = await RunAsync(runtime, "go");

        var text = ToolResultText(result, "g1");
        Assert.Contains("completed", text);
        using var json = JsonDocument.Parse(text);
        var value = json.RootElement.GetProperty("steps").EnumerateArray().Single(step => step.TryGetProperty("id", out var id) && id.GetString() == "v");
        Assert.Equal(21, value.GetProperty("output").GetDouble());
    }

    [Fact]
    public async Task ThePermissionsOfTheStepsApply_AndTheOuterCallAsksForNone()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan("""{"steps":[{"call":"Guarded","args":{"text":"x"}}]}"""));
        client.EnqueueTextResponse("done");
        var ran = new List<string>();
        var guarded = HPDAIFunctionFactory.Create(
            (args, _, _) => { ran.Add("guarded"); return Task.FromResult<object?>("ok"); },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Guarded",
                Description = "A guarded tool.",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Guarded"),
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()
            });
        var runtime = await BuildRuntimeAsync(
            new AgentConfig { Name = "perm" }.WithToolGraph(), client, tools: [guarded], permissions: true);
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var events = new List<AgentEvent>();
        // The run starts once the handler listens: a request before that would wait for an answer nobody gives.
        using var handler = new MockPermissionHandler(
            runtime, StreamOf(() => runtime.RunAsync("go", sessionId), events), answers => answers.AutoDenyAll("no"));
        await handler.WaitForCompletionAsync(Limit);

        Assert.Empty(ran);
        var request = Assert.Single(handler.CapturedRequests);
        Assert.Equal("function/Guarded", request.Authority);
    }

    [Fact]
    public async Task TheOuterCallIsExemptFromTheFunctionTimeout_TheStepsAreNot()
    {
        // The per-call timeout is 1 s. The plan runs two 600 ms steps (about 1.2 s): longer than the timeout, so the outer
        // call would time out if it were subject to it. A third step that takes 5 s alone does time out. The margins are wide for loaded machines.
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Wait","args":{"ms":600}},{"id":"b","call":"Wait","args":{"ms":600},"after":["a"]},{"id":"c","call":"Wait","args":{"ms":5000},"after":["b"],"onError":"continue"}]}"""));
        client.EnqueueTextResponse("done");
        var wait = HPDAIFunctionFactory.Create(async (args, _, ct) =>
            {
                var ms = args.TryGetValue("ms", out var value) ? Convert.ToInt32(value is JsonElement e ? e.GetInt32() : value) : 0;
                await Task.Delay(ms, ct);
                return "waited";
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Wait",
                Description = "Waits.",
                FunctionPermission = new AIFunctionPermissionDeclaration { RequiresPermission = false, Authority = "function/Wait", Source = PermissionDeclarationSource.FrameworkDefault },
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"ms":{"type":"integer"}},"required":["ms"]}""").RootElement.Clone()
            });
        var config = new AgentConfig { Name = "timeout" }.WithToolGraph(g => g with { Timeout = TimeSpan.FromSeconds(20) })
            .WithFunctionTimeout(TimeSpan.FromMilliseconds(1000));
        var runtime = await BuildRuntimeAsync(config, client, tools: [wait]);

        var result = await RunAsync(runtime, "go");

        using var json = JsonDocument.Parse(ToolResultText(result, "g1"));
        var steps = json.RootElement.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal("succeeded", steps[0].GetProperty("status").GetString());
        Assert.Equal("succeeded", steps[1].GetProperty("status").GetString());
        Assert.Equal("failed", steps[2].GetProperty("status").GetString());
        Assert.Equal("partial", json.RootElement.GetProperty("status").GetString());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>The arguments of a call: the plan under <c>arguments</c> of the model-choice envelope (synchronous unless a mode is given).</summary>
    private static Dictionary<string, object?> Plan(string json, string? mode = null)
    {
        var envelope = mode is null
            ? $$"""{"arguments":{{json}} }"""
            : $$$"""{"arguments":{{{json}}},"invocation":{"mode":"{{{mode}}}"}}""";
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(envelope)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
    }

    /// <summary>The arguments of a call of a tool that is synchronous only: the plan itself.</summary>
    private static Dictionary<string, object?> PlainPlan(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);

    private static AIFunction Echo(List<string> log) => HPDAIFunctionFactory.Create(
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
            FunctionPermission = new AIFunctionPermissionDeclaration { RequiresPermission = false, Authority = "function/Echo", Source = PermissionDeclarationSource.FrameworkDefault },
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()
        });

    private static IEnumerable<string> FunctionNames(Agent agent) =>
        agent.DefaultOptions!.Tools!.OfType<AIFunction>().Select(static function => function.Name);

    private static AIFunction ToolOf(Agent agent) =>
        agent.DefaultOptions!.Tools!.OfType<AIFunction>().Single(function => function.Name == ToolGraphTool.Name);

    private static async Task<Agent> BuildAsync(
        AgentConfig config, FakeChatClient client, IGraphFunction? host = null,
        IReadOnlyList<IAgentMiddleware>? middlewares = null, AIFunction[]? tools = null, bool permissions = false)
    {
        var runtime = await BuildRuntimeAsync(config, client, host, middlewares, tools, permissions);
        return await runtime.GetAgentAsync();
    }

    private static async Task<AgentRuntime> BuildRuntimeAsync(
        AgentConfig config, FakeChatClient client, IGraphFunction? host = null, IReadOnlyList<IAgentMiddleware>? middlewares = null,
        AIFunction[]? tools = null, bool permissions = false)
    {
        config.Clients = config.Clients with { Chat = new ChatClientSettings
        {
            Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
            ModelName = "test-model",
            Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
        } };
        config.MaxAgenticIterations = 10;
        foreach (var tool in tools ?? [])
            config.Functions.Add(tool is HPDAIFunctionFactory.HPDAIFunction ? tool : HPDAIFunctionFactory.Import(tool, explicitlyUngoverned: true));
        var builder = new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (host is not null) builder.WithToolGraphFunction(host);
        if (permissions) builder.WithPermissions();
        foreach (var middleware in middlewares ?? []) builder.WithMiddleware(middleware);
        return await builder.AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
    }

    private static async Task<AgentTurnResult> RunAsync(AgentRuntime runtime, string text) =>
        await runtime.RunAsync(text, cancellationToken: new CancellationTokenSource(Limit).Token);



    private static string ToolResultText(AgentTurnResult result, string callId) =>
        result.Events.OfType<ToolCallResultEvent>().Single(evt => evt.CallId == callId).Result.Text!;

    private static async IAsyncEnumerable<AgentEvent> StreamOf(Func<Task<AgentTurnResult>> run, List<AgentEvent> sink)
    {
        var result = await run();
        foreach (var item in result.Events)
        {
            sink.Add(item);
            yield return item;
        }
    }

    private sealed class DoubleFunction : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "triple", OperatorCategory.Function, 1, 1, [ExpressionTypes.Number], ExpressionTypes.Number, false, false, null,
            "Three times a number.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) =>
            JsonSerializer.SerializeToElement(context.Arguments[0].GetDouble() * 3);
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
}
