#nullable enable

using HPD.Audio.Rtp;
using HPD.Media.Rtcp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The interarrival jitter a session reports (<c>RtpAudioRtcp</c>) comes from audio packets only and follows RFC 3550
/// appendix A.1: a sender that restarts its sequence numbers and timestamps on the same SSRC, as a media server does when
/// it switches sources, starts a new transit reference instead of reporting one huge spike.
/// </summary>
public sealed class RtpAudioRtcpJitterTests
{
    private const uint RemoteSsrc = 0x0A0B0C0D;
    private const int ClockRate = 48_000;
    private const uint FrameUnits = 960;
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public void ASequenceAndTimestampRestart_OnTheSameSsrc_DoesNotSpikeTheJitter()
    {
        var clock = new SteppedClock();
        var rtcp = new RtpAudioRtcp(new ClearProtectors(), 0x11111111, "jitter", clock);

        // Packets arrive exactly on time in each space, so the true jitter is zero.
        for (int i = 0; i < 100; i++)
        {
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)(5_000 + i), 1_000_000u + (uint)i * FrameUnits, ClockRate, updateJitter: true);
            clock.Advance(Frame);
        }

        // The sender restarts: sequence numbers 40000 back (past MAX_DROPOUT) and a timestamp space far from the first.
        for (int i = 0; i < 100; i++)
        {
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)(30_000 + i), 3_000_000_000u + (uint)i * FrameUnits, ClockRate, updateJitter: true);
            clock.Advance(Frame);
        }

        RtcpReceptionReportBlock block = Report(rtcp);
        Assert.Equal(0u, block.InterarrivalJitter);
        Assert.Equal(30_099u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
    }

    [Fact]
    public void ARestartThatStartsWithAnEvent_DoesNotSpikeTheJitter_AndEventsAreNotJitterSamples()
    {
        var clock = new SteppedClock();
        var rtcp = new RtpAudioRtcp(new ClearProtectors(), 0x11111111, "jitter", clock);
        for (int i = 0; i < 50; i++)
        {
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)(100 + i), (uint)i * FrameUnits, ClockRate, updateJitter: true);
            clock.Advance(Frame);
        }

        // RFC 4733 events repeat one timestamp: their transit drifts, but they are not jitter samples.
        for (int i = 0; i < 5; i++)
        {
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)(150 + i), 50 * FrameUnits, ClockRate, updateJitter: false);
            clock.Advance(Frame);
        }

        // The restarted space begins with an event packet, then audio.
        rtcp.OnRtpReceived(RemoteSsrc, 40_000, 7_000_000u, ClockRate, updateJitter: false);
        clock.Advance(Frame);
        for (int i = 1; i < 50; i++)
        {
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)(40_000 + i), 7_000_000u + (uint)i * FrameUnits, ClockRate, updateJitter: true);
            clock.Advance(Frame);
        }

        Assert.Equal(0u, Report(rtcp).InterarrivalJitter);
    }

    [Fact]
    public void RealJitter_IsStillMeasured()
    {
        var clock = new SteppedClock();
        var rtcp = new RtpAudioRtcp(new ClearProtectors(), 0x11111111, "jitter", clock);

        // Every other packet arrives 10 ms late: |D| alternates 480 units, so the estimate approaches 480.
        for (int i = 0; i < 200; i++)
        {
            clock.Set(TimeSpan.FromMilliseconds(20 * i + (i % 2 == 1 ? 10 : 0)));
            rtcp.OnRtpReceived(RemoteSsrc, (ushort)i, (uint)i * FrameUnits, ClockRate, updateJitter: true);
        }

        uint jitter = Report(rtcp).InterarrivalJitter;
        Assert.InRange(jitter, 470u, 480u);
    }

    private static RtcpReceptionReportBlock Report(RtpAudioRtcp rtcp)
    {
        byte[] buffer = new byte[1500];
        Assert.True(rtcp.TryBuildReport(null, TimeSpan.Zero, buffer, out int length, out bool keyExpired));
        Assert.False(keyExpired);

        // The compound starts with the receiver report (no sender statistics).
        int first = ((buffer[2] << 8) | buffer[3]) * 4 + 4;
        Assert.True(first <= length);
        var blocks = new RtcpReceptionReportBlock[31];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseReceiverReport(buffer.AsSpan(0, first), blocks, out RtcpReceiverReport report));
        Assert.Equal(1, report.Reports.Length);
        return report.Reports.Span[0];
    }

    /// <summary>A clock the test moves: both the monotonic timestamp and the wall time.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);

        public void Advance(TimeSpan by) => ticks += by.Ticks;

        public void Set(TimeSpan at) => ticks = at.Ticks;
    }

    private sealed class ClearProtectors : IPacketProtectorFactory, IPacketProtector
    {
        public int MaximumExpansionBytes => 0;

        public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc) => this;

        public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }

        public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }
    }
}
