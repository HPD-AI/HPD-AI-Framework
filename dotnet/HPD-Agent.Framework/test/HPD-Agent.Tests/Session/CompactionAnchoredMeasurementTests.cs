using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>059: the trigger, the target and the compaction event use the anchored measurement.</summary>
public sealed class CompactionAnchoredMeasurementTests
{
    private const string Model = "anchored-model";

    private static ChatMessage Msg(string id, ChatRole role, int tokens) =>
        new(role, new string('x', tokens * ChatRequestTokenEstimator.BytesPerToken)) { MessageId = id };

    private static AgentTurnFinishedEvent AnchorOf(
        IReadOnlyList<ChatMessage> sent, long input, string provider = "test", string model = Model) =>
        new("turn", 0, "attempt", "op", 1, ProviderClientFamily.Chat, ProviderOperationOutcome.Succeeded,
            new UsageDetails { InputTokenCount = input, OutputTokenCount = 10 },
            provider, model, "resp", ProviderAttemptKind.Initial,
            ContextAnchor.Create(sent, "", [], provider, model))
        { ThreadSequenceNumber = 1 };

    private static (CompactionMiddleware Middleware, BeforeIterationContext Context, CompactionMiddlewareTests.ScriptedEngine Engine, List<ChatMessage> Messages)
        Create(AutomaticCompactionPolicy policy, List<ChatMessage> messages, AgentTurnFinishedEvent? anchor, string model = Model)
    {
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(messages);
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "base", "adapter", "usage");
        var clients = AgentClientSet.ForChat(new CompactionModelBudgetTests.StubChatClient(), null, identity);
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(messages, "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default, clientSet: clients);
        if (anchor is not null)
            agentContext.ObserveAnchorCandidate(anchor);
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var middleware = new CompactionMiddleware { Config = new CompactionSettings { Automatic = policy }, Engine = engine };
        var context = agentContext.AsBeforeIteration(0, messages, new ChatOptions { ModelId = model }, new AgentRunConfig());
        return (middleware, context, engine, messages);
    }

    private static AutomaticCompactionPolicy TokenTrigger(long tokens) => new()
    {
        Trigger = new InputTokenCompactionTrigger(tokens),
        Compaction = CompactionMiddlewareTests.Removal()
    };

