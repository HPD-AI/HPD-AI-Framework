#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>A sink that only counts: it allocates nothing, so a measurement sees the transport's allocations alone.</summary>
internal sealed class CountingSink : ICongestionFeedbackSink
{
    private long sent;
    private long observations;
    private long feedback;
    private long other;

    public long Sent => Interlocked.Read(ref sent);

    public long Observations => Interlocked.Read(ref observations);

    public long Feedback => Interlocked.Read(ref feedback);

    public long Other => Interlocked.Read(ref other);

    public void OnPacketSent(in SentPacket packet) => Interlocked.Increment(ref sent);

    public void OnPacketNotSent(long transportSequence) => Interlocked.Increment(ref other);

    public void OnCongestionFeedback(ReadOnlySpan<FeedbackObservation> observations, ObservationMatching matching, long feedbackTicks)
    {
        Interlocked.Increment(ref feedback);
        Interlocked.Add(ref this.observations, observations.Length);
    }

    public void OnLossReport(in LossObservation report) => Interlocked.Increment(ref other);

    public void OnReportBlock(in ReportBlockObservation block) => Interlocked.Increment(ref other);

    public void OnRemoteBitrateLimit(long bitsPerSecond) => Interlocked.Increment(ref other);

    public void OnRoundTripTime(TimeSpan roundTrip) => Interlocked.Increment(ref other);

    public void OnRtcpReceived(long ticks, int sizeBytes) => Interlocked.Increment(ref other);
}

