using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Completion of an invocation (proposal 048 §9.1, §9.6, §9.7): the AfterFunction context carries the group,
/// the identity and the earlier siblings' outcomes; everything downstream is built from the value after
/// AfterFunction; notices ride beside the result.
/// </summary>
public sealed class AfterFunctionCompletionTests : AgentTestBase
{
    private const string Secret = "SECRET-TOKEN-123";

    // ── AfterFunctionContext: Group, identity, completed siblings ───────────────────────────────

    [Fact]
    public async Task AfterContext_SingleCall_CarriesGroupOfOne_AndTheIdentityAdmissionSaw()
    {
        var probe = new CompletionProbe();
        var outcomes = await RunGroupAsync(probe, ["Alpha"]);

        var after = Assert.Single(probe.After);
        Assert.Equal(InvocationGroupKind.Single, after.Group.Kind);
        Assert.Equal(0, after.Group.Position);
        Assert.Empty(after.Completed);
        Assert.Equal(probe.Admission[0].Identity, after.Identity);
        Assert.Equal(outcomes[0].Identity, after.Identity);
        Assert.Equal(probe.Admission[0].Identity.GroupId, after.Group.GroupId);
    }

    [Fact]
    public async Task AfterContext_ModelBatch_SeesOnlyEarlierCompletedSiblings_WithAuthorizedValues()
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
            Assert.Equal(index, after.Completed.Count);
            Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }.Take(index), after.Completed.Select(c => c.FunctionName));
            Assert.Equal(probe.Admission[index].Identity.GroupId, after.Group.GroupId);
        }

        // Alpha's hook changed only Alpha; later calls see Alpha's final (redacted) value and Beta untouched.
        Assert.Equal("[redacted]", probe.After[1].Completed[0].Payload.Text);
        Assert.Equal("Beta result", probe.After[2].Completed[1].Payload.Text);
        Assert.Equal("Beta result", outcomes[1].Result);
        Assert.Equal("[redacted]", outcomes[0].Result);
        Assert.All(probe.After[2].Completed, c => Assert.Equal(FunctionInvocationDisposition.Success, c.Outcome.Disposition));
    }

    [Fact]
    public async Task AfterContext_DeniedSibling_AppearsWithItsTypedNotRunOutcome()
    {
        var probe = new CompletionProbe { DenyBeta = true };
        var outcomes = await RunGroupAsync(probe, ["Alpha", "Beta", "Gamma"]);

        Assert.Equal(FunctionInvocationDisposition.Denied, outcomes[1].Outcome.Disposition);
        // Beta never ran, so it has no AfterFunction; Gamma still sees it, with its denial.
        Assert.Equal(["Alpha", "Gamma"], probe.After.Select(a => a.FunctionName));
        var gamma = probe.After[1];
        Assert.Equal(2, gamma.Group.Position);
        Assert.Equal(["Alpha", "Beta"], gamma.Completed.Select(c => c.FunctionName));
        Assert.Equal(FunctionInvocationDisposition.Denied, gamma.Completed[1].Outcome.Disposition);
        Assert.Equal("test_denied", gamma.Completed[1].Outcome.ReasonCode);
        Assert.Equal(FunctionBodySettlement.NotStarted, gamma.Completed[1].Settlement);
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
                ToolOutputs = new ToolOutputConfig { MaxInlineResultBytes = 64 * 1024 }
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

    // ── Notices ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Notices_ReachTheModelAfterEachResult_AndAreCarriedSeparately()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCalls(("Alpha", "call-a", null), ("Beta", "call-b", null));
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new NoticeMiddleware()], tools: [Tool("Alpha", () => "alpha result"), Tool("Beta", () => "beta result")]);
        var result = await agent.RunAsync("go");

        // Provider responses stay individual per call; the notice section follows each result in its own call.
        var results = client.CapturedRequests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        Assert.Equal(["call-a", "call-b"], results.Select(r => r.CallId));
        var alpha = Assert.IsType<string>(results[0].Result);
        Assert.StartsWith("alpha result\n\n[Notices]\n- [first] alpha first\n- [second] alpha second", alpha);
        Assert.Equal("beta result\n\n[Notices]\n- [first] beta first\n- [second] beta second", results[1].Result);

        // Events and payload carry the result untouched and the notices in a separate field, in group order.
        var events = result.Events.OfType<ToolCallResultEvent>().ToList();
        Assert.Equal("alpha result", events[0].Result.Text);
        Assert.Equal(["alpha first", "alpha second"], events[0].Result.Notices!.Select(n => n.Text));
        Assert.Equal(["beta first", "beta second"], events[1].Result.Notices!.Select(n => n.Text));
        Assert.All(events[0].Result.Notices!, n => Assert.Equal("call-a", n.Invocation.ProviderCallId));
        Assert.All(events[1].Result.Notices!, n => Assert.Equal("call-b", n.Invocation.ProviderCallId));
    }

    [Fact]
    public async Task Notices_ReachTheModel_EvenWhenThereIsNoResultToShow()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Silent", "call-1");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new NoticeMiddleware()], tools: [Tool("Silent", () => null)]);
        var result = await agent.RunAsync("go");

        var modelResult = client.CapturedRequests[1].SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result;
        Assert.Contains("[Notices]", Assert.IsType<string>(modelResult));
        Assert.Contains("[first] silent first", (string)modelResult!);
        Assert.Equal(2, Assert.Single(result.Events.OfType<ToolCallResultEvent>()).Result.Notices!.Count);
    }

    [Fact]
    public async Task Notices_OnAStructuredResult_AreAppendedAsALabelledTextContent()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Json", "call-1");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new NoticeMiddleware()],
            tools: [Tool("Json", () => JsonSerializer.SerializeToElement(new Dictionary<string, int> { ["n"] = 1 }))]);
        await agent.RunAsync("go");

        var modelResult = client.CapturedRequests[1].SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Single().Result;
        var contents = Assert.IsAssignableFrom<IReadOnlyList<AIContent>>(modelResult);
        Assert.Equal("{\"n\":1}", Assert.IsType<TextContent>(contents[0]).Text);
        Assert.StartsWith("[Notices]", Assert.IsType<TextContent>(contents[1]).Text);
    }

    [Fact]
    public void NoticeBudget_PerInvocationCount_IsBoundedWithATruncationMarker()
    {
        var identity = Identity("a");
        var collector = new InvocationNoticeCollector(identity, new GroupNoticeBudget());
        for (var i = 0; i < 12; i++) collector.Add($"n{i}", "c");

        var notices = collector.Notices;
        Assert.Equal(InvocationNoticeLimits.MaxCountPerInvocation + 1, notices.Count);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => $"n{i}"), notices.Take(8).Select(n => n.Text));
        var marker = notices[^1];
        Assert.Equal(InvocationNoticeLimits.TruncationMarkerCode, marker.Code);
        Assert.True(marker.Truncated);
    }

    [Fact]
    public void NoticeBudget_PerInvocationBytes_CutsTextAndMarks()
    {
        var collector = new InvocationNoticeCollector(Identity("a"), new GroupNoticeBudget());
        collector.Add(new string('x', 3000), "big");
        collector.Add(new string('y', 3000), "big");
        collector.Add("later", "late");

        var notices = collector.Notices;
        Assert.Equal(new string('x', 3000), notices[0].Text);
        Assert.False(notices[0].Truncated);
        Assert.True(notices[1].Truncated);
        Assert.EndsWith(InvocationNoticeLimits.TruncationSuffix, notices[1].Text);
        var total = notices.Take(2).Sum(n => System.Text.Encoding.UTF8.GetByteCount(n.Text));
        Assert.True(total <= InvocationNoticeLimits.MaxBytesPerInvocation);
        Assert.Equal(InvocationNoticeLimits.TruncationMarkerCode, notices[^1].Code);
        Assert.Equal(3, notices.Count);
        Assert.DoesNotContain(notices, n => n.Code == "late");
    }

    [Fact]
    public void NoticeBudget_PerGroup_IsSharedAcrossInvocationsInGroupOrder()
    {
        var group = new GroupNoticeBudget();
        var accepted = 0;
        for (var call = 0; call < 6; call++)
        {
            var collector = new InvocationNoticeCollector(Identity($"call-{call}"), group);
            for (var i = 0; i < 8; i++) collector.Add($"c{call}n{i}", null);
            accepted += collector.Notices.Count(n => n.Code != InvocationNoticeLimits.TruncationMarkerCode);
            if (call >= 4) Assert.Equal([InvocationNoticeLimits.TruncationMarkerCode],
                collector.Notices.Select(n => n.Code));
        }
        Assert.Equal(InvocationNoticeLimits.MaxCountPerGroup, accepted);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private static InvocationIdentity Identity(string callId) => new("inv-" + callId, "exec", null, callId, "group", 0);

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
        InvocationGroupView Group,
        IReadOnlyList<CompletedInvocation> Completed);

    private sealed class CompletionProbe : IAgentMiddleware
    {
        public List<InvocationGroupCall> Admission { get; } = [];
        public List<AfterSnapshot> After { get; } = [];
        public bool RedactAlpha { get; init; }
        public bool DenyBeta { get; init; }

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            lock (Admission) Admission.Add(context.Group.Current);
            if (DenyBeta && context.Group.Current.FunctionName == "Beta")
                context.Block(FunctionInvocationOutcome.Denied("test_denied"), "Denied by test policy.");
            return Task.CompletedTask;
        }

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            After.Add(new AfterSnapshot(
                context.Function!.Name, context.InvocationIdentity, context.Group, context.CompletedInvocations));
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

    private sealed class NoticeMiddleware : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            var name = context.Function!.Name.ToLowerInvariant();
            context.AddNotice($"{name} first", "first");
            context.AddNotice($"{name} second", "second");
            return Task.CompletedTask;
        }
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
