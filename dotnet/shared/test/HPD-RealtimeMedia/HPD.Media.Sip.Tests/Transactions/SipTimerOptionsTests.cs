#nullable enable

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>Timer values against RFC 3261 table 4 and RFC 6026 section 8.11.</summary>
public sealed class SipTimerOptionsTests
{
    [Fact]
    public void DefaultsFollowRfc3261Table4AndRfc6026()
    {
        var timers = new SipTimerOptions();
        Assert.Equal(TimeSpan.FromMilliseconds(500), timers.T1);
        Assert.Equal(TimeSpan.FromSeconds(4), timers.T2);
        Assert.Equal(TimeSpan.FromSeconds(5), timers.T4);
        Assert.Equal(TimeSpan.FromMilliseconds(500), timers.TimerA);
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerB);
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerD(reliable: false));
        Assert.Equal(TimeSpan.Zero, timers.TimerD(reliable: true));
        Assert.Equal(TimeSpan.FromMilliseconds(500), timers.TimerE);
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerF);
        Assert.Equal(TimeSpan.FromMilliseconds(500), timers.TimerG);
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerH);
        Assert.Equal(TimeSpan.FromSeconds(5), timers.TimerI(reliable: false));
        Assert.Equal(TimeSpan.Zero, timers.TimerI(reliable: true));
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerJ(reliable: false));
        Assert.Equal(TimeSpan.Zero, timers.TimerJ(reliable: true));
        Assert.Equal(TimeSpan.FromSeconds(5), timers.TimerK(reliable: false));
        Assert.Equal(TimeSpan.Zero, timers.TimerK(reliable: true));
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerL);
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerM);
        Assert.Equal(TimeSpan.FromSeconds(30), timers.EffectiveNonInviteHandlerDeadline);
        Assert.Equal(TimeSpan.FromMinutes(1), timers.ProvisionalRefreshInterval);
        Assert.Null(timers.InviteFailoverTimeout);
    }

    [Fact]
    public void TimerADoublesWithoutCapAndTimerECapsAtT2()
    {
        var timers = new SipTimerOptions();
        Assert.Equal(TimeSpan.FromSeconds(8), timers.NextTimerA(TimeSpan.FromSeconds(4)));
        Assert.Equal(TimeSpan.FromSeconds(16), timers.NextTimerA(TimeSpan.FromSeconds(8)));
        Assert.Equal(TimeSpan.FromSeconds(1), timers.NextCapped(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(TimeSpan.FromSeconds(4), timers.NextCapped(TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(4), timers.NextCapped(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void CustomBaseValuesChangeEveryDerivedTimer()
    {
        var timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100), T2 = TimeSpan.FromMilliseconds(400), T4 = TimeSpan.FromSeconds(1) };
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerB);
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerF);
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerH);
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerJ(false));
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerL);
        Assert.Equal(TimeSpan.FromMilliseconds(6400), timers.TimerM);
        Assert.Equal(TimeSpan.FromSeconds(1), timers.TimerI(false));
        Assert.Equal(TimeSpan.FromSeconds(1), timers.TimerK(false));
        Assert.Equal(TimeSpan.FromMilliseconds(400), timers.NextCapped(TimeSpan.FromMilliseconds(400)));
        Assert.Equal(TimeSpan.FromSeconds(6), timers.EffectiveNonInviteHandlerDeadline);

        // Timer D is "at least 32 seconds" (RFC 3261 section 17.1.1.2) and never shorter than a peer's Timer H.
        Assert.Equal(TimeSpan.FromSeconds(32), timers.TimerD(false));
        Assert.Equal(TimeSpan.FromSeconds(64), new SipTimerOptions { T1 = TimeSpan.FromSeconds(1), T2 = TimeSpan.FromSeconds(4) }.TimerD(false));
    }

    [Fact]
    public void ValidationRejectsOutOfRangeValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { T1 = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { T1 = TimeSpan.FromSeconds(5), T2 = TimeSpan.FromSeconds(4) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { T4 = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { InviteFailoverTimeout = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { InviteFailoverTimeout = TimeSpan.FromSeconds(33) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { ProvisionalRefreshInterval = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipTimerOptions { NonInviteHandlerDeadline = TimeSpan.Zero }.Validate());
        new SipTimerOptions { InviteFailoverTimeout = TimeSpan.FromSeconds(5) }.Validate();
    }

    [Fact]
    public void LayerRejectsInvalidTimers()
    {
        var harness = new TransactionHarness();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            harness.Layer(TransactionHarness.Alice, new RecordingUser(), new SipTransactionLayerOptions { Timers = new SipTimerOptions { T1 = TimeSpan.Zero } }));
    }
}