/// <summary>
/// The Release-only allocation gates of the feedback paths (design section 10: each at most 16 KiB over 3000 packets): the send path with
/// the sequencer and the absolute send time, the receive path with the arrival record and the feedback build, the feedback parse, and the
/// extended reports. Measured process-wide, so the collection runs alone.
/// </summary>
[Collection(RtpTransportAllocationCollection.Name)]
public sealed class FeedbackAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 700;
    private const int Measured = 3000;

    // The test host allocates results on its own threads for a while after a test starts (the P6 settle of the congestion gates).
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    // Spinning helpers without closures, so the measurement sees only the transport's allocations.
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

    private static void SpinUntilSink(CountingSink sink, long count)
    {
        long started = Environment.TickCount64;
        while (sink.Sent < count)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The sink did not hear every packet.");
            }
        }
    }

    private static void SpinUntilFeedbackOut(RtpTransport transport, CountingPath path)
    {
        long started = Environment.TickCount64;
        while (path.Count < transport.Statistics.FeedbackPacketsSent)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The feedback was not sent.");
            }
        }
    }

    [ReleaseOnlyFact]
    public async Task SendPath_WithTheSequencerTheAbsoluteSendTimeAndASink_AllocatesNothingPerPacket()
    {
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        var sink = new CountingSink();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = TimeProvider.System,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        transport.CongestionSink = sink;
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(absoluteSendTime: true)));
        byte[] payload = new byte[160];
        uint timestamp = 0;

        async Task SendBurstAsync(int count)
        {
            long target = path.Count + count;
            for (int i = 0; i < count; i++)
            {
                sender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = timestamp += 960 });
                if ((i & 15) == 15)
                {
                    SpinUntilPath(path, target - count + i + 1 - 8);
                }
            }

            SpinUntilPath(path, target);
        }

        await SendBurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await SendBurstAsync(Measured);
        SpinUntilSink(sink, Warmup + Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets numbered, stamped with the send time, protected, sent and reported to a sink.");
        Assert.Equal(Warmup + Measured, sink.Sent);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    [ReleaseOnlyFact]
    public async Task ReceivePath_WithTheArrivalRecordAndTheFeedbackBuilt_AllocatesNothingPerPacket()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var meters = new MetricRecorder(countOnly: true);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            MeterFactory = meters,
            Path = path,
            ReadPath = false,
            Keying = right,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(), peerSsrc: Wire.LocalSsrc));

        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            byte[] extension = Wire.OneByteExtension((FeedbackKit.SequenceId, [(byte)(i >> 8), (byte)i]));
            byte[] plain = Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160, extension: extension);
            byte[] buffer = new byte[plain.Length + 32];
            plain.CopyTo(buffer, 0);
            Assert.Equal(PacketProtectionStatus.Success, peer.Protect(buffer, plain.Length, out int length));
            datagrams[i] = buffer[..length];
        }

        using var timeout = new CancellationTokenSource(30000);
        async Task ReceiveBurstAsync(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                transport.ProcessDatagram(datagrams[i], datagrams[i].Length);
                using RtpIncomingPacket packet = (await receiver.ReadAsync(timeout.Token))!.Value;
                if (packet.Payload.Length != 160)
                {
                    throw new InvalidOperationException("The payload was not delivered whole.");
                }

                if (i % 5 == 4)
                {
                    // 5 packets per 50 ms: the feedback interval fires, builds a report, and queues it for the egress loop.
                    time.Advance(TimeSpan.FromMilliseconds(50));

                    // Fake time lets the test queue reports far faster than a path takes them. The slab makes a buffer for each one in flight
                    // at once, so a burst would be measured as growth; a real transport sends a report every 50 ms. Wait for the egress loop.
                    SpinUntilFeedbackOut(transport, path);
                }
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        SpinUntilFeedbackOut(transport, path);
        await Task.Delay(HostResultBatchSettle);
        long reportsBefore = transport.Statistics.FeedbackPacketsSent;
        int slabBefore = transport.FeedbackBuffersCreated;
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        SpinUntilFeedbackOut(transport, path);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;
        long reports = transport.Statistics.FeedbackPacketsSent - reportsBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets recorded, with {reports} feedback reports built, queued, protected and sent; slab buffers made during it: {transport.FeedbackBuffersCreated - slabBefore}.");
        Assert.Equal(total, transport.Statistics.ReceivedRtpPackets);
        Assert.True(reports >= Measured / 5 * 0.8, $"{reports} reports.");
        Assert.True(recorded >= Measured / 5 * 0.8, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task ReceivePath_WithTheReceiveSideEstimateAndRembBuilt_AllocatesNothingPerPacket()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var meters = new MetricRecorder(countOnly: true);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            MeterFactory = meters,
            Path = path,
            ReadPath = false,
            Keying = right,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(
            sender, receiver, [RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate], FeedbackKit.Extensions(v1: false, absoluteSendTime: true), peerSsrc: Wire.LocalSsrc));

        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            // Sent 8 ms apart and received 10 ms apart for a while, so the estimate overloads and the value falls; then level.
            long sentMicroseconds = (i < total / 2 ? i * 8_000L : (total / 2 * 8_000L) + ((i - (total / 2)) * 10_000L));
            uint units = (uint)((sentMicroseconds << 18) / 1_000_000 & 0xFF_FFFF);
            byte[] extension = Wire.OneByteExtension((FeedbackKit.AbsoluteSendTimeId, [(byte)(units >> 16), (byte)(units >> 8), (byte)units]));
            byte[] plain = Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160, extension: extension);
            byte[] buffer = new byte[plain.Length + 32];
            plain.CopyTo(buffer, 0);
            Assert.Equal(PacketProtectionStatus.Success, peer.Protect(buffer, plain.Length, out int length));
            datagrams[i] = buffer[..length];
        }

        using var timeout = new CancellationTokenSource(30000);
        async Task ReceiveBurstAsync(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(10));
                transport.ProcessDatagram(datagrams[i], datagrams[i].Length);
                using RtpIncomingPacket packet = (await receiver.ReadAsync(timeout.Token))!.Value;
                if (i % 5 == 4)
                {
                    SpinUntilFeedbackOut(transport, path);
                }
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        SpinUntilFeedbackOut(transport, path);
        await Task.Delay(HostResultBatchSettle);
        long reportsBefore = transport.Statistics.FeedbackPacketsSent;
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        SpinUntilFeedbackOut(transport, path);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long reports = transport.Statistics.FeedbackPacketsSent - reportsBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets estimated, with {reports} REMB packets built, queued, protected and sent.");
        Assert.NotNull(transport.Statistics.ReceiveBandwidthEstimate);
        Assert.True(reports >= Measured / 20 * 0.8, $"{reports} REMB packets.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    [ReleaseOnlyFact]
    public Task FeedbackParse_TransportCc_AllocatesNothingPerReport() => ParseAsync(ccfb: false);

    [ReleaseOnlyFact]
    public Task FeedbackParse_Rfc8888_AllocatesNothingPerReport() => ParseAsync(ccfb: true);

    private async Task ParseAsync(bool ccfb)
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var path = new CountingPath();
        var sink = new CountingSink();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        transport.CongestionSink = sink;
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(ccfb
            ? FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.CongestionControlFeedback], FeedbackKit.Extensions(v1: false))
            : FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions()));
        sender.SetNextSequenceNumberForTesting(1);
        for (int i = 0; i < 40; i++)
        {
            sender.Send(0, new RtpOutgoingPayload { Payload = new byte[20], Timestamp = (uint)(i * 960) });
        }

        SpinUntilPath(path, 40);

        // 40 numbers reported by a mix of received, lost and large-delta statuses (transport-cc), or by one block of 40 metrics (RFC 8888).
        var statuses = new (bool Received, int Delta)[40];
        var metrics = new RtcpCongestionControlMetric[40];
        for (int i = 0; i < 40; i++)
        {
            bool received = i % 7 != 3;
            statuses[i] = (received, i % 5 == 0 ? 400 : 20);
            metrics[i] = received ? RtcpCongestionControlMetric.ReceivedPacket(40 - i) : RtcpCongestionControlMetric.NotReceived;
        }

        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            byte[] feedback = ccfb
                ? FeedbackWire.Ccfb(Wire.PeerSsrc, (uint)(0x0010_0000 + (i * 3277)), (Wire.LocalSsrc, (ushort)1, metrics))
                : FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, (uint)(100 + (i / 10)), (byte)i, statuses);
            datagrams[i] = RetransmissionTests.Protect(right, 0x66666666, Wire.Join(Wire.ReceiverReport(0x66666666), feedback));
        }

        void Feed(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                transport.ProcessDatagram(datagrams[i], datagrams[i].Length);
            }
        }

        Feed(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Feed(Warmup, Measured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        output.WriteLine($"{allocated} bytes over {Measured} {(ccfb ? "RFC 8888" : "transport-cc")} reports of 40 packets unprotected, parsed and given to a sink.");
        Assert.Equal(total, sink.Feedback);
        Assert.True(sink.Observations >= total * 40L);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} reports.");
    }

    [ReleaseOnlyFact]
    public async Task ExtendedReports_RrtrAndDlrr_AllocateNothingBeyondTheirPacketBuffers()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromSeconds(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(FeedbackKit.Parameters(sender, receiver, [RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(), peerSsrc: Wire.PeerSsrc));

        // A receive-only leg: the peer's RTP is heard, nothing is sent, so every report carries an RRTR; the peer's RRTR is answered with
        // a DLRR, and its DLRR gives the round trip.
        IPacketProtector peer = right.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.PeerSsrc);
        byte[] plain = Wire.Rtp(Wire.PeerSsrc, 1, 960);
        byte[] rtp = new byte[plain.Length + 32];
        plain.CopyTo(rtp, 0);
        Assert.Equal(PacketProtectionStatus.Success, peer.Protect(rtp, plain.Length, out int rtpLength));
        transport.ProcessDatagram(rtp, rtpLength);

        int total = 40 + 300;
        byte[][] datagrams = new byte[total][];
        byte[] xrBuffer = new byte[64];
        for (int i = 0; i < total; i++)
        {
            Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportWriter.TryWrite(
                new RtcpExtendedReport
                {
                    SenderSsrc = Wire.PeerSsrc,
                    HasReceiverReferenceTime = true,
                    ReceiverReferenceNtpTimestamp = 0xE1A2B3C4_80000000ul + (ulong)i,
                    DelaySinceLastReceiverReports = new[] { new RtcpDlrrSubBlock { Ssrc = Wire.LocalSsrc, LastReceiverReport = (uint)i, DelaySinceLastReceiverReport = 100 } }
                },
                xrBuffer,
                out int written));
            datagrams[i] = RetransmissionTests.Protect(right, Wire.PeerSsrc, Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), xrBuffer[..written]));
        }

        void Cycle(int index)
        {
            long reports = transport.Rtcp.ReportsSent;
            long before = path.Count;
            transport.ProcessDatagram(datagrams[index], datagrams[index].Length);
            for (int seconds = 0; transport.Rtcp.ReportsSent == reports; seconds++)
            {
                if (seconds > 60)
                {
                    throw new TimeoutException($"Report {index} was not built.");
                }

                time.Advance(TimeSpan.FromSeconds(1));
            }

            SpinUntilPath(path, before + 1);
        }

        for (int i = 0; i < 40; i++)
        {
            Cycle(i);
        }

        // The reports are built and the peer's XR parsed on this thread (the timer fires inside Advance); the egress loop's own work
        // (protection and the path) is the send path's gate, so this one counts this thread.
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 40; i < total; i++)
        {
            Cycle(i);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        output.WriteLine($"{allocated} bytes over {total - 40} reports with an RRTR and a DLRR, and the peer's XR parsed.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {total - 40} reports.");
    }
}
