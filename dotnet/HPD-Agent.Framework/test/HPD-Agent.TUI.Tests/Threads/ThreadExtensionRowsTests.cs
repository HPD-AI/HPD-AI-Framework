using HPD.Agent.TUI.Threads;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Extensions' own rows (<see cref="ThreadEventContext.Items"/>) and tool call claims.</summary>
public sealed class ThreadExtensionRowsTests
{
    internal sealed record TestStartedEvent(string RunId, string? CallId = null) : AgentEvent;

    internal sealed record TestPassedEvent(string RunId) : AgentEvent;

    internal sealed record TestDroppedEvent(string RunId) : AgentEvent;

    internal sealed record TestRunRow(string RunId, int Passed);

    // Mutable state, changed in place and returned as is.
    internal sealed class TestRunState
    {
        public Dictionary<string, int> Passed { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>The extension the design reads like: claims RunTests calls and keeps one row per run.</summary>
    internal sealed class TestRuns(string key = "my.tests") : ThreadEventExtension<TestRunState>(key, () => new TestRunState())
    {
        public override bool Matches(AgentEvent e)
            => e is ToolCallStartEvent { Name: "RunTests" } or TestStartedEvent or TestPassedEvent or TestDroppedEvent;

        public override TestRunState Reduce(TestRunState state, AgentEvent e, ThreadEventContext context)
        {
            switch (e)
            {
                case ToolCallStartEvent start:
                    context.Claim(start.CallId);
                    break;
                case TestStartedEvent started:
                    if (started.CallId is { } callId)
                        context.Claim(callId);
                    state.Passed[started.RunId] = 0;
                    context.Items.Upsert("tests:" + started.RunId, new TestRunRow(started.RunId, 0));
                    break;
                case TestPassedEvent passed:
                    var count = state.Passed[passed.RunId] = state.Passed.GetValueOrDefault(passed.RunId) + 1;
                    context.Items.Upsert("tests:" + passed.RunId, new TestRunRow(passed.RunId, count));
                    break;
                case TestDroppedEvent dropped:
                    state.Passed.Remove(dropped.RunId);
                    context.Items.Remove("tests:" + dropped.RunId);
                    break;
            }
            return state;
        }
    }

    // Immutable state from one initial value still works.
    private sealed class Counter() : ThreadEventExtension<int>("counter", new())
    {
        public override int Reduce(int state, AgentEvent e, ThreadEventContext context) => state + 1;
    }

    private static ThreadProjection Projection(params ThreadEventExtension[] extensions)
        => new(new ThreadProjectionOptions { Extensions = extensions.Length == 0 ? [new TestRuns()] : extensions });

    private static ThreadExtensionRow RowOf(ThreadTimelineItem item) => Assert.IsType<ThreadExtensionItem>(item).Row;

    [Fact]
    public void Row_IsAddedWhereItsEventArrives()
    {
        var projection = Projection().Project(User("u1", "run the tests"), new TestStartedEvent("r1"), User("u2", "thanks"));

        Assert.Equal(["message:u1", "extension:8:my.tests:tests:r1", "message:u2"], projection.Ids());
        var row = RowOf(projection.Timeline[1]);
        Assert.Equal("tests:r1", row.Id);
        Assert.Equal("my.tests", row.ExtensionKey);
        Assert.Equal(new TestRunRow("r1", 0), row.Payload);
        Assert.Equal(0, row.Depth);
        Assert.Equal(ThreadTimelineItemKind.Extension, projection.Timeline[1].Kind);
    }

    [Fact]
    public void Row_JoinsTheRunningTurnsWork_AndOutsideATurnLandsOnTheTimeline()
    {
        var projection = Projection().Project(
            TurnStarted("t1"),
            ToolStart("c1", "ReadFile").In("t1"),
            new TestStartedEvent("r1"),
            TurnFinished("t1"),
            new TestStartedEvent("r2"));

        var work = Assert.Single(projection.WorkGroups);
        Assert.Equal([ThreadWorkPartKind.Tool, ThreadWorkPartKind.Extension], work.PartKinds());
        var part = Assert.IsType<ThreadExtensionPart>(work.Parts[1]);
        Assert.Equal("extension:8:my.tests:tests:r1", part.Id);
        Assert.Equal("t1", part.Row.TurnId);
        Assert.Equal(["timeline:turn:t1", "extension:8:my.tests:tests:r2"], projection.Ids());
    }

    [Fact]
    public void Upsert_UpdatesInPlace_KeepingItsPosition_AndReportsTheUpdate()
    {
        var projection = Projection().Project(new TestStartedEvent("r1"), User("u1", "meanwhile"));
        var row = RowOf(projection.Timeline[0]);
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Apply(new TestPassedEvent("r1"));

        Assert.Equal(["extension:8:my.tests:tests:r1", "message:u1"], projection.Ids());
        Assert.Same(row, RowOf(projection.Timeline[0]));
        Assert.Equal(new TestRunRow("r1", 1), row.Payload);
        Assert.Equal(1, row.Version);
        var change = Assert.Single(Assert.Single(changes).Changes);
        Assert.Equal(ThreadChangeKind.ItemUpdated, change.Kind);
        Assert.Equal("extension:8:my.tests:tests:r1", change.ItemId);
    }

    [Fact]
    public void Upsert_OfARowInWork_ReportsThePartUpdated()
    {
        var projection = Projection().Project(TurnStarted("t1"), new TestStartedEvent("r1"), ToolStart("c1", "ReadFile").In("t1"));
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Apply(new TestPassedEvent("r1"));

        var work = Assert.Single(projection.WorkGroups);
        Assert.Equal([ThreadWorkPartKind.Extension, ThreadWorkPartKind.Tool], work.PartKinds());
        Assert.Equal(new TestRunRow("r1", 1), Assert.IsType<ThreadExtensionPart>(work.Parts[0]).Row.Payload);
        var change = Assert.Single(Assert.Single(changes).Changes);
        Assert.Equal(ThreadChangeKind.PartUpdated, change.Kind);
        Assert.Equal("timeline:turn:t1", change.ItemId);
        Assert.Equal("extension:8:my.tests:tests:r1", change.PartId);
    }

    [Fact]
    public void Remove_TakesTheRowAway_FromTheTimelineAndFromWork()
    {
        var projection = Projection().Project(new TestStartedEvent("r1"), TurnStarted("t1"), new TestStartedEvent("r2"));
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Project(new TestDroppedEvent("r1"), new TestDroppedEvent("r2"), new TestDroppedEvent("missing"));

        Assert.Equal(["timeline:turn:t1"], projection.Ids());
        Assert.Empty(Assert.Single(projection.WorkGroups).Parts);
        Assert.Contains(changes.SelectMany(set => set.Changes),
            change => change is { Kind: ThreadChangeKind.ItemRemoved, ItemId: "extension:8:my.tests:tests:r1" });
        Assert.Contains(changes.SelectMany(set => set.Changes),
            change => change is { Kind: ThreadChangeKind.ItemUpdated, ItemId: "timeline:turn:t1" });
    }

    [Fact]
    public void Ids_AreScopedByExtension()
    {
        var projection = Projection(new TestRuns("a"), new TestRuns("b")).Project(new TestStartedEvent("r1"));

        Assert.Equal(["extension:1:a:tests:r1", "extension:1:b:tests:r1"], projection.Ids());
        Assert.Equal(["a", "b"], projection.Timeline.Select(item => RowOf(item).ExtensionKey));
    }

    [Fact]
    public void ChildThreadRows_GoToTheChildsProjection()
    {
        var child = new ThreadKey("s1", "child");
        var projection = Projection();
        projection.Thread = new ThreadKey("s1", "main");

        projection.Apply(new TestStartedEvent("r1"), new ThreadEventContext { Thread = child, Depth = 1 });

        Assert.Empty(projection.Timeline);
        var childProjection = Assert.Single(projection.Children);
        var row = RowOf(Assert.Single(childProjection.Timeline));
        Assert.Equal(child, row.Thread);
        Assert.Equal(1, row.Depth);
    }

    [Fact]
    public void ReplayedEvents_DoNotDuplicateRows_ResetClearsThem_AndRehydrateRebuildsThem()
    {
        var extension = new TestRuns();
        var projection = Projection(extension);
        AgentEvent[] events = [User("u1", "go"), new TestStartedEvent("r1"), new TestPassedEvent("r1")];
        projection.Project(events);
        var replay = new ThreadEventContext { Phase = ThreadEventPhase.Replay };
        foreach (var evt in events)
            projection.Apply(evt, replay);

        Assert.Equal(["message:u1", "extension:8:my.tests:tests:r1"], projection.Ids());

        projection.Reset();
        Assert.Empty(projection.Timeline);
        var fresh = projection.GetState(extension);
        Assert.Empty(fresh.Passed);

        projection.Rehydrate(Snapshot(events));
        Assert.Equal(["message:u1", "extension:8:my.tests:tests:r1"], projection.Ids());
        Assert.Equal(new TestRunRow("r1", 1), RowOf(projection.Timeline[1]).Payload);
        Assert.Equal(1, projection.GetState(extension).Passed["r1"]);
    }

    [Fact]
    public void Claim_MarksTheCall_WhichStaysInTheModel()
    {
        var projection = Projection().Project(TurnStarted("t1"), ToolStart("c1", "RunTests").In("t1"), ToolStart("c2", "ReadFile").In("t1"));

        var claimed = Assert.Single(projection.ActiveTools, tool => tool.CallId == "c1");
        Assert.Equal("my.tests", claimed.ClaimedBy);
        Assert.True(claimed.IsClaimed);
        Assert.False(Assert.Single(projection.ActiveTools, tool => tool.CallId == "c2").IsClaimed);
        Assert.Equal(2, projection.Activity.ActiveToolCount);
    }

    [Fact]
    public void ClaimBeforeTheCallStarts_AppliesWhenItAppears()
    {
        var projection = Projection().Project(TurnStarted("t1"), new TestStartedEvent("r1", CallId: "c9"), ToolStart("c9", "Bash").In("t1"));

        var tool = Assert.IsType<ThreadToolPart>(Assert.Single(projection.WorkGroups).Parts[1]).Tool;
        Assert.Equal("my.tests", tool.ClaimedBy);
    }

    [Fact]
    public void ClaimAfterTheCallStarted_UpdatesItsPart()
    {
        var projection = Projection().Project(TurnStarted("t1"), ToolStart("c9", "Bash").In("t1"));
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Apply(new TestStartedEvent("r1", CallId: "c9"));

        Assert.True(projection.ActiveTools[0].IsClaimed);
        Assert.Contains(changes.SelectMany(set => set.Changes),
            change => change is { Kind: ThreadChangeKind.PartUpdated, PartId: "tool:c9" });
    }

    [Fact]
    public void Grouping_SkipsClaimedCalls()
    {
        var projection = Projection().Project(
            TurnStarted("t1"),
            ToolStart("c1", "ReadFile").In("t1"),
            ToolStart("c2", "RunTests").In("t1"),
            ToolStart("c3", "ReadFile").In("t1"));

        var parts = ThreadToolGroups.Group(Assert.Single(projection.WorkGroups).Parts);

        var group = Assert.IsType<ThreadToolGroupPart>(Assert.Single(parts)).Group;
        Assert.Equal(["c1", "c3"], group.Tools.Select(tool => tool.CallId));
    }

    [Fact]
    public void MutableState_ChangedInPlace_StillReportsAChange()
    {
        var extension = new TestRuns();
        var projection = Projection(extension).Project(new TestStartedEvent("r1"));
        var state = projection.GetState(extension);
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Apply(new TestPassedEvent("r1"));

        Assert.Same(state, projection.GetState(extension));
        Assert.Equal(1, state.Passed["r1"]);
        Assert.True(Assert.Single(changes).State.HasFlag(ThreadStateChanges.Extensions));
        Assert.Same(state, projection.GetExtensionState<TestRunState>("my.tests"));
    }

    [Fact]
    public void MutableState_IsNotSharedBetweenProjections()
    {
        var extension = new TestRuns();
        var first = Projection(extension).Project(new TestStartedEvent("r1"));
        var second = Projection(extension);

        Assert.NotSame(first.GetState(extension), second.GetState(extension));
        Assert.Empty(second.GetState(extension).Passed);
    }

    [Fact]
    public void ImmutableState_StillWorks_AndGetStateMatchesByInstance()
    {
        var counter = new Counter();
        var projection = Projection(counter).Project(User("u1", "a"), User("u2", "b"));

        Assert.Equal(2, projection.GetState(counter));
        Assert.Equal(2, projection.GetExtensionState(counter));
        Assert.Throws<KeyNotFoundException>(() => projection.GetState(new Counter()));
    }

    [Fact]
    public void ItemsAndClaim_OutsideReduce_Throw()
    {
        ThreadEventContext? kept = null;
        var keeper = ThreadEventExtension.Create<int>("keeper", 0, (state, _, context) =>
        {
            kept = context;
            return state;
        });
        Projection(keeper).Apply(User("u1", "a"));

        Assert.Throws<InvalidOperationException>(() => ThreadEventContext.Live.Items.Upsert("x", new object()));
        Assert.Throws<InvalidOperationException>(() => ThreadEventContext.Live.Items.Remove("x"));
        Assert.Throws<InvalidOperationException>(() => ThreadEventContext.Live.Claim("c1"));
        Assert.NotNull(kept);
        Assert.Throws<InvalidOperationException>(() => kept!.Items.Upsert("x", new object()));
        Assert.Throws<InvalidOperationException>(() => kept!.Claim("c1"));
    }

    [Fact]
    public void ThrowingReducer_WritesNothing()
    {
        var broken = ThreadEventExtension.Create<int>("broken", 0, (state, _, context) =>
        {
            context.Items.Upsert("row", "payload");
            context.Claim("c1");
            throw new InvalidOperationException("boom");
        });
        var projection = Projection(broken);
        projection.ExtensionFaulted += (_, _) => { };

        projection.Project(TurnStarted("t1"), ToolStart("c1", "ReadFile").In("t1"));

        Assert.Equal([ThreadWorkPartKind.Tool], Assert.Single(projection.WorkGroups).PartKinds());
        Assert.False(projection.ActiveTools[0].IsClaimed);
    }
}
