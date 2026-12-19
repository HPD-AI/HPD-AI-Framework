#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The interarrival jitter a transport reports comes from audio packets only and follows RFC 3550 appendix A.1: a sender that
/// restarts its sequence numbers and timestamps on the same SSRC, as a media server does when it switches sources, starts a
/// new transit reference instead of reporting one huge spike (design section 3.6).
/// </summary>
public sealed class ReceptionJitterTests
{
    private const uint FrameUnits = 960;
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task ASequenceAndTimestampRestart_OnTheSameSsrc_DoesNotSpikeTheJitter()
    {
        await using TransportKit kit = TransportKit.Create();

        // Packets arrive exactly on time in each space, so the true jitter is zero.
        for (int i = 0; i < 100; i++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(5_000 + i), 1_000_000u + ((uint)i * FrameUnits)));
            kit.Time.Advance(Frame);
        }

        // The sender restarts: sequence numbers 25000 on (past MAX_DROPOUT) and a timestamp space far from the first.
        for (int i = 0; i < 100; i++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(30_000 + i), 3_000_000_000u + ((uint)i * FrameUnits)));
            kit.Time.Advance(Frame);
        }

        RtcpReceptionReportBlock block = await ReportCoveringAsync(kit, 30_099);
        Assert.Equal(0u, block.InterarrivalJitter);
        Assert.Equal(30_099u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
    }

    [Fact]
    public async Task ARestartThatStartsWithAnEvent_DoesNotSpikeTheJitter_AndEventsAreNotJitterSamples()
    {
        await using TransportKit kit = TransportKit.Create();
        for (int i = 0; i < 50; i++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(100 + i), (uint)i * FrameUnits));
            kit.Time.Advance(Frame);
        }

        // RFC 4733 events repeat one timestamp: their transit drifts, but they are not jitter samples.
        for (int i = 0; i < 5; i++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(150 + i), 50 * FrameUnits, payloadType: 101));
            kit.Time.Advance(Frame);
        }

        // The restarted space begins with an event packet, then audio.
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 25_000, 7_000_000u, payloadType: 101));
        kit.Time.Advance(Frame);
        for (int i = 1; i < 50; i++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(25_000 + i), 7_000_000u + ((uint)i * FrameUnits)));
            kit.Time.Advance(Frame);
        }

        Assert.Equal(0u, (await ReportCoveringAsync(kit, 25_049)).InterarrivalJitter);
    }

    [Fact]
    public async Task RealJitter_IsStillMeasured()
    {
        await using TransportKit kit = TransportKit.Create();

        // Every other packet arrives 10 ms late: |D| alternates 480 units, so the estimate approaches 480.
        TimeSpan at = TimeSpan.Zero;
        for (int i = 0; i < 200; i++)
        {
            TimeSpan arrival = TimeSpan.FromMilliseconds((20 * i) + (i % 2 == 1 ? 10 : 0));
            kit.Time.Advance(arrival - at);
            at = arrival;
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)i, (uint)i * FrameUnits));
        }

        uint jitter = (await ReportCoveringAsync(kit, 199)).InterarrivalJitter;
        Assert.InRange(jitter, 470u, 480u);
    }

    /// <summary>
    /// Runs the clock on until the transport reports the packets of the test (a report built on a timer thread while the packets were
    /// still arriving covers only some of them), and returns the reception block of that report.
    /// </summary>
    private static async Task<RtcpReceptionReportBlock> ReportCoveringAsync(TransportKit kit, uint highest)
    {
        for (int i = 0; i < 200; i++)
        {
            kit.Time.Advance(TimeSpan.FromSeconds(0.5));
            await Task.Delay(10);
            foreach (byte[] report in kit.Path.Sent.Where(Wire.IsRtcp).Reverse())
            {
                // The compound starts with a receiver report here: nothing was sent.
                int first = (((report[2] << 8) | report[3]) * 4) + 4;
                var blocks = new RtcpReceptionReportBlock[31];
                Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseReceiverReport(report.AsSpan(0, first), blocks, out RtcpReceiverReport parsed));
                if (parsed.Reports.Length == 1 && parsed.Reports.Span[0].ExtendedHighestSequenceNumberReceived == highest)
                {
                    return parsed.Reports.Span[0];
                }

                break;
            }
        }

        Assert.Fail("No report covered the packets of the test.");
        return default;
    }
}
