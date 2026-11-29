#nullable enable

using System.Net;
using HPD.Audio.Rtp;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The symmetric RTP latching state machine (design T-S5 2.5), driven with explicit timestamps (ticks of
/// <see cref="TimeSpan"/>), so every window and rate limit is exact.
/// </summary>
public sealed class RtpLatchTests
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const uint Ssrc = 0x11111111;
    private static readonly IPEndPoint Signaled = new(IPAddress.Parse("172.17.0.2"), 4000);
    private static readonly IPEndPoint SignaledRtcp = new(IPAddress.Parse("172.17.0.2"), 4001);
    private static readonly IPEndPoint Nat = new(IPAddress.Parse("203.0.113.7"), 30000);
    private static readonly IPEndPoint Moved = new(IPAddress.Parse("203.0.113.7"), 31000);
    private static readonly IPEndPoint Third = new(IPAddress.Parse("198.51.100.9"), 32000);

    [Fact]
    public void PlainRtp_LatchesAfterTwoInSequencePacketsOfOneSsrc()
    {
        RtpLatch latch = Create(keyed: false);

        Assert.Equal(RtpLatchVerdict.Accept, latch.OnRtp(Nat, true, Ssrc, 100, 0, out RtpRemoteChange? first, out _));
        Assert.Null(first);
        Assert.Equal(Signaled, latch.RtpRemote);

        Assert.Equal(RtpLatchVerdict.Accept, latch.OnRtp(Nat, true, Ssrc, 101, 1, out RtpRemoteChange? second, out _));
        Assert.Equal(new RtpRemoteChange(Signaled, Nat, false, RtpRemoteChangeReason.InitialLatch), second);
        Assert.Equal(Nat, latch.RtpRemote);
        Assert.Equal(1, latch.RemoteSwitches);
        Assert.Equal(2, latch.PacketsFromUnexpectedSource);
    }

    [Fact]
    public void PlainRtp_OutOfSequenceOrInvalidPacketsRestartTheProbation()
    {
        RtpLatch latch = Create(keyed: false);

        latch.OnRtp(Nat, true, Ssrc, 100, 0, out _, out _);
        latch.OnRtp(Nat, true, Ssrc, 103, 0, out RtpRemoteChange? gap, out _);
        Assert.Null(gap);

        Assert.Equal(RtpLatchVerdict.Drop, latch.OnRtp(Nat, false, Ssrc, 104, 0, out _, out _));
        latch.OnRtp(Nat, true, Ssrc, 105, 0, out RtpRemoteChange? afterInvalid, out _);
        Assert.Null(afterInvalid);

        latch.OnRtp(Nat, true, 0x22222222, 106, 0, out RtpRemoteChange? otherSsrc, out _);
        Assert.Null(otherSsrc);
        latch.OnRtp(Nat, true, 0x22222222, 107, 0, out RtpRemoteChange? latched, out _);
        Assert.NotNull(latched);
    }

    [Fact]
    public void Srtp_LatchesAfterOneAuthenticatedPacket_AndIgnoresForgedOnes()
    {
        RtpLatch latch = Create(keyed: true);

        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(RtpLatchVerdict.Drop, latch.OnRtp(Third, false, Ssrc, (ushort)i, i, out RtpRemoteChange? forged, out _));
            Assert.Null(forged);
        }

        latch.OnRtp(Nat, true, Ssrc, 500, 30, out RtpRemoteChange? change, out _);
        Assert.Equal(RtpRemoteChangeReason.InitialLatch, change!.Value.Reason);
        Assert.Equal(Nat, latch.RtpRemote);
    }

    [Fact]
    public void PacketsFromTheSignaledRemote_EstablishItWithoutAChange()
    {
        RtpLatch latch = Create(keyed: false);

        latch.OnRtp(Signaled, true, Ssrc, 1, 0, out RtpRemoteChange? change, out _);
        Assert.Null(change);
        Assert.Equal(0, latch.PacketsFromUnexpectedSource);

        // Latched now: another address needs the switch rules, so two packets do nothing.
        latch.OnRtp(Nat, true, Ssrc, 2, 0, out _, out _);
        latch.OnRtp(Nat, true, Ssrc, 3, 0, out RtpRemoteChange? early, out _);
        Assert.Null(early);
        Assert.Equal(Signaled, latch.RtpRemote);
    }

    [Fact]
    public void Follow_SwitchesAfterTenPacketsOfTheSameSsrcOnceTheCurrentRemoteIsSilent()
    {
        RtpLatch latch = Create(keyed: false);
        latch.OnRtp(Signaled, true, Ssrc, 1, 0, out _, out _);

        // The current remote is live: the same stream from elsewhere is played, but no switch happens.
        ushort sequence = 2;
        for (int i = 0; i < 15; i++)
        {
            Assert.Equal(RtpLatchVerdict.Accept, latch.OnRtp(Moved, true, Ssrc, sequence++, Second / 2, out RtpRemoteChange? live, out _));
            Assert.Null(live);
        }

        // Silent for the live window: the probation restarts with an out-of-sequence packet, then needs ten.
        latch.OnRtp(Moved, true, Ssrc, (ushort)(sequence + 5), 2 * Second, out _, out _);
        sequence += 6;
        for (int i = 2; i < 10; i++)
        {
            latch.OnRtp(Moved, true, Ssrc, sequence++, 2 * Second, out RtpRemoteChange? notYet, out _);
            Assert.Null(notYet);
        }

        latch.OnRtp(Moved, true, Ssrc, sequence++, 2 * Second, out RtpRemoteChange? switched, out _);
        Assert.Equal(new RtpRemoteChange(Signaled, Moved, false, RtpRemoteChangeReason.Switch), switched);
    }

    [Fact]
    public void Follow_NeverSwitchesToAnotherSsrc_AndDropsItsPackets()
    {
        RtpLatch latch = Create(keyed: false);
        latch.OnRtp(Signaled, true, Ssrc, 1, 0, out _, out _);

        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(RtpLatchVerdict.Drop, latch.OnRtp(Third, true, 0x33333333, (ushort)(1000 + i), 10 * Second, out RtpRemoteChange? forged, out _));
            Assert.Null(forged);
        }

        Assert.Equal(Signaled, latch.RtpRemote);
    }

    [Fact]
    public void Follow_SwitchesAtMostOncePerMinSwitchInterval()
    {
        RtpLatch latch = Create(keyed: true);
        latch.OnRtp(Nat, true, Ssrc, 1, 0, out RtpRemoteChange? initial, out _);
        Assert.NotNull(initial);

        // A switch to Moved at 1.5 s: Nat silent since 0, and the initial latch counts for the rate limit.
        long now = (3 * Second) / 2;
        for (int i = 0; i < 9; i++)
        {
            latch.OnRtp(Moved, true, Ssrc, (ushort)(10 + i), now, out RtpRemoteChange? early, out _);
            Assert.Null(early);
        }

        latch.OnRtp(Moved, true, Ssrc, 19, now, out RtpRemoteChange? limited, out _);
        Assert.Null(limited);
        latch.OnRtp(Moved, true, Ssrc, 20, 2 * Second, out RtpRemoteChange? allowed, out _);
        Assert.Equal(RtpRemoteChangeReason.Switch, allowed!.Value.Reason);

        // Moved goes silent; Third at 3.5 s is within 2 s of the last switch, so it waits until 4 s.
        for (int i = 0; i < 12; i++)
        {
            latch.OnRtp(Third, true, Ssrc, (ushort)(30 + i), (7 * Second) / 2, out RtpRemoteChange? tooSoon, out _);
            Assert.Null(tooSoon);
        }

        latch.OnRtp(Third, true, Ssrc, 42, 4 * Second, out RtpRemoteChange? next, out _);
        Assert.Equal(Third, next!.Value.New);
        Assert.Equal(3, latch.RemoteSwitches);
    }

    [Fact]
    public void Initial_LocksAfterTheFirstLatch_UntilTheRemoteIsSignaledAgain()
    {
        RtpLatch latch = Create(keyed: false, mode: RtpLatchingMode.Initial);
        latch.OnRtp(Nat, true, Ssrc, 1, 0, out _, out _);
        latch.OnRtp(Nat, true, Ssrc, 2, 0, out RtpRemoteChange? latched, out _);
        Assert.NotNull(latched);

        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(RtpLatchVerdict.Drop, latch.OnRtp(Moved, true, Ssrc, (ushort)(3 + i), 60 * Second, out RtpRemoteChange? locked, out _));
            Assert.Null(locked);
        }

        latch.Reset(Signaled, SignaledRtcp);
        latch.OnRtp(Moved, true, 0x44444444, 100, 61 * Second, out _, out _);
        latch.OnRtp(Moved, true, 0x44444444, 101, 61 * Second, out RtpRemoteChange? relearned, out _);
        Assert.Equal(Moved, relearned!.Value.New);
    }

    [Fact]
    public void Rtcp_FollowsRtpToPortPlusOne_ThenLatchesOnItsOwn()
    {
        RtpLatch latch = Create(keyed: false, separateRtcp: true);
        latch.OnRtp(Nat, true, Ssrc, 1, 0, out _, out _);
        latch.OnRtp(Nat, true, Ssrc, 2, 0, out _, out RtpRemoteChange? followed);
        Assert.Equal(new RtpRemoteChange(SignaledRtcp, new IPEndPoint(Nat.Address, Nat.Port + 1), true, RtpRemoteChangeReason.RtcpFollowsRtp), followed);

        var rtcpSource = new IPEndPoint(Nat.Address, 40000);
        latch.OnRtcp(rtcpSource, true, 0, out RtpRemoteChange? first);
        latch.OnRtcp(rtcpSource, false, 0, out _);
        latch.OnRtcp(rtcpSource, true, 0, out RtpRemoteChange? second);
        latch.OnRtcp(rtcpSource, true, 0, out RtpRemoteChange? third);
        Assert.Null(first);
        Assert.Null(second);
        Assert.Null(third);
        latch.OnRtcp(rtcpSource, true, 0, out RtpRemoteChange? latched);
        Assert.Equal(new RtpRemoteChange(new IPEndPoint(Nat.Address, Nat.Port + 1), rtcpSource, true, RtpRemoteChangeReason.InitialLatch), latched);

        // A later RTP switch leaves the latched RTCP remote alone.
        latch.OnRtp(Moved, true, Ssrc, 3, 10 * Second, out _, out _);
        for (int i = 0; i < 10; i++)
        {
            latch.OnRtp(Moved, true, Ssrc, (ushort)(4 + i), 10 * Second, out _, out RtpRemoteChange? rtcpAgain);
            Assert.Null(rtcpAgain);
        }

        Assert.Equal(Moved, latch.RtpRemote);
        Assert.Equal(rtcpSource, latch.RtcpRemote);
    }

    [Fact]
    public void UnspecifiedRemote_SuspendsSendingAndIsNeverLatched()
    {
        RtpLatch latch = Create(keyed: false, rtp: new IPEndPoint(IPAddress.Any, 4000));

        Assert.Null(latch.RtpRemote);
        latch.OnRtp(Nat, true, Ssrc, 1, 0, out _, out _);
        Assert.Equal(RtpLatchVerdict.Accept, latch.OnRtp(Nat, true, Ssrc, 2, 0, out RtpRemoteChange? change, out _));
        Assert.Null(change);
        Assert.Null(latch.RtpRemote);
        Assert.Null(RtpLatch.Normalize(new IPEndPoint(IPAddress.IPv6Any, 5000)));
        Assert.Null(RtpLatch.Normalize(new IPEndPoint(IPAddress.Loopback, 0)));
    }

    [Fact]
    public void Off_AcceptsEverythingAndNeverChanges()
    {
        RtpLatch latch = Create(keyed: false, mode: RtpLatchingMode.Off);

        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(RtpLatchVerdict.Accept, latch.OnRtp(Third, i % 2 == 0, (uint)i, (ushort)i, i * Second, out RtpRemoteChange? change, out _));
            Assert.Null(change);
        }

        Assert.Equal(Signaled, latch.RtpRemote);
        Assert.Equal(0, latch.PacketsFromUnexpectedSource);
    }

    [Fact]
    public void Ipv4MappedSources_MatchTheirIpv4Remote()
    {
        Assert.True(RtpLatch.Same(new IPEndPoint(IPAddress.Parse("::ffff:172.17.0.2"), 4000), Signaled));
        Assert.False(RtpLatch.Same(new IPEndPoint(IPAddress.Parse("::ffff:172.17.0.2"), 4002), Signaled));
    }

    private static RtpLatch Create(
        bool keyed,
        RtpLatchingMode mode = RtpLatchingMode.Follow,
        bool separateRtcp = false,
        IPEndPoint? rtp = null) =>
        new(new RtpLatchingOptions { Mode = mode }, keyed, separateRtcp, TimeSpan.TicksPerSecond, rtp ?? Signaled, SignaledRtcp);
}
