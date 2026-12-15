using FluentAssertions;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>038 'Not re-running' and 'Failure': skip rules, one Skipped event, and back-off after summarizer failures.</summary>
public sealed class CompactionSkipAndBackoffTests
{
    private static ChatMessage Text(ChatRole role, string id, int tokens, string turn) =>
        new(role, new string('x', tokens * ChatRequestTokenEstimator.BytesPerToken))
        {
            MessageId = id,
            AdditionalProperties = new() { ["hpd.messageTurnId"] = turn }
        };

    private static Thread Conversation(int pairs, int tokensPerMessage = 500)
    {
        var thread = new Thread("s", "t");
        for (var i = 0; i < pairs; i++)
        {
            thread.Messages.Add(Text(ChatRole.User, $"u{i}", tokensPerMessage, $"turn-{i}"));
            thread.Messages.Add(Text(ChatRole.Assistant, $"a{i}", tokensPerMessage, $"turn-{i}"));
        }
        return thread;
    }

    private static CompactionSpecification Spec(CompactionStrategy strategy, CompactionPreservation? preservation = null) => new()
    {
        Point = new CompactAtCurrentHead(),
        Preservation = preservation ?? new PreserveNoPreviousHistory(),
        Strategy = strategy
    };

    private static async Task<ThreadCompactionExecutionResult> AutomaticAsync(
        ThreadCompactionEngine engine, Thread thread, CompactionSpecification spec, List<AgentEvent> sink,
        IChatClient? client = null, long? target = null, long? usable = null)
    {
        var context = new ThreadCompactionContext(thread, thread.Messages, null, client)
        {
            LifecycleSink = sink,
            Automatic = new CompactionAutomaticPlan { TargetTokens = target, UsableBudgetTokens = usable }
        };
        return await engine.ExecuteAsync(context, spec, "agent", 0, CompactionOrigin.Automatic, CompactionContinuation.Continue);
    }

    [Fact]
    public async Task NothingSelectable_SkipsWithAReason_AndWritesOneEventAcrossIterations()
    {
        var thread = Conversation(2);
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();

        for (var i = 0; i < 3; i++)
        {
            var result = await AutomaticAsync(engine, thread, Spec(new RemovalCompaction(), new PreservePreviousTurns(5)), events);
            result.TerminalEvent.Status.Should().Be(CompactionStatus.Skipped);
            result.TerminalEvent.Reason.Should().NotBeNullOrWhiteSpace();
        }

        events.OfType<CompactionEvent>().Should().ContainSingle().Which.Status.Should().Be(CompactionStatus.Skipped);
    }

    [Fact]
    public async Task ProtectedTailAloneExceedingTheBudget_SkipsWithoutCallingTheSummarizer()
    {
        var thread = Conversation(3);
        var client = new ScriptedClient("handoff");
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();

        // Each turn is ~1,000 tokens; the last turn alone is above a 500-token budget.
        var result = await AutomaticAsync(engine, thread,
            Spec(new SummarizingCompaction(), new PreservePreviousTurns(1)), events, client, target: 250, usable: 500);

        result.TerminalEvent.Status.Should().Be(CompactionStatus.Skipped);
        result.TerminalEvent.Reason.Should().Contain("protected tail").And.Contain("budget");
        client.Calls.Should().Be(0);
        thread.Messages.Should().HaveCount(6);
    }

    [Fact]
    public async Task UnchangedEligibleSet_AfterACompaction_IsNotSummarizedAgain()
    {
        // The carried user copies keep the eligible set from being a lone summary, so only the signature stops a re-run.
        var thread = Conversation(6);
        var client = new ScriptedClient("handoff");
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();
        var spec = Spec(new SummarizingCompaction(), new PreservePreviousUserMessages(new PreviousItemCountLimit(2)));

        var first = await AutomaticAsync(engine, thread, spec, events, client);
        first.TerminalEvent.Status.Should().Be(CompactionStatus.Completed);

        for (var i = 0; i < 3; i++)
        {
            var again = await AutomaticAsync(engine, thread, spec, events, client);
            again.TerminalEvent.Status.Should().Be(CompactionStatus.Skipped);
            again.TerminalEvent.Reason.Should().Contain("unchanged");
        }

        client.Calls.Should().Be(1, "the summarizer ran once");
        events.OfType<CompactionEvent>().Count(static e => e.Status == CompactionStatus.Skipped)
            .Should().Be(1, "one Skipped event, not one per iteration");
    }

