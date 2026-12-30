#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Congestion.Simulation;
using HPD.Media.Tests.Shared;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The instruments of the transport (design section 10), each read through a listener on its own meter factory and compared with the statistics the transport
/// keeps for the same events: counters equal the statistics, histograms record on change only, and every tag value appears as documented.
/// </summary>
public sealed class MetricsTests(ITestOutputHelper output)
{
    private static void WaitFor(Func<bool> condition, string what)
    {
        if (!SpinWait.SpinUntil(condition, 10_000))
        {
            throw new TimeoutException($"Timed out waiting for {what}.");
        }
    }

    [Fact]
    public void Bandwidth_IsRecordedOnChangeOnly_InBitsPerSecond_TargetAndPacingTogether()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150), MeterFactory = meters });

        sim.RunUntil(TimeSpan.FromSeconds(20));
        WaitFor(() => meters.Count("hpd.rtp.bandwidth.target") > 0, "the bandwidth histograms");

        double[] target = meters.Values("hpd.rtp.bandwidth.target");
        double[] pacing = meters.Values("hpd.rtp.bandwidth.pacing");
        output.WriteLine($"{target.Length} records over 800 process ticks; first {target[0]}, last {target[^1]} bit/s; pacing last {pacing[^1]}");
        Assert.Equal(target.Length, pacing.Length);
        Assert.Equal(300_000, target[0]);                                  // the first estimate is the start bitrate, with no feedback yet
        Assert.InRange(target.Length, 2, 400);                             // the 800 process ticks do not each record
        Assert.All(target, static value => Assert.True(value >= 8_000));
        RtpBandwidthEstimate final = sim.Sender.Bandwidth;
        Assert.True(Math.Abs(target[^1] - final.TargetBitrate) <= Math.Max(1000, final.TargetBitrate * 0.05) + 1, $"{target[^1]} vs {final.TargetBitrate}");
    }

    [Fact]
    public void Bandwidth_OfAFixedRateTransport_IsRecordedOnce()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions { Video = false, Feedback = SimulatedFeedback.None, FixedSendRate = 100_000, ClosedLoop = false, MeterFactory = meters });

        sim.RunUntil(TimeSpan.FromSeconds(10));
        WaitFor(() => meters.Count("hpd.rtp.bandwidth.target") > 0, "the first record");
        Thread.Sleep(50);

        Assert.Equal([100_000.0], meters.Values("hpd.rtp.bandwidth.target"));
    }

    [Theory]
    [InlineData(SimulatedFeedback.TransportCc, "transport_cc")]
    [InlineData(SimulatedFeedback.CongestionControlFeedback, "ccfb")]
    public void FeedbackSent_CountsEveryFeedbackPacket_UnderItsMechanism(SimulatedFeedback feedback, string tag)
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions { Video = false, Feedback = feedback, MeterFactory = meters });

        sim.RunUntil(TimeSpan.FromSeconds(5));

        long sent = sim.Receiver.Statistics.FeedbackPacketsSent;
        Assert.True(sent > 20, $"{sent} feedback packets");
        Assert.Equal(sent, meters.Sum("hpd.rtp.feedback.sent", "hpd.rtp.feedback=" + tag));
        Assert.Equal(sent, meters.Sum("hpd.rtp.feedback.sent"));
        Assert.Equal(["hpd.rtp.feedback=" + tag], meters.Tags("hpd.rtp.feedback.sent"));
    }

    [Fact]
    public async Task FeedbackSent_OfTheSecondTransportCcVersion_IsTaggedTransportCcV2()
    {
        using var meters = new MetricRecorder();
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true), meterFactory: meters);
        for (ushort i = 0; i < 5; i++)
        {
            kit.ReceiveV2((ushort)(10 + i), (ushort)(100 + i));
            kit.Time.Advance(TimeSpan.FromMilliseconds(4));
        }

        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        await kit.SettleAsync();

        Assert.True(kit.Transport.Statistics.FeedbackPacketsSent >= 1);
        Assert.Equal(kit.Transport.Statistics.FeedbackPacketsSent, meters.Sum("hpd.rtp.feedback.sent", "hpd.rtp.feedback=transport_cc_v2"));
        Assert.Equal(["hpd.rtp.feedback=transport_cc_v2"], meters.Tags("hpd.rtp.feedback.sent"));
    }

    [Fact]
    public void PaddingBytes_AndProbeClusters_EqualWhatTheTransportSent()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150), CapacityBitsPerSecond = 1_000_000, MeterFactory = meters });

        sim.RunUntil(TimeSpan.FromSeconds(20));
        WaitFor(() => meters.Sum("hpd.rtp.padding.bytes") >= sim.Sender.Statistics.PaddingBytesSent, "the padding record");

        RtpTransportStatistics statistics = sim.Sender.Statistics;
        output.WriteLine($"padding {statistics.PaddingBytesSent} bytes in {statistics.PaddingPacketsSent} packets, {statistics.ProbeClustersSent} probe clusters");
        Assert.True(statistics.PaddingBytesSent > 0, "the run sent padding or probes");
        Assert.Equal(statistics.PaddingBytesSent, meters.Sum("hpd.rtp.padding.bytes"));
        Assert.Equal(statistics.ProbeClustersSent, meters.Sum("hpd.rtp.probe.clusters"));
    }

    [Fact]
    public void CircuitBreaker_RecordsAStopWithItsReason()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            Video = false,
            QueueLimit = TimeSpan.FromMilliseconds(150),
            RtcpBlackouts = [new Blackout(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5))],
            MeterFactory = meters
        });

        sim.RunUntil(TimeSpan.FromSeconds(40));

        Assert.True(sim.Stopped);
        Assert.Equal(1, meters.Sum("hpd.rtp.circuit_breaker.tripped"));
        Assert.Equal(1, meters.Sum("hpd.rtp.circuit_breaker.tripped", "hpd.rtp.circuit_breaker.reason=rtcp_timeout"));
    }

    [Fact]
    public void CircuitBreaker_RecordsACutWithItsReason_AndNotTheResume()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            CapacityBitsPerSecond = 150_000,
            QueueLimit = TimeSpan.FromMilliseconds(800),
            OneWayDelay = TimeSpan.FromMilliseconds(25),
            ClosedLoop = false,
            FixedSendRate = 2_000_000,
            RtcpBypassesQueue = true,
            OpenLoopVideoBitrate = 1_200_000,
            Seed = 3,
            MeterFactory = meters
        });

        sim.RunUntil(TimeSpan.FromSeconds(150));

        int cuts = sim.BreakerEvents.Count(static e => e.Verdict.Action == CircuitBreakerAction.ReduceRate);
        Assert.True(cuts >= 1);
        Assert.Equal(cuts, meters.Sum("hpd.rtp.circuit_breaker.tripped"));
        Assert.Equal(cuts, meters.Sum("hpd.rtp.circuit_breaker.tripped", "hpd.rtp.circuit_breaker.reason=congestion"));
    }

    [Fact]
    public void RoundTrip_IsRecordedInMilliseconds_WithItsSource_WhenItChanges()
    {
        using var meters = new MetricRecorder();
        using var sim = new CongestionSimulation(new SimulationOptions { Video = false, OneWayDelay = TimeSpan.FromMilliseconds(40), MeterFactory = meters });

        sim.RunUntil(TimeSpan.FromSeconds(30));

        double[] viaReports = meters.Values("hpd.rtp.rtt", "hpd.rtp.rtt.source=sr_rr");
        output.WriteLine($"{viaReports.Length} sr_rr records, {string.Join(", ", viaReports.Take(5).Select(static v => v.ToString("F1")))} ms; tags {string.Join(" ", meters.Tags("hpd.rtp.rtt"))}");
        Assert.NotEmpty(viaReports);
        Assert.All(viaReports, static value => Assert.InRange(value, 70, 400));        // two one-way delays of 40 ms, and the queue
        Assert.Contains("hpd.rtp.rtt.source=default", meters.Tags("hpd.rtp.rtt"));      // the leg that never sent has only the default
        Assert.DoesNotContain(viaReports.Zip(viaReports.Skip(1)), static pair => pair.First == pair.Second);
    }

    [Fact]
    public async Task RoundTrip_FollowsTheRankedSource_RecordsEachChangeOnce_AndFallsBackWhenASourceGoesStale()
    {
        using var meters = new MetricRecorder();
        await using FeedbackKit kit = FeedbackKit.Create(meterFactory: meters);

        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(45));
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(45));
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(60));

        Assert.Equal([45.0, 60.0], meters.Values("hpd.rtp.rtt", "hpd.rtp.rtt.source=ice"));

        // A sender report block that comes back with its LSR and DLSR ranks ahead of the ICE check: 200 ms.
        await kit.SendAsync(0);
        uint lastSr = (uint)(RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now) >> 16) - 13107;
        byte[] rr = Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, lastSr: lastSr, delay: 0));
        kit.Transport.ProcessDatagram(rr, rr.Length);
        double[] viaReports = meters.Values("hpd.rtp.rtt", "hpd.rtp.rtt.source=sr_rr");
        Assert.Equal(200.0, Assert.Single(viaReports), 0.1);

        // Eleven seconds without a sample: the sources are stale, and the process timer records the default once.
        kit.Time.Advance(TimeSpan.FromSeconds(11));
        WaitFor(() => meters.Count("hpd.rtp.rtt", "hpd.rtp.rtt.source=default") > 0, "the default round trip");
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        await kit.SettleAsync();
        Assert.Equal([100.0], meters.Values("hpd.rtp.rtt", "hpd.rtp.rtt.source=default"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NackAndRtx_CountersEqualTheStatisticsOfBothSides(bool rtx)
    {
        using var meters = new MetricRecorder();
        await using RepairLoop loop = await RepairLoop.CreateAsync(rtx, TimeSpan.FromMilliseconds(50), mediaLoss: 0.05, otherLoss: 0, seed: 20261220, configure: o => o with { MeterFactory = meters });
        await loop.RunAsync(600, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(600));

        RtpReceiverStatistics receiver = loop.Receiver.Statistics;
        RtpSenderStatistics sender = loop.Sender.GetStatistics(0);
        output.WriteLine($"rtx={rtx}: NACKs sent {receiver.NacksSent}, received {sender.NacksReceived}; RTX sent {sender.RtxPacketsSent}, received {loop.B.Statistics.RtxPacketsReceived}");
        Assert.True(receiver.NacksSent > 0);
        Assert.Equal(receiver.NacksSent, meters.Sum("hpd.rtp.nack.sent"));
        Assert.Equal(sender.NacksReceived, meters.Sum("hpd.rtp.nack.received"));
        Assert.Equal(sender.RtxPacketsSent, meters.Sum("hpd.rtp.rtx.sent"));
        Assert.Equal(loop.B.Statistics.RtxPacketsReceived, meters.Sum("hpd.rtp.rtx.received"));
        Assert.Equal(sender.RetransmittedPackets, meters.Sum("hpd.rtp.retransmitted"));
        if (rtx)
        {
            Assert.True(sender.RtxPacketsSent > 0);
            Assert.True(meters.Sum("hpd.rtp.rtx.received") > 0);
        }
        else
        {
            Assert.Equal(0, meters.Sum("hpd.rtp.rtx.sent"));
            Assert.Equal(0, meters.Sum("hpd.rtp.rtx.received"));
        }
    }

    [Fact]
    public void TheUnknownSsrcCounter_HasItsRtpName_AndNoInstrumentKeepsTheOldOne()
    {
        // The rename (design section 11 item 16): the meter is created through a factory that lists what it was asked for.
        var names = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        using var meters = new MetricRecorder();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meters))
            {
                lock (names)
                {
                    names.Add(instrument.Name);
                }
            }
        };
        listener.Start();

        using var sim = new CongestionSimulation(new SimulationOptions { Video = false, MeterFactory = meters });

        lock (names)
        {
            Assert.Contains("hpd.rtp.unknown_ssrc.dropped", names);
            Assert.DoesNotContain(names, static name => name.StartsWith("hpd.webrtc.", StringComparison.Ordinal));
            string[] expected =
            [
                "hpd.rtp.bandwidth.target", "hpd.rtp.bandwidth.pacing", "hpd.rtp.rtt", "hpd.rtp.nack.sent", "hpd.rtp.nack.received", "hpd.rtp.rtx.sent",
                "hpd.rtp.rtx.received", "hpd.rtp.padding.bytes", "hpd.rtp.probe.clusters", "hpd.rtp.feedback.sent", "hpd.rtp.circuit_breaker.tripped"
            ];
            Assert.All(expected, name => Assert.Contains(name, names));
        }
    }
}
