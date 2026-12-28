using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Windows;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The generated event table and the shared change feed / settle wait.</summary>
public class ChangeFeedTests
{
    private static ChangeSignal Signal(DateTimeOffset? at = null) => new(EventKind.PropertyChanged, 1, "test", at ?? DateTimeOffset.UtcNow);

    [Fact]
    public void Every_kind_has_native_events_on_every_os_and_settle_comes_from_the_spec()
    {
        foreach (var kind in EventInfo.All)
            foreach (var platform in new[] { AccessibilityPlatform.Uia, AccessibilityPlatform.Atspi, AccessibilityPlatform.Ax })
                EventInfo.Sources(platform, kind).Should().NotBeEmpty($"{kind} on {platform}");
        EventInfo.SettleQuiet.Should().Be(TimeSpan.FromMilliseconds(400));
        EventInfo.BacklogLimit.Should().Be(2000);
        EventInfo.Sources(AccessibilityPlatform.Uia, EventKind.ExpandedChanged).Single()
            .Should().Match<NativeEventSource>(s => s.Mechanism == EventMechanism.UiaPropertyChanged && s.Names[0] == "ExpandCollapseExpandCollapseState");
        EventInfo.Sources(AccessibilityPlatform.Uia, EventKind.WindowActivated).Single().Mechanism.Should().Be(EventMechanism.WinEvent);
        EventInfo.Sources(AccessibilityPlatform.Atspi, EventKind.FocusChanged).Single().Names.Should().Contain("Focus:Focus");
    }

    [Fact]
    public async Task Nothing_changing_is_no_change_not_settled()
    {
        var feed = new ChangeFeed();
        (await feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromMilliseconds(150)), TimeSpan.FromMilliseconds(50))).Should().Be(SettleResult.NoChange);
    }

    [Fact]
    public async Task A_change_then_quiet_is_settled()
    {
        var feed = new ChangeFeed();
        var since = DateTimeOffset.UtcNow;
        _ = Task.Run(async () => { await Task.Delay(30); feed.Publish(Signal()); });
        (await feed.SettleAsync(since, Deadline.After(TimeSpan.FromSeconds(3)), TimeSpan.FromMilliseconds(100))).Should().Be(SettleResult.Settled);
    }

    [Fact]
    public async Task A_change_before_the_input_does_not_count()
    {
        var feed = new ChangeFeed();
        feed.Publish(Signal(DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5)));
        (await feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromMilliseconds(150)), TimeSpan.FromMilliseconds(50))).Should().Be(SettleResult.NoChange);
    }

    [Fact]
    public async Task Quiet_counts_from_when_the_input_was_all_sent()
    {
        var feed = new ChangeFeed();
        var began = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(200);
        feed.Publish(Signal(began + TimeSpan.FromMilliseconds(20))); // what the first of two clicks did
        var sent = DateTimeOffset.UtcNow;
        (await feed.SettleAsync(began, Deadline.After(TimeSpan.FromSeconds(3)), TimeSpan.FromMilliseconds(100), busyUntil: sent)).Should().Be(SettleResult.Settled);
        (DateTimeOffset.UtcNow - sent).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(95));
    }

    [Fact]
    public void An_object_made_because_a_reader_asked_is_no_change()
    {
        var births = new AtspiBackend.Births();
        births.Is(":1.5", "/a/9", "defunct", 0).Should().BeTrue("it says that it exists");
        births.Follows(":1.5", "/a/9", "PropertyChange").Should().BeTrue("and what its properties are");
        births.Follows(":1.5", "/a/1", "ChildrenChanged").Should().BeFalse("its parent tells what is new on the screen");
        births.Follows(":1.5", "/a/1", "PropertyChange").Should().BeFalse();
        births.Follows(":1.6", "/a/9", "PropertyChange").Should().BeFalse("another app's object");
        births.Is(":1.5", "/a/9", "defunct", 1).Should().BeFalse("it is gone");
        births.Is(":1.5", "/a/9", "showing", 1).Should().BeFalse();
    }

    [Fact]
    public async Task Changes_that_never_stop_are_still_changing()
    {
        var feed = new ChangeFeed();
        using var stop = new CancellationTokenSource();
        // A thread of its own: on a loaded runner (tests in parallel) a thread-pool publisher stalled past the quiet
        // window, since every Task.Delay continuation waits for a pool thread, and the feed read as settled (CI did).
        var pump = new System.Threading.Thread(() => { while (!stop.IsCancellationRequested) { feed.Publish(Signal()); System.Threading.Thread.Sleep(10); } }) { IsBackground = true };
        pump.Start();
        // The quiet window is 40 publish intervals: a scheduling hiccup on a loaded machine must not read as quiet.
        var result = await feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromMilliseconds(1000)), TimeSpan.FromMilliseconds(400));
        stop.Cancel();
        pump.Join();
        result.Should().Be(SettleResult.StillChanging);
    }

    [Fact]
    public void A_backlog_past_the_limit_marks_everything_dirty()
    {
        var feed = new ChangeFeed(backlogLimit: 3);
        for (var i = 0; i < 5; i++) feed.Publish(Signal());
        feed.Count.Should().Be(5);
        feed.Drain(out var overflowed).Should().HaveCount(3);
        overflowed.Should().BeTrue();
        feed.Drain(out var again).Should().BeEmpty();
        again.Should().BeFalse();
    }

    [Theory]
    [InlineData("Object:StateChanged", "org.a11y.atspi.Event.Object", "StateChanged", "object:state-changed")]
    [InlineData("Window:Create", "org.a11y.atspi.Event.Window", "Create", "window:create")]
    [InlineData("Focus:Focus", "org.a11y.atspi.Event.Focus", "Focus", "focus:")]
    [InlineData("Document:LoadComplete", "org.a11y.atspi.Event.Document", "LoadComplete", "document:load-complete")]
    public void Atspi_event_names_become_signal_matches_and_registrations(string native, string iface, string member, string registration)
    {
        EventInfo.AtspiSignal(native).Should().Be((iface, member, registration));
    }

    [Fact]
    [SupportedOSPlatform("windows10.0")] // analyzer only: name resolution, no UI Automation calls
    public void Every_generated_uia_event_name_resolves_to_an_id()
    {
        var plan = new UiaBackend.SinkPlan();
        foreach (var source in NativeEventSources.All.Where(s => s.Platform == AccessibilityPlatform.Uia))
            foreach (var name in source.Names)
                plan.Add(source.Kind, source.Mechanism, name);
        plan.Unresolved.Should().BeEmpty();
        plan.FocusKinds.Should().Contain(EventKind.FocusChanged);
        plan.StructureKinds.Should().Contain(EventKind.StructureChanged);
        plan.ByProperty.Values.SelectMany(k => k).Should().Contain(EventKind.ExpandedChanged);
    }
}
