using FluentAssertions;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

public sealed class CompactionMiddlewareTests
{
    // 038 defect 8: a summarizer failure must not abort the user's run under the default policy.
    [Fact]
    public async Task AutomaticFailure_UnderDefaultPolicy_LeavesHistoryAndContinues()
    {
        var engine = new ScriptedEngine { Throw = new InvalidOperationException("summarizer down") };
        var (middleware, context, messages) = Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new TurnCountCompactionTrigger(1),
            Compaction = Removal()
        });
        var original = messages.ToArray();

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(1);
        messages.Should().Equal(original);
        context.Base.State.IsTerminated.Should().BeFalse();
    }

    [Fact]
    public async Task AutomaticFailure_UnderFailPolicy_Propagates()
    {
        var engine = new ScriptedEngine { Throw = new InvalidOperationException("summarizer down") };
        var (middleware, context, _) = Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new TurnCountCompactionTrigger(1),
            Compaction = Removal(),
            OnFailure = CompactionFailurePolicy.Fail
        });

        var act = () => middleware.BeforeIterationAsync(context, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("summarizer down");
    }

    [Fact]
    public async Task AutomaticCancellation_PropagatesEvenUnderContinue()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var engine = new ScriptedEngine { Throw = new OperationCanceledException(cts.Token) };
        var (middleware, context, _) = Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new TurnCountCompactionTrigger(1),
            Compaction = Removal()
        });

        var act = () => middleware.BeforeIterationAsync(context, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // A turn is a user-delimited unit of real input; injected and carried copies are not turns.
    [Fact]
    public async Task TurnCount_IgnoresInjectedAndCarriedUserMessages()
    {
        var engine = new ScriptedEngine();
        var injected = new ChatMessage(ChatRole.User, "context") { MessageId = "ctx" }
            .WithPolicy(AgentMessageSource.RuntimeContext, AgentMessageVisibility.Hidden, AgentMessagePersistence.ModelContextOnly);
        var carried = new ChatMessage(ChatRole.User, "carried")
        {
            MessageId = "carried",
            AdditionalProperties = new() { [ThreadCompactionEngine.CarriedUserMessageKey] = true }
        };
        var messages = new List<ChatMessage>
        {
            carried, injected, new ChatMessage(ChatRole.User, "real") { MessageId = "real" }
        };
        var (middleware, context, _) = Create(engine, new AutomaticCompactionPolicy
        {
            Trigger = new TurnCountCompactionTrigger(2),
            Compaction = Removal()
        }, messages);

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(0);
    }

    // 038 defect 12: fork compaction must write Started and Completed into the target's historical events.
    [Fact]
    public async Task ForkCompaction_WritesLifecycleEventsAfterTheCheckpoint()
    {
        var source = new Thread("s", "src");
        var target = new Thread("s", "fork");
        for (var i = 0; i < 4; i++)
            target.Messages.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"m{i}") { MessageId = $"m{i}" });
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe([], "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, target, default);
        var context = agentContext.AsBeforeThreadForkCommit(source, target, 3, "m3",
            new ThreadForkOptions { Compaction = new ApplyThreadForkCompaction(Removal()) });
        var middleware = new CompactionMiddleware { Config = new CompactionSettings() };

        await middleware.BeforeThreadForkCommitAsync(context, default);

        var events = context.HistoricalEvents!.ToList();
        var checkpoint = events.FindIndex(static e => e is ThreadHistoryCompactionCheckpointEvent);
        checkpoint.Should().BeGreaterThanOrEqualTo(0);
        events.OfType<CompactionEvent>().Select(static e => (e.Status, e.Origin)).Should().Equal(
            (CompactionStatus.Started, CompactionOrigin.Fork),
            (CompactionStatus.Completed, CompactionOrigin.Fork));
        events.FindIndex(static e => e is CompactionEvent).Should().BeGreaterThan(checkpoint);
    }

    internal static (CompactionMiddleware Middleware, BeforeIterationContext Context, List<ChatMessage> Messages) Create(
        IThreadCompactionEngine engine,
        AutomaticCompactionPolicy policy,
        List<ChatMessage>? messages = null)
    {
        messages ??= [new ChatMessage(ChatRole.User, "history") { MessageId = "m0" }];
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(messages);
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(messages, "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default);
        var middleware = new CompactionMiddleware
        {
            Config = new CompactionSettings { Automatic = policy },
            Engine = engine
        };
        return (middleware, agentContext.AsBeforeIteration(0, messages, new ChatOptions(), new AgentRunConfig()), messages);
    }

    internal static CompactionSpecification Removal() => new()
    {
        Point = new CompactAtCurrentHead(),
        Strategy = new RemovalCompaction()
    };

    internal sealed class ScriptedEngine : IThreadCompactionEngine
    {
        public Exception? Throw { get; init; }
        public int ExecuteCalls { get; private set; }
        public ThreadCompactionContext? LastContext { get; private set; }
        public CompactionOrigin? LastOrigin { get; private set; }
        public CompactionSpecification? LastSpecification { get; private set; }
        public CompactionContinuation? LastContinuation { get; private set; }

        public ValueTask<ThreadCompactionExecutionResult> ExecuteAsync(
            ThreadCompactionContext context, CompactionSpecification specification, string agentName,
            int iteration, CompactionOrigin origin, CompactionContinuation continuation,
            CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            LastContext = context;
            LastOrigin = origin;
            LastSpecification = specification;
            LastContinuation = continuation;
            if (Throw is not null)
                throw Throw;
            var evt = new CompactionEvent(agentName, iteration, CompactionStatus.Skipped,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            return ValueTask.FromResult(new ThreadCompactionExecutionResult(null, null, evt));
        }

        public ValueTask<PreparedThreadCompaction?> PrepareAsync(
            ThreadCompactionContext context, CompactionSpecification specification,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<ThreadCompactionCommitResult> CommitAsync(
            ThreadCompactionContext context, PreparedThreadCompaction compaction,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
