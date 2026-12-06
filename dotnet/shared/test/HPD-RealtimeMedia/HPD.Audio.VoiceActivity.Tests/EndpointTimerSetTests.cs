#nullable enable

using HPD.Audio.VoiceActivity;

namespace HPD.Audio.VoiceActivity.Tests;

/// <summary>
/// The timer scenarios of HPD-Agent.LiveAudio.Contracts.Tests' EndpointTimerCoordinatorTests, on the
/// stream clock without authority vectors: one terminal winner per arm, late wakes ignored, stale arms,
/// bounded rearms that keep their horizon, and capacity.
/// </summary>
public sealed class EndpointTimerSetTests
{
    private static readonly TimeSpan Ten = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Twenty = TimeSpan.FromMilliseconds(20);

    [Fact]
    public void Fire_cancel_race_has_exactly_one_terminal_winner()
    {
        var timers = new EndpointTimerSet(4);
        Assert.True(timers.TryArm(EndpointTimerKind.SilenceTimeout, Ten, Twenty, 2, out EndpointTimer? timer));

        var fired = new List<EndpointTimer>();
        timers.FireDue(TimeSpan.FromMilliseconds(11), fired);
        bool lateCancel = timers.Cancel(timer, TimeSpan.FromMilliseconds(12));

        Assert.Same(timer, Assert.Single(fired));
        Assert.False(lateCancel);
        Assert.Equal(EndpointTimerState.Fired, timer.State);
        Assert.Equal(TimeSpan.FromMilliseconds(11), timer.SettledAt);
        Assert.Empty(timers.Active);
    }

    [Fact]
    public void Cancellation_can_win_and_a_late_wake_does_nothing()
    {
        var timers = new EndpointTimerSet(4);
        Assert.True(timers.TryArm(EndpointTimerKind.SilenceTimeout, Ten, Twenty, 2, out EndpointTimer? timer));

        Assert.True(timers.Cancel(timer, TimeSpan.FromMilliseconds(9)));
        var fired = new List<EndpointTimer>();
        timers.FireDue(TimeSpan.FromMilliseconds(30), fired);

        Assert.Empty(fired);
        Assert.Equal(EndpointTimerState.Cancelled, timer.State);
        Assert.False(timers.Cancel(timer, TimeSpan.FromMilliseconds(31)));
    }

    [Fact]
    public void Invalidated_arms_are_stale_and_never_fire()
    {
        var timers = new EndpointTimerSet(4);
        Assert.True(timers.TryArm(EndpointTimerKind.EndOfTurnCheck, Ten, Twenty, 0, out EndpointTimer? timer));

        timers.Invalidate(TimeSpan.FromMilliseconds(5));
        var fired = new List<EndpointTimer>();
        timers.FireDue(TimeSpan.FromMilliseconds(30), fired);

        Assert.Empty(fired);
        Assert.Equal(EndpointTimerState.Stale, timer.State);
        Assert.False(timers.Cancel(timer, TimeSpan.FromMilliseconds(31)));
    }

    [Fact]
    public void Rearm_uses_new_identity_preserves_horizon_and_cannot_extend_or_exceed_bound()
    {
        var timers = new EndpointTimerSet(4);
        Assert.True(timers.TryArm(EndpointTimerKind.SilenceTimeout, Ten, Twenty, 1, out EndpointTimer? first));

        Assert.True(timers.TryRearm(first, TimeSpan.FromMilliseconds(15), TimeSpan.FromMilliseconds(11), out EndpointTimer? next));

        Assert.NotEqual(first.Id, next.Id);
        Assert.Equal(Twenty, next.Horizon);
        Assert.Equal(1, next.RearmCount);
        Assert.Equal(EndpointTimerState.Superseded, first.State);
        Assert.Same(next, Assert.Single(timers.Active));
        Assert.False(timers.TryRearm(next, TimeSpan.FromMilliseconds(16), TimeSpan.FromMilliseconds(12), out _));
        Assert.False(timers.TryRearm(first, TimeSpan.FromMilliseconds(16), TimeSpan.FromMilliseconds(12), out _));
        Assert.Throws<ArgumentException>(() => timers.TryRearm(next, TimeSpan.FromMilliseconds(21), TimeSpan.FromMilliseconds(12), out _));
        Assert.Throws<ArgumentException>(() => timers.TryArm(EndpointTimerKind.SilenceTimeout, TimeSpan.FromMilliseconds(21), Twenty, 0, out _));
    }

    [Fact]
    public void Capacity_and_early_wakes_fail_closed()
    {
        var timers = new EndpointTimerSet(1);
        Assert.True(timers.TryArm(EndpointTimerKind.SpeechStopped, Ten, Ten, 0, out EndpointTimer? timer));
        Assert.False(timers.TryArm(EndpointTimerKind.EndOfTurnCheck, Ten, Ten, 0, out _));

        var fired = new List<EndpointTimer>();
        timers.FireDue(TimeSpan.FromMilliseconds(9), fired);
        Assert.Empty(fired);
        Assert.Equal(EndpointTimerState.Armed, timer.State);

        timers.FireDue(Ten, fired);
        Assert.Same(timer, Assert.Single(fired));
        Assert.True(timers.TryArm(EndpointTimerKind.EndOfTurnCheck, Twenty, Twenty, 0, out _));
    }

    [Fact]
    public void Due_timers_fire_earliest_first_then_in_arm_order()
    {
        var timers = new EndpointTimerSet(4);
        timers.TryArm(EndpointTimerKind.SilenceTimeout, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30), 0, out EndpointTimer? late);
        timers.TryArm(EndpointTimerKind.SpeechStopped, Ten, Ten, 0, out EndpointTimer? early);
        timers.TryArm(EndpointTimerKind.EndOfTurnCheck, Ten, Ten, 0, out EndpointTimer? tie);

        var fired = new List<EndpointTimer>();
        timers.FireDue(TimeSpan.FromMilliseconds(40), fired);

        Assert.Equal([early!, tie!, late!], fired);
    }
}
