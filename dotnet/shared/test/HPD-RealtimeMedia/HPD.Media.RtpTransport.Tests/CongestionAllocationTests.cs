#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The Release-only allocation gates of the congestion wiring (design section 10: each at most 16 KiB over 3000 packets, with the P6 test-host settle): send
/// with the controller running, the controller's <c>Process</c> with feedback, re-allocation with its delivery, and padding and probe generation. Measured
/// process-wide, so the collection runs alone.
/// </summary>
[Collection(RtpTransportAllocationCollection.Name)]
public sealed class CongestionAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 700;
    private const int Measured = 3000;
    private const int PaddingWarmup = 12_000;

    // The test host allocates results on its own threads for a while after a test starts (the P6 settle of the congestion gates).
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    private static void SpinUntilPath(CountingPath path, long count)
    {
        long started = Environment.TickCount64;
        while (path.Count < count)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The egress loop did not catch up.");
            }
        }
    }

    private static void SpinUntilDelivered(CountingObserver observer, RtpSender sender)
    {
        long started = Environment.TickCount64;
        while (observer.LastBitrate != sender.Allocation?.Bitrate)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The latest allocation was not delivered.");
            }
        }
    }

    private static void SpinUntilParked(RtpTransport transport)
    {
        long started = Environment.TickCount64;
        while (!transport.EgressIdle)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The egress loop did not park.");
            }
        }
    }

    private sealed class CountingObserver : IRtpSenderObserver
    {
        private long allocations;
        private long lastBitrate = -1;

        public long Allocations => Interlocked.Read(ref allocations);

        public long LastBitrate => Interlocked.Read(ref lastBitrate);

        public void SendingStopping()
        {
        }

        public void BitrateAllocated(in RtpSenderAllocation allocation)
        {
            Interlocked.Exchange(ref lastBitrate, allocation.Bitrate);
            Interlocked.Increment(ref allocations);
        }
    }

    private static (RtpTransport Transport, RtpSender Sender, ManualTimeProvider Time, CountingPath Path) AudioTransport(MetricRecorder meters, bool breaker = false)
    {
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            MeterFactory = meters,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) },
            Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = !breaker } }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions()));
        return (transport, sender, time, path);
    }

    private sealed class RecordingFactory(IPacketProtectorFactory inner) : IPacketProtectorFactory
    {
        private readonly List<(PacketProtectionPurpose Purpose, uint Ssrc)> outbound = [];
        private readonly List<(PacketProtectionPurpose Purpose, uint Ssrc)> inbound = [];

        public (PacketProtectionPurpose Purpose, uint Ssrc)[] Inbound
        {
            get
            {
                lock (inbound)
                {
                    return [.. inbound];
                }
            }
        }

        public (PacketProtectionPurpose Purpose, uint Ssrc)[] Outbound
        {
            get
            {
                lock (outbound)
                {
                    return [.. outbound];
                }
            }
        }

        public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc)
        {
            List<(PacketProtectionPurpose Purpose, uint Ssrc)> made = direction == PacketDirection.Outbound ? outbound : inbound;
            lock (made)
            {
                made.Add((purpose, ssrc));
            }

            return inner.Create(purpose, direction, ssrc);
        }
    }

    /// <summary>
    /// A context holds about 130 KiB of scratch space, and the first RTCP report is due at a random time within minutes (RFC 3550 section 6.3.1), so a gate
    /// that ran long enough sometimes met the context's creation inside its window. The egress loop makes the SSRC's RTCP context with its RTP context.
    /// </summary>
    [Fact]
    public async Task FirstPacketOfASsrc_AlsoMakesItsRtcpContext_BeforeAnyReportIsDue()
    {
        (RtpKeying left, _) = Keys.Pair();
        var factory = new RecordingFactory(left.Factory);
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = RtpKeying.Srtp(factory),
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions()));

        await sender.SendAsync(new RtpOutgoingPayload { Payload = new byte[160], Timestamp = 960 });
        SpinUntilPath(path, 1);

        (PacketProtectionPurpose Purpose, uint Ssrc)[] made = factory.Outbound;
        Assert.Contains((PacketProtectionPurpose.Rtp, Wire.LocalSsrc), made);
        Assert.Contains((PacketProtectionPurpose.Rtcp, Wire.LocalSsrc), made);
    }

    /// <summary>
    /// The receive-side twin of the test above: the first authenticated packet of a remote SSRC makes its SRTCP context too, so its first
    /// sender report, due at a random time, does not make one on the receive path in the middle of the media. A forged packet makes none.
    /// </summary>
    [Fact]
    public async Task FirstAuthenticatedPacketOfARemoteSsrc_AlsoMakesItsRtcpContext()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var factory = new RecordingFactory(right.Factory);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new CountingPath(),
            ReadPath = false,
            Keying = RtpKeying.Srtp(factory),
            TimeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch),
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc));

        // A forged packet (not protected with the peer's keys) of another SSRC: refused, and its RTCP context is not kept.
        byte[] forged = Wire.Rtp(0x0BADF00Du, 1, 960, payloadLength: 160);
        transport.ProcessDatagram(forged, forged.Length);
        Assert.DoesNotContain((PacketProtectionPurpose.Rtcp, 0x0BADF00Du), factory.Inbound);

        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        byte[] plain = Wire.Rtp(Wire.LocalSsrc, 100, 960, payloadLength: 160);
        byte[] buffer = new byte[plain.Length + 32];
        plain.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, peer.Protect(buffer, plain.Length, out int length));
        transport.ProcessDatagram(buffer, length);

        Assert.Equal(1, transport.Statistics.ReceivedRtpPackets);
        Assert.Contains((PacketProtectionPurpose.Rtcp, Wire.LocalSsrc), factory.Inbound);
    }

    [ReleaseOnlyFact]
    public async Task SendPath_WithTheControllerRunning_AllocatesNothingPerPacket()
    {
        using var meters = new MetricRecorder(countOnly: true);
        (RtpTransport transport, RtpSender sender, ManualTimeProvider time, CountingPath path) = AudioTransport(meters, breaker: true);
        await using RtpTransport owned = transport;
        ICongestionFeedbackSink sink = transport.CongestionSink!;
        byte[] payload = new byte[160];
        uint timestamp = 0;

        async Task SendBurstAsync(int count)
        {
            long target = path.Count + count;
            for (int i = 0; i < count; i++)
            {
                await sender.SendAsync(new RtpOutgoingPayload { Payload = payload, Timestamp = timestamp += 960 });
                if (i % 5 == 0)
                {
                    // The peer's RTCP, every 100 ms: the breaker's timeout does not run out in the minute of fake time the test takes.
                    sink.OnRtcpReceived(time.GetTimestamp(), 100);

                    // A changing ICE round trip makes the ranked round trip change, so hpd.rtp.rtt is recorded with its source tag.
                    transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(20 + (i % 7)));
                }

                // 20 ms of fake time per packet: the process timer (25 ms) runs about four times in five packets, with the pacer, the allocator and the breaker.
                time.Advance(TimeSpan.FromMilliseconds(20));
                SpinUntilPath(path, target - count + i + 1);
            }
        }

        await SendBurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await SendBurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{recorded} measurements reached the listener. {allocated} bytes over {Measured} packets sent with the controller, the allocator, the breaker and the pacer running.");
        Assert.True(recorded >= Measured / 5 * 0.9, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task ProcessWithFeedback_AllocatesNothingPerReport()
    {
        using var meters = new MetricRecorder(countOnly: true);
        (RtpTransport transport, RtpSender sender, ManualTimeProvider time, CountingPath path) = AudioTransport(meters, breaker: true);
        await using RtpTransport owned = transport;
        ICongestionFeedbackSink sink = transport.CongestionSink!;
        byte[] payload = new byte[160];
        var observations = new FeedbackObservation[5];
        uint timestamp = 0;
        long number = 0;

        async Task BurstAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                long sent = time.GetTimestamp();
                await sender.SendAsync(new RtpOutgoingPayload { Payload = payload, Timestamp = timestamp += 960 });
                SpinUntilPath(path, number + 1);
                observations[i % 5] = new FeedbackObservation { TransportSequence = number, Received = true, ArrivalTicks = sent + TimeSpan.FromMilliseconds(25).Ticks };
                number++;
                time.Advance(TimeSpan.FromMilliseconds(20));
                if (i % 5 == 4)
                {
                    sink.OnRtcpReceived(time.GetTimestamp(), 100);
                    transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(20 + (i % 7)));

                    // A feedback report for the last five packets, as the peer would send it every 100 ms; the process timer then decides with it.
                    sink.OnCongestionFeedback(observations, ObservationMatching.TransportSequence, time.GetTimestamp());
                }
            }
        }

        await BurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await BurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets and {Measured / 5} feedback reports; the controller matched {transport.Controller!.State.FeedbackReports} reports in all.");
        Assert.True(transport.Controller.State.FeedbackReports >= Measured / 5);
        Assert.True(recorded >= Measured / 5 * 0.9, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task Reallocation_AndItsDelivery_AllocateNothing()
    {
        using var meters = new MetricRecorder(countOnly: true);
        (RtpTransport transport, RtpSender sender, ManualTimeProvider time, CountingPath path) = AudioTransport(meters);
        await using RtpTransport owned = transport;
        var observer = new CountingObserver();
        sender.SetObserver(observer);
        ICongestionFeedbackSink sink = transport.CongestionSink!;
        byte[] payload = new byte[160];
        var observations = new FeedbackObservation[5];
        uint timestamp = 0;
        long number = 0;

        async Task BurstAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                // A remote limit that alternates between 20 and 60 kbit/s moves the audio allocation (6 to 64 kbit/s) by more than 5% each time.
                if (i % 10 == 0)
                {
                    sink.OnRemoteBitrateLimit(i % 20 == 0 ? 20_000 : 60_000);
                }

                long sent = time.GetTimestamp();
                await sender.SendAsync(new RtpOutgoingPayload { Payload = payload, Timestamp = timestamp += 960 });
                SpinUntilPath(path, number + 1);
                observations[i % 5] = new FeedbackObservation { TransportSequence = number, Received = true, ArrivalTicks = sent + TimeSpan.FromMilliseconds(25).Ticks };
                number++;
                time.Advance(TimeSpan.FromMilliseconds(25));
                if (i % 5 == 4)
                {
                    // Feedback every five packets keeps the controller out of its feedback-loss decay, so the remote limit alone moves the target.
                    sink.OnCongestionFeedback(observations, ObservationMatching.TransportSequence, time.GetTimestamp());
                }
            }

            SpinUntilParked(transport);
            SpinUntilDelivered(observer, sender);
        }

        await BurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        long callbacksBefore = observer.Allocations;
        await BurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{recorded} measurements; {allocated} bytes over {Measured} allocations; {observer.Allocations - callbacksBefore} callbacks delivered ({observer.Allocations} in all); the allocation is {sender.Allocation?.Bitrate}, the target {transport.Bandwidth.TargetBitrate}.");
        Assert.True(observer.Allocations - callbacksBefore >= 50, $"{observer.Allocations - callbacksBefore} callbacks");
        Assert.True(recorded >= Measured / 10, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task PaddingAndProbeGeneration_AllocatesNothingPerPacket()
    {
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var meters = new MetricRecorder(countOnly: true);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            MeterFactory = meters,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) },
            Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
        });
        RtpSender video = transport.AddSenderForTesting(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = 0x31313131 });
        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = FeedbackKit.Extensions(),
            Senders = [new RtpSenderParameters { Sender = video, Codec = new RtpCodecParameters { PayloadType = 96, MimeType = "video/VP8", ClockRate = 90_000, RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc] }, Mid = "1", Rtx = new RtpRtxParameters(97) }]
        });
        byte[] payload = new byte[1000];

        // The first process tick sets the controller's rates; the test then sets its own, which the controller leaves alone while its own do not change.
        time.Advance(TimeSpan.FromMilliseconds(25));
        transport.Pacer.SetTargetRate(40_000_000);
        for (int i = 0; i < 20; i++)
        {
            await video.SendAsync(new RtpOutgoingPayload { Payload = payload, Timestamp = 3000, Priority = RtpPacketPriority.Video });
        }

        while (path.Count < 20)
        {
            // The bucket was sized for the controller's start rate: fake time refills it for the rest of the stored packets.
            time.Advance(TimeSpan.FromMilliseconds(1));
            SpinUntilParked(transport);
        }

        transport.Pacer.SetPaddingRate(8_000_000);
        long clusterId = 0;

        async Task BurstAsync(int count)
        {
            long target = path.Count + count;
            while (path.Count < target)
            {
                if (clusterId % 4 == 0 && transport.Pacer.PendingClusters == 0)
                {
                    transport.Pacer.AddProbeCluster(new ProbeClusterConfig
                    {
                        Id = (int)++clusterId,
                        TargetBitrate = 4_000_000,
                        TargetDuration = TimeSpan.FromMilliseconds(15),
                        MinPacketDelta = TimeSpan.FromMilliseconds(2),
                        MinPacketCount = 5,
                        MinBytes = 7500
                    });
                }
                else if (transport.Pacer.PendingClusters == 0)
                {
                    clusterId++;
                }

                time.Advance(TimeSpan.FromMilliseconds(2));
                SpinUntilParked(transport);
            }

            await Task.CompletedTask;
        }

        // The controller's send history is sized to the packet rate and grows in steps (an allocation only at growth, design section 4.1): 10 s of this rate
        // (800 packets a second of padding and probes) fill it, so the warm-up covers that.
        await BurstAsync(PaddingWarmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await BurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        RtpTransportStatistics statistics = transport.Statistics;
        output.WriteLine($"{recorded} measurements, {allocated} bytes over {Measured} packets; {statistics.PaddingPacketsSent} padding packets in all, {statistics.ProbeClustersSent} probe clusters.");
        Assert.True(statistics.ProbeClustersSent > 0);
        Assert.True(statistics.PaddingPacketsSent >= Measured);
        Assert.True(recorded >= Measured, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }
}
