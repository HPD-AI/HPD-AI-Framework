using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Completion of an invocation (proposal 048 §9.1, §9.6): the AfterFunction context carries the group and the
/// identity; everything downstream is built from the value after AfterFunction.
/// </summary>
public sealed class AfterFunctionCompletionTests : AgentTestBase
{
    private const string Secret = "SECRET-TOKEN-123";

    // ── AfterFunctionContext: Group and identity ───────────────────────────────

    [Fact]
    public async Task AfterContext_SingleCall_CarriesGroupOfOne_AndTheIdentityAdmissionSaw()
    {
        var probe = new CompletionProbe();
        var outcomes = await RunGroupAsync(probe, ["Alpha"]);

        var after = Assert.Single(probe.After);
        Assert.Equal(InvocationGroupKind.Single, after.Group.Kind);
        Assert.Equal(0, after.Group.Position);
        Assert.Equal(probe.Admission[0].Identity, after.Identity);
        Assert.Equal(outcomes[0].Identity, after.Identity);
        Assert.Equal(probe.Admission[0].Identity.GroupId, after.Group.GroupId);
    }

    [Fact]
    public async Task AfterContext_ModelBatch_CarriesTheGroupAndTheIdentityAdmissionSaw()
    {
        var probe = new CompletionProbe { RedactAlpha = true };
        var outcomes = await RunGroupAsync(probe, ["Alpha", "Beta", "Gamma"]);

        Assert.Equal(3, probe.After.Count);
        for (var index = 0; index < 3; index++)
        {
            var after = probe.After[index];
            Assert.Equal(InvocationGroupKind.ModelBatch, after.Group.Kind);
            Assert.Equal(index, after.Group.Position);
            Assert.Equal(probe.Admission[index].Identity, after.Identity);
            Assert.Equal(["Alpha", "Beta", "Gamma"], after.Group.Calls.Select(c => c.FunctionName));
            Assert.Equal(probe.Admission[index].Identity.GroupId, after.Group.GroupId);
        }

        // Alpha's hook changed only Alpha.
        Assert.Equal("Beta result", outcomes[1].Result);
        Assert.Equal("[redacted]", outcomes[0].Result);
    }

    // ── Downstream values come from the value after AfterFunction ───────────────────────────────