    [Fact]
    public async Task ANewEligibleGroup_AfterACompaction_AllowsTheNextCompaction()
    {
        var thread = Conversation(6);
        var client = new ScriptedClient("handoff");
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();
        var spec = Spec(new SummarizingCompaction(), new PreservePreviousUserMessages(new PreviousItemCountLimit(2)));
        await AutomaticAsync(engine, thread, spec, events, client);

        thread.Messages.Add(Text(ChatRole.User, "new", 500, "turn-new"));
        var next = await AutomaticAsync(engine, thread, spec, events, client);

        next.TerminalEvent.Status.Should().Be(CompactionStatus.Completed);
        client.Calls.Should().Be(2);
    }

    [Fact]
    public async Task ConsecutiveAutomaticFailures_FlagTheThirdFailedEventRepeated()
    {
        var thread = Conversation(4);
        var client = new ScriptedClient(null) { Throw = new InvalidOperationException("summarizer down") };
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();

        for (var i = 0; i < 4; i++)
        {
            var act = () => AutomaticAsync(engine, thread, Spec(new SummarizingCompaction()), events, client);
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        events.OfType<CompactionEvent>().Where(static e => e.Status == CompactionStatus.Failed)
            .Select(static e => e.Repeated).Should().Equal(false, false, true, true);
    }

    [Fact]
    public async Task ASuccess_ResetsTheFailureCount()
    {
        var thread = Conversation(4);
        var client = new ScriptedClient("handoff") { Throw = new InvalidOperationException("down") };
        var engine = new ThreadCompactionEngine();
        var events = new List<AgentEvent>();
        for (var i = 0; i < 2; i++)
            await ((Func<Task>)(() => AutomaticAsync(engine, thread, Spec(new SummarizingCompaction()), events, client)))
                .Should().ThrowAsync<InvalidOperationException>();
        client.Throw = null;
        await AutomaticAsync(engine, thread, Spec(new SummarizingCompaction()), events, client);

        thread.Messages.Add(Text(ChatRole.User, "more", 100, "turn-more"));
        client.Throw = new InvalidOperationException("down again");
        await ((Func<Task>)(() => AutomaticAsync(engine, thread, Spec(new SummarizingCompaction()), events, client)))
            .Should().ThrowAsync<InvalidOperationException>();

        events.OfType<CompactionEvent>().Where(static e => e.Status == CompactionStatus.Failed)
            .Select(static e => e.Repeated).Should().Equal(false, false, false);
    }

    // Middleware back-off: a failing summarizer is not called every iteration.
    [Fact]
    public async Task FailureUnderContinue_BacksOffUntilTheRequestHasGrownByTriggerMinusTarget()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine { Throw = new InvalidOperationException("down") };
        var messages = new List<ChatMessage> { Text(ChatRole.User, "m0", 1_250, "t0") };
        var (middleware, context, _) = CompactionMiddlewareTests.Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new InputTokenCompactionTrigger(1_000),
            Compaction = CompactionMiddlewareTests.Removal()
        }, messages);

        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1, "the request has not grown since the failure");

        // Default target is half the trigger, so the request must grow by 500 tokens.
        messages.Add(Text(ChatRole.Assistant, "m1", 300, "t0"));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1);

        messages.Add(Text(ChatRole.User, "m2", 300, "t1"));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(2);
    }

    [Fact]
    public async Task FailureUnderContinue_WithATurnCountTrigger_WaitsForAnotherTurn()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine { Throw = new InvalidOperationException("down") };
        var messages = new List<ChatMessage> { Text(ChatRole.User, "m0", 10, "t0") };
        var (middleware, context, _) = CompactionMiddlewareTests.Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new TurnCountCompactionTrigger(1),
            Compaction = CompactionMiddlewareTests.Removal()
        }, messages);

        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1);

        messages.Add(Text(ChatRole.User, "m1", 10, "t1"));
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(2);
    }

    private sealed class ScriptedClient(string? reply) : IChatClient
    {
        public int Calls { get; private set; }
        public Exception? Throw { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Throw is not null)
                throw Throw;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { FinishReason = ChatFinishReason.Stop });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
