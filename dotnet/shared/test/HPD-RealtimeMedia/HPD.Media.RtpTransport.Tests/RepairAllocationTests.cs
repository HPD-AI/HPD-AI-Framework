#nullable enable

using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The Release-only allocation gates of the repair paths (design section 10, each at most 16 KiB over 3000 packets, with the P6 test-host settle): RTX
/// send, RTX receive, and NACK generation under 5% loss. Measured process-wide, so the collection runs alone.
/// </summary>
[Collection(RtpTransportAllocationCollection.Name)]
public sealed class RepairAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 700;
    private const int Measured = 3000;
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    private static void SpinUntil(CountingPath path, long count)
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

    private static void SpinUntilRetransmitted(RtpTransport transport, long count)
    {
        long started = Environment.TickCount64;
        while (transport.RetransmittedCount < count)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The egress loop did not catch up.");
            }
        }
    }

    /// <summary>
    /// Waits until the egress loop has taken every feedback buffer: the slab grows only when buffers wait for a slow egress loop, and a burst that does would
    /// be a one-time growth of the slab inside the window, not an allocation per packet.
    /// </summary>
    private static void SpinUntilDrained(RtpTransport transport)
    {
        long started = Environment.TickCount64;
        while (transport.FeedbackBuffersOutstanding != 0)
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The egress loop did not take the feedback.");
            }
        }
    }

    /// <summary>Waits until the path has not taken a packet for a few milliseconds: what the last datagrams caused has been sent.</summary>
    private static void SpinUntilQuiet(CountingPath path)
    {
        long last = path.Count;
        long quietSince = Environment.TickCount64;
        long started = quietSince;
        while (Environment.TickCount64 - quietSince < 20)
        {
            Thread.Yield();
            long now = path.Count;
            if (now != last)
            {
                last = now;
                quietSince = Environment.TickCount64;
            }

            if (Environment.TickCount64 - started > 20000)
            {
                throw new TimeoutException("The path did not go quiet.");
            }
        }
    }

    [ReleaseOnlyFact]
    public async Task RtxSend_AllocatesNothingPerResentPacket()
    {
        await Task.Delay(HostResultBatchSettle);
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var meters = new MetricRecorder(countOnly: true);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            MeterFactory = meters,
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver) with
        {
            Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus(), AuxiliaryCodecs = [Codecs.TelephoneEvent()], Mid = "0", Rtx = new RtpRtxParameters(RepairKit.RtxPayloadType) }]
        });
        byte[] payload = new byte[160];
        int total = Warmup + Measured;
        sender.SetNextSequenceNumberForTesting(1);
        byte[][] nacks = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            nacks[i] = RetransmissionTests.NackFromPeer(right, (ushort)(1 + i));
        }

        async Task ResendAsync(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                await sender.SendAsync(new RtpOutgoingPayload { Payload = payload, Timestamp = (uint)(i * 960) });
                SpinUntil(path, (2L * i) + 1);
                time.Advance(TimeSpan.FromMilliseconds(20));
                transport.ProcessDatagram(nacks[i], nacks[i].Length);
                SpinUntilRetransmitted(transport, i + 1);
            }
        }

        await ResendAsync(0, Warmup);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ResendAsync(Warmup, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets sent, NACKed, wrapped in RTX, numbered, and protected on the RTX SSRC.");
        Assert.Equal(total, transport.Statistics.RetransmittedPackets);
        Assert.Equal(total, sender.Statistics.RtxPacketsSent);
        Assert.True(recorded >= Measured / 10, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task RtxReceive_WithNackGeneration_AllocatesNothingPerPacket()
    {
        await Task.Delay(HostResultBatchSettle);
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
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc) with
        {
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = receiver,
                    Codecs = [Codecs.Opus(), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.LocalSsrc, RepairKit.RtxPeerSsrc)]
                }
            ]
        });

        // The peer's stream, protected in order: every tenth packet is lost on the way, and its RTX packet follows the next media packet.
        IPacketProtector media = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        IPacketProtector rtx = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, RepairKit.RtxPeerSsrc);
        int total = Warmup + Measured;
        byte[][] mediaDatagrams = new byte[total][];
        byte[][] rtxDatagrams = new byte[total][];
        ushort rtxSequence = 7000;
        for (int i = 0; i < total; i++)
        {
            byte[] plain = Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160);
            mediaDatagrams[i] = Protect(media, plain);
            if (i % 10 == 5)
            {
                rtxDatagrams[i] = Protect(rtx, RepairKit.Rtx((ushort)(100 + i), rtxSequence++, (uint)(i * 960), new byte[160]));
            }
        }

        using var timeout = new CancellationTokenSource(60000);
        async Task ReceiveBurstAsync(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(20));
                if (i % 10 != 5)
                {
                    transport.ProcessDatagram(mediaDatagrams[i], mediaDatagrams[i].Length);
                    using RtpIncomingPacket packet = (await receiver.ReadAsync(timeout.Token))!.Value;
                }

                if (i % 10 == 6)
                {
                    // The retransmission of the packet lost one before arrives a packet later.
                    int lost = i - 1;
                    transport.ProcessDatagram(rtxDatagrams[lost], rtxDatagrams[lost].Length);
                    using RtpIncomingPacket recovered = (await receiver.ReadAsync(timeout.Token))!.Value;
                    if (!recovered.IsRecovered)
                    {
                        throw new InvalidOperationException("The packet was not recovered.");
                    }
                }

                SpinUntilDrained(transport);
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        SpinUntilQuiet(path);
        GC.Collect();
        int slabBefore = transport.FeedbackBuffersCreated;
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        SpinUntilQuiet(path);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets with {Measured / 10} recovered through RTX and {receiver.Statistics.NacksSent} NACKs sent; feedback buffers {slabBefore} -> {transport.FeedbackBuffersCreated}.");
        Assert.True(receiver.Statistics.RecoveredPackets >= (Warmup + Measured) / 10 - 2);
        Assert.True(receiver.Statistics.NacksSent > 0);
        Assert.True(recorded >= Measured / 10, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    [ReleaseOnlyFact]
    public async Task NackGeneration_Under5PercentLoss_AllocatesNothingPerPacket()
    {
        await Task.Delay(HostResultBatchSettle);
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
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc));

        IPacketProtector media = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        bool[] lost = new bool[total];
        var random = new Random(5);
        for (int i = 0; i < total; i++)
        {
            lost[i] = i > 0 && random.NextDouble() < 0.05;
            datagrams[i] = Protect(media, Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160));
        }

        using var timeout = new CancellationTokenSource(60000);
        async Task ReceiveBurstAsync(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(20));
                if (!lost[i])
                {
                    transport.ProcessDatagram(datagrams[i], datagrams[i].Length);
                    using RtpIncomingPacket packet = (await receiver.ReadAsync(timeout.Token))!.Value;
                }

                SpinUntilDrained(transport);
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        SpinUntilQuiet(path);
        GC.Collect();
        long recordedBefore = meters.Measurements;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        SpinUntilQuiet(path);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        long recorded = meters.Measurements - recordedBefore;

        output.WriteLine($"{allocated} bytes over {Measured} packets at 5% loss: {receiver.Statistics.NacksSent} NACKs sent, {receiver.Statistics.NackRequests} requests.");
        Assert.True(receiver.Statistics.NacksSent > 50);
        Assert.True(recorded >= Measured / 10, $"{recorded} measurements reached the listener: the metric path was not exercised.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets, with a listener on every instrument.");
    }

    private static byte[] Protect(IPacketProtector protector, byte[] plain)
    {
        byte[] buffer = new byte[plain.Length + 32];
        plain.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, plain.Length, out int length));
        return buffer[..length];
    }
}