    [Fact]
    public async Task AnchorReportingMoreThanTheEstimate_FiresTheTriggerEarlier()
    {
        // ~200 estimated tokens, but the provider reported 90,000 for this very request.
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 100), Msg("m2", ChatRole.Assistant, 100) };
        var (middleware, context, engine, _) = Create(TokenTrigger(50_000), history, AnchorOf(history, 90_000));

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(1);
    }

    [Fact]
    public async Task ToolsAreMeasuredAsTheyAreSent_NotAsTheyAreDeclared()
    {
        // The nested schema is far larger than its compact text: counting it again on top of the reported usage would fire the trigger.
        using var schema = System.Text.Json.JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"q\":{\"type\":\"object\",\"properties\":{" +
            string.Join(",", Enumerable.Range(0, 200).Select(static i => $"\"f{i}\":{{\"type\":\"string\",\"description\":\"{new string('d', 200)}\"}}")) + "}}}}");
        var options = new ChatOptions { ModelId = Model, Tools = [AIFunctionFactory.CreateDeclaration("big", "Big.", schema.RootElement.Clone())] };
        var run = new AgentRunConfig { ToolInputs = new ToolInputSettings { Default = InputSchemaMode.Compact } };
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 100) };
        var sent = new ModelFacingTools().Apply(options, null, run).Tools!;
        Assert.NotSame(options.Tools[0], sent[0]);
        var anchor = AnchorOf(history, 1_000) with { Anchor = ContextAnchor.Create(history, "", [.. sent], "test", Model) };
        var (middleware, prepared, engine, _) = Create(TokenTrigger(1_000), history, anchor);

        await middleware.BeforeIterationAsync(prepared.Base.AsBeforeIteration(0, history, options, run), default);

        engine.LastContext!.Automatic!.Measure!(history).Tokens.Should().BeInRange(1_000, 1_020);
    }

    [Fact]
    public async Task WithoutAnAnchor_TheSameHistoryDoesNotFire()
    {
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 100), Msg("m2", ChatRole.Assistant, 100) };
        var (middleware, context, engine, _) = Create(TokenTrigger(50_000), history, anchor: null);

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(0);
    }

    [Fact]
    public async Task AnchorReportingLessThanTheEstimate_FiresTheTriggerLater()
    {
        // ~100,000 estimated tokens; the provider reported 10,000 (the estimator over-counts this content).
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 100_000) };
        var anchored = Create(TokenTrigger(50_000), history, AnchorOf(history, 10_000));
        var estimated = Create(TokenTrigger(50_000), history, anchor: null);

        await anchored.Middleware.BeforeIterationAsync(anchored.Context, default);
        await estimated.Middleware.BeforeIterationAsync(estimated.Context, default);

        anchored.Engine.ExecuteCalls.Should().Be(0);
        estimated.Engine.ExecuteCalls.Should().Be(1);
    }

    [Fact]
    public async Task AnchorPlusATail_IsTheMeasurementAndReportsAnchoredConfidence()
    {
        var sent = new List<ChatMessage> { Msg("m1", ChatRole.User, 100) };
        var next = new List<ChatMessage>(sent) { Msg("m2", ChatRole.Assistant, 10), Msg("m3", ChatRole.User, 2_000) };
        var (middleware, context, engine, _) = Create(TokenTrigger(1_000), next, AnchorOf(sent, 60_000));

        await middleware.BeforeIterationAsync(context, default);

        var plan = engine.LastContext!.Automatic!;
        var measurement = plan.Measure!(next);
        measurement.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        measurement.Tokens.Should().BeInRange(62_000, 63_000, "60,000 reported plus the 2,000-token tail and the reply");
        plan.Model.Should().Be(Model);
    }

    [Fact]
    public async Task AnAnchorOfAnotherModel_IsIgnored_AndTheEstimateIsReported()
    {
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 2_000) };
        var (middleware, context, engine, _) = Create(
            TokenTrigger(1_000), history, AnchorOf(history, 90_000, model: "some-other-model"));

        await middleware.BeforeIterationAsync(context, default);

        var measurement = engine.LastContext!.Automatic!.Measure!(history);
        measurement.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        measurement.Tokens.Should().BeLessThan(5_000);
    }

    [Fact]
    public async Task AfterACompaction_TheOldAnchorNoLongerApplies()
    {
        var sent = new List<ChatMessage> { Msg("m1", ChatRole.User, 100), Msg("m2", ChatRole.Assistant, 100) };
        var (middleware, context, engine, _) = Create(TokenTrigger(1_000), sent, AnchorOf(sent, 90_000));
        await middleware.BeforeIterationAsync(context, default);

        var compacted = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.Assistant, "summary") { MessageId = "s1" },
            sent[1]
        };
        var after = engine.LastContext!.Automatic!.Measure!(compacted);

        after.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        after.Tokens.Should().BeLessThan(1_000);
    }

    // The engine reports the measurement before and after, with the model, budget and groups compacted.
    [Fact]
    public async Task CompletedEvent_ReportsMeasurementBeforeAndAfter_Model_Budget_AndGroups()
    {
        var thread = new Thread("s", "t");
        for (var i = 0; i < 6; i++)
            thread.Messages.Add(Msg($"m{i}", i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, 500));
        var sink = new List<AgentEvent>();
        var context = new ThreadCompactionContext(thread, thread.Messages, null, null)
        {
            LifecycleSink = sink,
            Automatic = new CompactionAutomaticPlan
            {
                TargetTokens = 1_500,
                UsableBudgetTokens = 10_000,
                Model = "m",
                Measure = messages => messages.Count == 6
                    ? new CompactionMeasurement(8_000, ContextUsageConfidence.Anchored)
                    : new CompactionMeasurement(messages.Count * 500, ContextUsageConfidence.Estimated)
            }
        };

        var result = await new ThreadCompactionEngine().ExecuteAsync(
            context, CompactionMiddlewareTests.Removal(), "agent", 0, CompactionOrigin.Automatic, CompactionContinuation.Continue);

        var completed = result.TerminalEvent;
        completed.Status.Should().Be(CompactionStatus.Completed);
        completed.MeasurementBefore.Should().Be(new CompactionMeasurement(8_000, ContextUsageConfidence.Anchored));
        // 8,000 measured; taking five 500-token groups leaves 5,500, one group fewer leaves 6,000... until <= 1,500.
        completed.GroupsCompacted.Should().BeGreaterThan(0);
        completed.MeasurementAfter!.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        completed.MeasurementAfter.Tokens.Should().Be(result.Compaction!.ResultingMessages.Count * 500);
        completed.Model.Should().Be("m");
        completed.UsableBudgetTokens.Should().Be(10_000);
        sink.OfType<CompactionEvent>().Select(static e => e.Status).Should().Equal(CompactionStatus.Started, CompactionStatus.Completed);
        sink.OfType<CompactionEvent>().First().MeasurementBefore!.Confidence.Should().Be(ContextUsageConfidence.Anchored);
    }

    [Fact]
    public async Task ExplicitCompaction_ReportsEstimatedMeasurements()
    {
        var thread = new Thread("s", "t");
        thread.Messages.Add(Msg("m0", ChatRole.User, 500));
        thread.Messages.Add(Msg("m1", ChatRole.Assistant, 500));
        var context = new ThreadCompactionContext(thread, thread.Messages, null, null);

        var result = await new ThreadCompactionEngine().ExecuteAsync(
            context, CompactionMiddlewareTests.Removal(), "agent", 0, CompactionOrigin.Explicit, CompactionContinuation.Continue);

        result.TerminalEvent.MeasurementBefore!.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        result.TerminalEvent.MeasurementBefore.Tokens.Should().BeGreaterThan(900);
        result.TerminalEvent.MeasurementAfter!.Tokens.Should().BeLessThan(result.TerminalEvent.MeasurementBefore.Tokens);
        result.TerminalEvent.Model.Should().BeNull();
    }

    private sealed class CountingClient(IChatRequestTokenCounter counter) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatRequestTokenCounter) ? counter : null;
        public void Dispose() { }
    }

    private sealed class FixedCounter(long tokens) : IChatRequestTokenCounter
    {
        public string CounterId => "fixed/v1";
        public ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<RequestTokenCount?>(new RequestTokenCount(tokens));
    }

    [Fact]
    public async Task EngineMeasuresThroughTheAsyncMeasure_WhenThePlanHasOne()
    {
        var thread = new Thread("s", "t");
        thread.Messages.Add(Msg("m0", ChatRole.User, 500));
        thread.Messages.Add(Msg("m1", ChatRole.Assistant, 500));
        var context = new ThreadCompactionContext(thread, thread.Messages, null, null)
        {
            Automatic = new CompactionAutomaticPlan
            {
                Measure = _ => new CompactionMeasurement(1, ContextUsageConfidence.Estimated),
                MeasureAsync = (messages, _) => ValueTask.FromResult(new CompactionMeasurement(777, ContextUsageConfidence.Counted))
            }
        };

        var result = await new ThreadCompactionEngine().ExecuteAsync(
            context, CompactionMiddlewareTests.Removal(), "agent", 0, CompactionOrigin.Automatic, CompactionContinuation.Continue);

        result.TerminalEvent.MeasurementBefore.Should().Be(new CompactionMeasurement(777, ContextUsageConfidence.Counted));
    }

    [Fact]
    public async Task ChatClientCounter_DrivesTheTriggerAndReportsCountedConfidence()
    {
        // The estimator sees ~200 tokens; the client's exact counter says 90,000.
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 100), Msg("m2", ChatRole.Assistant, 100) };
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(history);
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "base", "adapter", "usage");
        var client = new CountingClient(new FixedCounter(90_000));
        var clients = AgentClientSet.ForChat(client, null, identity);
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(history, "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default, clientSet: clients,
            effectiveChatClient: AgentChatClientHandle.Borrowed(client, AgentChatClientSource.BuilderDefault, null, identity));
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var middleware = new CompactionMiddleware
        {
            Config = new CompactionSettings { Automatic = TokenTrigger(50_000) },
            Engine = engine
        };
        var context = agentContext.AsBeforeIteration(0, history, new ChatOptions { ModelId = Model }, new AgentRunConfig());

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(1);
        var measured = await engine.LastContext!.Automatic!.MeasureAsync!(history, default);
        measured.Should().Be(new CompactionMeasurement(90_000, ContextUsageConfidence.Counted));
    }

    /// <summary>100 tokens per message, ignoring instructions and tools: easy to tell from the estimator.</summary>
    private sealed class PerMessageCounter : IChatRequestTokenCounter
    {
        public string CounterId => "per-message/v1";
        public ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<RequestTokenCount?>(new RequestTokenCount(request.Messages.Count * 100L));
    }

    private static (CompactionMiddleware Middleware, BeforeIterationContext Context, CompactionMiddlewareTests.ScriptedEngine Engine, AgentContext Agent)
        CreateCounted(AutomaticCompactionPolicy policy, List<ChatMessage> messages, IChatRequestTokenCounter? counter,
            AgentTurnFinishedEvent? anchor = null, Exception? failure = null)
    {
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(messages);
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "base", "adapter", "usage");
        IChatClient client = counter is null ? new CompactionModelBudgetTests.StubChatClient() : new CountingClient(counter);
        var clients = AgentClientSet.ForChat(client, null, identity);
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(messages, "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default, clientSet: clients,
            effectiveChatClient: AgentChatClientHandle.Borrowed(client, AgentChatClientSource.BuilderDefault, null, identity));
        if (anchor is not null)
            agentContext.ObserveAnchorCandidate(anchor);
        var engine = new CompactionMiddlewareTests.ScriptedEngine { Throw = failure };
        var middleware = new CompactionMiddleware { Config = new CompactionSettings { Automatic = policy }, Engine = engine };
        var context = agentContext.AsBeforeIteration(0, messages, new ChatOptions { ModelId = Model }, new AgentRunConfig());
        return (middleware, context, engine, agentContext);
    }

    private static ModelDescriptor ModelOf() => new() { Key = new ModelKey("test", "default", Model) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextUsageEndpoint_AndCompactionTrigger_ReportTheSameNumber_WhenACounterExists(bool anchored)
    {
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 5), Msg("m2", ChatRole.Assistant, 5), Msg("m3", ChatRole.User, 5) };
        var anchor = anchored ? AnchorOf(history.Take(1).ToList(), 7_000) : null;
        var counter = new PerMessageCounter();
        var (middleware, context, engine, _) = CreateCounted(TokenTrigger(50), history, counter, anchor);

        await middleware.BeforeIterationAsync(context, default);
        var trigger = await engine.LastContext!.Automatic!.MeasureAsync!(history, default);

        var thread = new Thread("s", "t");
        thread.Messages.AddRange(history);
        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            thread, new AgentRunConfig(), ModelOf(), null, anchor, counter);

        usage.EffectiveInputTokens.Should().Be(trigger.Tokens);
        usage.Confidence.Should().Be(trigger.Confidence);
        usage.Confidence.Should().Be(anchored ? ContextUsageConfidence.Anchored : ContextUsageConfidence.Counted);
        usage.EffectiveInputTokens.Should().Be(anchored ? 7_000 + 200 : 300);
        usage.Source.Should().StartWith(anchored ? "anchored-provider-usage" : "counted-request-tokens");
    }

    [Fact]
    public async Task ContextUsageEndpoint_WithoutACounter_KeepsTheEstimatorAndAnchor()
    {
        var history = new List<ChatMessage> { Msg("m1", ChatRole.User, 5), Msg("m2", ChatRole.Assistant, 5) };
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(history);

        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            thread, new AgentRunConfig(), ModelOf(), null, null, counter: null);

        usage.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        usage.EffectiveInputTokens.Should().Be(usage.EstimatedInputTokens);
        usage.Source.Should().StartWith("rough-message-estimate");
    }

    [Fact]
    public async Task FailureBackoff_ComparesCountedSizesWithCountedSizes()
    {
        // The estimator sees a few tokens per message; the counter says 100. Back-off must use the counter's units:
        // trigger 1,000, default target 500, so a retry needs 500 more counted tokens (5 messages).
        var messages = Enumerable.Range(0, 11).Select(i => Msg($"m{i}", ChatRole.User, 1)).ToList();
        var (middleware, context, engine, _) = CreateCounted(
            TokenTrigger(1_000), messages, new PerMessageCounter(), failure: new InvalidOperationException("down"));

        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1, "the request has not grown since the failure");

        for (var i = 0; i < 4; i++)
            messages.Add(Msg($"n{i}", ChatRole.User, 1));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1, "400 counted tokens is below the 500 gap");

        messages.Add(Msg("n4", ChatRole.User, 1));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(2, "500 counted tokens reaches the gap");
    }

    [Fact]
    public async Task FailureBackoff_WhenAnAnchorAppearsAfterTheFailure_DoesNotMixAnchoredAndEstimatedSizes()
    {
        // Failed on an estimated 1,250 tokens; the provider later reports 5,000 for the same request. Comparing 5,000
        // with 1,250 + gap would retry at once although the request has not grown.
        var messages = new List<ChatMessage> { Msg("m0", ChatRole.User, 1_250) };
        var (middleware, context, engine, agent) = CreateCounted(
            TokenTrigger(1_000), messages, counter: null, failure: new InvalidOperationException("down"));

        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1);

        agent.ObserveAnchorCandidate(AnchorOf(messages.ToList(), 5_000));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1, "no growth on one basis, whatever the anchor says");

        messages.Add(Msg("m1", ChatRole.Assistant, 600));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(2, "600 more tokens exceeds the 500 gap on the same basis");
    }
}