    [Fact]
    public async Task RedactedValue_NeverReachesEventsPayloadOrModelMessage()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Leaky", "call-1");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new RedactingMiddleware()], tools: [Tool("Leaky", () => $"token={Secret}")]);
        var result = await agent.RunAsync("go");

        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal("[redacted]", toolResult.Result.Text);
        Assert.Equal("[redacted]", Assert.Single(result.ToolCalls).Result!.Text);
        var modelResult = client.CapturedRequests[1].SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result;
        Assert.Equal("[redacted]", modelResult);
        foreach (var evt in result.Events)
            Assert.DoesNotContain(Secret, evt.ToString(), StringComparison.Ordinal);
        foreach (var message in client.CapturedRequests.SelectMany(r => r))
            foreach (var content in message.Contents)
                Assert.DoesNotContain(Secret, content.ToString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offloading_RunsOnTheValueAfterAfterFunction()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("OffloadProbe", "call-offload");
        client.EnqueueTextResponse("done");
        var store = new InMemoryContentStore();
        var tool = HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>(new HPD.Agent.Tests.Tools.OffloadResult("summary", new string('x', 80_000))),
            new HPDAIFunctionFactoryOptions
            {
                Name = "OffloadProbe",
                ResultType = typeof(HPD.Agent.Tests.Tools.OffloadResult),
                SerializerOptions = HPD.Agent.Tests.Tools.ToolResultLifecycleJsonContext.Default.Options,
                ContentProjectionPlan = new(typeof(HPD.Agent.Tests.Tools.OffloadResult),
                    [new("/evidence", "evidence", ContentSensitivity.Internal)])
            });

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithContentStore(store)
            .WithMiddleware(new ReplaceMiddleware(JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["summary"] = "short replacement" })))
            .AddAgent("after-offload", new AgentConfig
            {
                Name = "after-offload",
                ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 64 * 1024 }
            }
                .WithChatClient(new IdentifiedClient(client))
                .WithNativeFunction(tool))
            .BuildAsync();
        var session = (await agent.CreateSessionAsync("after-offload-session")).Key;
        await agent.RunAsync(new UserMessagesInputEvent
        {
            SessionId = session.SessionId,
            ThreadId = session.ThreadId,
            Messages = [new(ChatRole.User, "go")]
        });

        var modelResult = client.CapturedRequests[1].SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result;
        var json = Assert.IsType<JsonElement>(modelResult);
        Assert.Equal("short replacement", json.GetProperty("summary").GetString());
        Assert.False(json.TryGetProperty("evidence", out _));
        // The replaced value had no content to offload: nothing was stored from the discarded raw value.
        Assert.Empty(await store.QueryAsync(ContentScope.Create("after-offload-session")));
    }

    [Fact]
    public async Task AfterFunction_CanChangeDisposition_AndStopTheExecution()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Risky", "call-1");
        client.EnqueueTextResponse("never requested");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new StoppingMiddleware()], tools: [Tool("Risky", () => "value")]);
        var result = await agent.RunAsync("go");

        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal(FunctionInvocationDisposition.Failed, toolResult.Disposition);
        Assert.Equal("policy_stop", toolResult.DispositionReasonCode);
        Assert.Equal("stopped by policy", toolResult.Result.Text);
        // The result was committed, then the loop ended without another model turn.
        Assert.Single(client.CapturedRequests);
    }

    [Fact]
    public async Task ThrowingAfterFunction_PublishesErrorEvent_AndContinuesWithTheValue()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Plain", "call-1");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new ThrowingMiddleware()], tools: [Tool("Plain", () => "kept value")]);
        var result = await agent.RunAsync("go");

        var journal = await agent.SessionStore.CollectThreadEventsAsync(result.Thread!.Value);
        Assert.Contains(journal!, e => e is MiddlewareErrorEvent { SourceName: "AfterFunctionMiddleware" });
        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal(FunctionInvocationDisposition.Success, toolResult.Disposition);
        Assert.Equal("kept value", toolResult.Result.Text);
        Assert.Equal(2, client.CapturedRequests.Count);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private static AIFunction Tool(string name, Func<object?> body) =>
        HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult(body()), new HPDAIFunctionFactoryOptions { Name = name });

    private static async Task<IReadOnlyList<FunctionExecutionOutcome>> RunGroupAsync(IAgentMiddleware middleware, string[] calls)
    {
        var tools = calls.Select(name => Tool(name, () => $"{name} result")).ToList();
        var pipeline = new AgentMiddlewarePipeline([middleware]);
        var coordinator = new InvocationCoordinator(new FunctionExecutionCore(pipeline));
        var group = InvocationGroup.ForModelCalls(
            calls.Select(name => FunctionExecutionCore.NormalizeProviderFunctionCall(
                new FunctionCallContent($"call-{name}", name, new Dictionary<string, object?>()))).ToList(),
            "execution-1");
        return await coordinator.ExecuteGroupAsync(
            group, new ChatOptions { Tools = [.. tools] }, new AgentRunConfig(), CreateAgentContext(), CancellationToken.None);
    }

    private sealed record AfterSnapshot(
        string FunctionName,
        InvocationIdentity Identity,
        InvocationGroupView Group);

    private sealed class CompletionProbe : IAgentMiddleware
    {
        public List<InvocationGroupCall> Admission { get; } = [];
        public List<AfterSnapshot> After { get; } = [];
        public bool RedactAlpha { get; init; }

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            lock (Admission) Admission.Add(context.Group.Current);
            return Task.CompletedTask;
        }

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            After.Add(new AfterSnapshot(
                context.Function!.Name, context.InvocationIdentity, context.Group));
            if (RedactAlpha && context.Function.Name == "Alpha") context.Result = "[redacted]";
            return Task.CompletedTask;
        }
    }

    private sealed class RedactingMiddleware : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            if (context.Result is string text && text.Contains(Secret, StringComparison.Ordinal))
                context.Result = "[redacted]";
            return Task.CompletedTask;
        }
    }

    private sealed class ReplaceMiddleware(object replacement) : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            context.Result = replacement;
            return Task.CompletedTask;
        }
    }

    private sealed class StoppingMiddleware : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            context.Result = "stopped by policy";
            context.SetOutcome(FunctionInvocationOutcome.Failed("policy_stop"));
            context.UpdateState(state => state with { IsTerminated = true, TerminationReason = "policy_stop" });
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingMiddleware : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("hook failed");
    }

    private sealed class IdentifiedClient(FakeChatClient inner) : DelegatingChatClient(inner)
    {
        public override object? GetService(Type type, object? key = null)
            => type == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
                ? HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe(
                    "test", "test", HPD.Agent.Providers.ProviderClientFamily.Chat,
                    "fake", "test/chat", "test/final")
                : base.GetService(type, key);
    }
}
