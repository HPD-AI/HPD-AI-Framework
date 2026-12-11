using HPD.Agent.TUI.Threads;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/thread-event-log.test.ts.</summary>
public sealed class ThreadEventLogTests
{
    [Fact]
    public void Events_AreKeptInOrder_WithACountPerType()
    {
        var log = new ThreadEventLogExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [log] })
            .Project(TurnStarted("t").Seq(1), Delta("m", "a"), Delta("m", "b"));

        var state = projection.GetExtensionState(log);
        Assert.Equal([nameof(MessageTurnStartedEvent), nameof(TextDeltaEvent), nameof(TextDeltaEvent)], state.Entries.Select(entry => entry.Type));
        Assert.Equal(2, state.Counts[nameof(TextDeltaEvent)]);
        Assert.Equal(3, state.Total);
    }

    [Fact]
    public void ReplayedJournalEvent_IsNotCountedTwice()
    {
        var log = new ThreadEventLogExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [log] });
        var started = TurnStarted("t").Seq(4);

        projection.Apply(started);
        projection.Apply(started, new ThreadEventContext { Phase = ThreadEventPhase.Replay });

        Assert.Equal(1, projection.GetExtensionState(log).Total);
    }

    [Fact]
    public void OnlyTheNewestEntriesAreKept_ButAllAreCounted()
    {
        var log = new ThreadEventLogExtension(limit: 2);
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [log] })
            .Project(Delta("m", "a"), Delta("m", "b"), Delta("m", "c"));

        var state = projection.GetExtensionState(log);
        Assert.Equal([1L, 2L], state.Entries.Select(entry => (long)entry.Index));
        Assert.Equal(3, state.Counts[nameof(TextDeltaEvent)]);
    }
}
