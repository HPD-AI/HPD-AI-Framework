#nullable enable

using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>Runs only in Release builds, where async state machines are structs as they are in production.</summary>
public sealed class ReleaseOnlyTheoryAttribute : TheoryAttribute
{
    public ReleaseOnlyTheoryAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}

public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RtpTransportAllocationCollection
{
    public const string Name = "RtpTransportAllocation";
}

/// <summary>
/// The allocation gates of the send and receive paths (design section 3.4: "There is no per-packet allocation"; V1 P8).
/// Measured process-wide, so the collection runs alone; Release only.
/// </summary>
[Collection(RtpTransportAllocationCollection.Name)]
public sealed class AllocationTests(ITestOutputHelper output)
{
    // The windows are process-wide: the test host serializes a batch of results on its own threads about 1.5 s after the
    // first result of the batch (V-S1 P6, backlog 5), which lands inside a window that starts at once.
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    // The retransmission store fills its 512 slots once; the warm-up covers them.
    private const int Warmup = 700;
    private const int Measured = 3000;

    // A gate of 16 KB over 3,000 packets: the test host allocates a few KB of its own while a test runs, and one 24-byte object
    // per packet would be 72 KB.

    // Spinning helpers without closures, so the measurement sees only the transport's allocations.
    private static void SpinUntilSent(CountingPath path, long count)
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

    [ReleaseOnlyFact]
    public async Task SendPath_SteadyAudio_AllocatesNothingPerPacket()
    {
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        var time = TimeProvider.System;
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver));

        // The gate measures the transport's own send path: its burst of thousands of packets a second is no rate the controller's send history, which
        // is sized to the packet rate it sees, is built for, so a counting sink stands in for it. The controller's cost on the send path is gated by
        // CongestionAllocationTests at the rate audio has.
        transport.CongestionSink = new CountingSink();
        byte[] payload = new byte[160];
        uint timestamp = 0;

        async Task SendBurstAsync(int count)
        {
            long target = path.Count + count;
            for (int i = 0; i < count; i++)
            {
                sender.Send(0, new RtpOutgoingPayload
                {
                    Payload = payload,
                    Timestamp = timestamp += 960,
                    Extensions = new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, voice: true) }
                });
                if ((i & 15) == 15)
                {
                    SpinUntilSent(path, target - count + i + 1 - 8);
                }
            }

            SpinUntilSent(path, target);
        }

        await SendBurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await SendBurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets sent through the pacer, the extension writer, SRTP, and the path.");
        Assert.Equal(Warmup + Measured, path.Count);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    /// <summary>Every extension of the registry negotiated: the writer, the stored transport values and the one-pass reader allocate nothing.</summary>
    private static RtpHeaderExtension[] EveryKind() =>
    [
        new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.AudioLevelUri },
        new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri },
        new RtpHeaderExtension { Id = 3, Uri = RtpHeaderExtension.TransportSequenceNumberUri },
        new RtpHeaderExtension { Id = 5, Uri = RtpHeaderExtension.AbsoluteSendTimeUri },
        new RtpHeaderExtension { Id = 6, Uri = RtpHeaderExtension.RidUri },
        new RtpHeaderExtension { Id = 7, Uri = RtpHeaderExtension.RepairedRidUri }
    ];

    [ReleaseOnlyFact]
    public async Task SendPath_WithEveryExtensionNegotiated_AllocatesNothingPerPacket()
    {
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = TimeProvider.System,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        RtpTransportParameters parameters = TransportKit.Parameters(sender, receiver);
        transport.Apply(parameters with { HeaderExtensions = EveryKind() });
        transport.CongestionSink = new CountingSink();       // see SendPath_SteadyAudio: the controller's own gates are CongestionAllocationTests
        byte[] payload = new byte[160];
        uint timestamp = 0;

        async Task SendBurstAsync(int count)
        {
            long target = path.Count + count;
            for (int i = 0; i < count; i++)
            {
                sender.Send(0, new RtpOutgoingPayload
                {
                    Payload = payload,
                    Timestamp = timestamp += 960,
                    Extensions = new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, voice: true) }
                });
                if ((i & 15) == 15)
                {
                    SpinUntilSent(path, target - count + i + 1 - 8);
                }
            }

            SpinUntilSent(path, target);
        }

        await SendBurstAsync(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await SendBurstAsync(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets with every extension negotiated.");
        Assert.Equal(Warmup + Measured, path.Count);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    // Three encodings write their rids and share one turn in the pacer; each has a resend store and a keyframe tally of its own.
    [ReleaseOnlyTheory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task SendPath_SteadyVideo_AllocatesNothingPerPacket(int encodings)
    {
        const int DeepQueue = 512;
        (RtpKeying left, _) = Keys.Pair();
        var path = new CountingPath();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = left,
            TimeProvider = TimeProvider.System,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) },
            Congestion = new RtpCongestionOptions { FixedRate = 1_000_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
            // A small store: every slot has its buffer before the measurement starts.
            VideoRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(3), MaxPackets = 64 }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit
        {
            Kind = RtpMediaKind.Video,
            Ssrc = Wire.LocalSsrc,
            Encodings = encodings == 1 ? [new RtpEncodingParameters()] : [new() { Rid = "q" }, new() { Rid = "h" }, new() { Rid = "f" }]
        });
        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions =
            [
                new RtpHeaderExtension { Id = 3, Uri = RtpHeaderExtension.TransportSequenceNumberUri },
                new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri },
                new RtpHeaderExtension { Id = 6, Uri = RtpHeaderExtension.VideoOrientationUri },
                new RtpHeaderExtension { Id = 7, Uri = RtpHeaderExtension.PlayoutDelayUri },
                new RtpHeaderExtension { Id = 10, Uri = RtpHeaderExtension.RidUri }
            ],
            Senders =
            [
                new RtpSenderParameters
                {
                    Sender = sender,
                    Codec = new RtpCodecParameters { PayloadType = 96, MimeType = "video/VP8", ClockRate = 90_000, RtcpFeedback = [RtpRtcpFeedback.Nack] },
                    Mid = "1"
                }
            ]
        });
        transport.CongestionSink = new CountingSink();       // see SendPath_SteadyAudio
        byte[] payload = new byte[1100];
        uint timestamp = 0;

        void Send(int i) => Assert.True(sender.Send(i % encodings, new RtpOutgoingPayload
        {
            Payload = payload,
            Timestamp = timestamp += 3000,
            Marker = true,
            IsKeyFrame = (i & 63) < 8,
            Priority = RtpPacketPriority.Video,
            Extensions = new RtpExtensionValues
            {
                VideoOrientation = new RtpVideoOrientation(90),
                PlayoutDelay = new RtpPlayoutDelay(TimeSpan.Zero, TimeSpan.FromSeconds(1))
            }
        }) == RtpSendResult.Queued);

        void SendBurst(int count)
        {
            long target = path.Count + count;
            for (int i = 0; i < count; i++)
            {
                Send(i);
                if ((i & 127) == 127)      // bursts the size of a key frame
                {
                    SpinUntilSent(path, target - count + i + 1 - 8);
                }
            }

            SpinUntilSent(path, target);
        }

        // Buffers are made as the queue first gets deeper, and how deep a burst makes it depends on the machine. So a queue
        // comes first that takes more of them than a burst (128 and 8 still queued) and the resend store (64) together.
        path.Hold();
        for (int i = 0; i < DeepQueue; i++)
        {
            Send(i);
        }

        path.Release();
        SpinUntilSent(path, DeepQueue);
        SendBurst(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        SendBurst(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} video packets.");
        Assert.Equal(DeepQueue + Warmup + Measured, path.Count);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    [ReleaseOnlyFact]
    public async Task ReceivePath_WithEveryExtensionOnThePacket_AllocatesNothingPerPacket()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new CountingPath(),
            ReadPath = false,
            Keying = right,
            TimeProvider = TimeProvider.System,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc) with { HeaderExtensions = EveryKind() });

        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            byte[] extension = Wire.OneByteExtension(
                (1, [0x94]),
                (4, Wire.Ascii("0")),
                (3, [(byte)(i >> 8), (byte)i]),
                (5, [0x12, 0x34, 0x56]),
                (6, Wire.Ascii("hq")),
                (7, Wire.Ascii("lq")));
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
                if (packet.Payload.Length != 160 || packet.Extensions.AudioLevel.Level != 20)
                {
                    throw new InvalidOperationException("The packet was not delivered whole.");
                }
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets with six extensions read.");
        Assert.Equal(total, transport.Statistics.ReceivedRtpPackets);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    [ReleaseOnlyFact]
    public async Task ReceivePath_SteadyAudio_AllocatesNothingPerPacket()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var time = TimeProvider.System;
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new CountingPath(),
            ReadPath = false,
            Keying = right,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc));

        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            byte[] plain = Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160, extension: Wire.OneByteExtension((1, [0x94]), (4, Wire.Ascii("0"))));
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
            }
        }

        await ReceiveBurstAsync(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReceiveBurstAsync(Warmup, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets unprotected, routed, and read.");
        Assert.Equal(total, transport.Statistics.ReceivedRtpPackets);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }

    [ReleaseOnlyFact]
    public Task ReceivePath_WithAReaderThatWaits_AllocatesNothingPerPacket() => ReaderThatWaitsAsync(cancelable: false);

    [ReleaseOnlyFact]
    public Task ReceivePath_WithAReaderThatWaitsOnACancelableToken_AllocatesNothingPerPacket() => ReaderThatWaitsAsync(cancelable: true);

    private async Task ReaderThatWaitsAsync(bool cancelable)
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new CountingPath(),
            ReadPath = false,
            Keying = right,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.PeerSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver, peerSsrc: Wire.LocalSsrc));
        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        int total = Warmup + Measured;
        byte[][] datagrams = new byte[total][];
        for (int i = 0; i < total; i++)
        {
            byte[] plain = Wire.Rtp(Wire.LocalSsrc, (ushort)(100 + i), (uint)(i * 960), payloadLength: 160);
            byte[] buffer = new byte[plain.Length + 32];
            plain.CopyTo(buffer, 0);
            Assert.Equal(PacketProtectionStatus.Success, peer.Protect(buffer, plain.Length, out int length));
            datagrams[i] = buffer[..length];
        }

        // A reader that stops with a token, as the audio pipeline's receive loop does, registers it once, not once per wait.
        using var stop = new CancellationTokenSource();
        CancellationToken token = cancelable ? stop.Token : CancellationToken.None;
        long read = 0;
        Task reader = Task.Run(async () =>
        {
            while (await receiver.ReadAsync(token) is { } packet)
            {
                packet.Dispose();
                Interlocked.Increment(ref read);
            }
        });

        void Feed(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                transport.ProcessDatagram(datagrams[i], datagrams[i].Length);
                long started = Environment.TickCount64;
                while (Interlocked.Read(ref read) < i + 1)
                {
                    Thread.Yield();
                    if (Environment.TickCount64 - started > 20000)
                    {
                        throw new TimeoutException("The reader did not catch up.");
                    }
                }
            }
        }

        Feed(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        Feed(Warmup, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets delivered to a waiting reader.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
        receiver.Complete();
        await reader;
    }

    [ReleaseOnlyFact]
    public async Task RtcpReports_AllocateNothingBeyondTheirPacketBuffers()
    {
        // The report of a transport with a sender and a receiver, with the CNAME and the media identifier in its SDES.
        var path = new CountingPath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "alloc",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromSeconds(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver));
        byte[] packet = Wire.Rtp(Wire.PeerSsrc, 1, 960);
        transport.ProcessDatagram(packet, packet.Length);
        sender.Send(0, new RtpOutgoingPayload { Payload = new byte[160], Timestamp = 0 });

        const int Reports = 300;
        void Report(int index)
        {
            long reports = transport.Rtcp.ReportsSent;
            long before = path.Count;

            // RFC 3550 section 6.3.6: when the timer expires the interval is drawn again, so the report can fall later than the
            // interval the timer was set for. The clock moves a second at a time until the timer builds the report: it does so
            // inside Advance, on this thread, so the count says exactly when it happened (an interval is at most 1.5 times the
            // 5 s configured, and a reconsidered one is drawn again from the same range).
            for (int seconds = 0; transport.Rtcp.ReportsSent == reports; seconds++)
            {
                if (seconds > 60)
                {
                    throw new TimeoutException($"Report {index} was not built.");
                }

                time.Advance(TimeSpan.FromSeconds(1));
            }

            // The egress loop sends what the timer queued; it runs on its own thread, so wait for it.
            long started = Environment.TickCount64;
            while (path.Count == before)
            {
                Thread.Yield();
                if (Environment.TickCount64 - started > 20000)
                {
                    throw new TimeoutException($"Report {index} was built but not sent.");
                }
            }
        }

        for (int i = 0; i < 40; i++)
        {
            Report(i);
        }

        GC.Collect();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < Reports; i++)
        {
            Report(i);
        }

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        output.WriteLine($"{allocated} bytes over {Reports} reports built and queued.");
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Reports} reports.");
    }

    [ReleaseOnlyFact]
    public async Task Retransmission_AllocatesNothingPerResentPacket()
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
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver));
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
                sender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = (uint)(i * 960) });
                SpinUntilSent(path, (2L * i) + 1);
                time.Advance(TimeSpan.FromMilliseconds(20));
                transport.ProcessDatagram(nacks[i], nacks[i].Length);
                SpinUntilRetransmitted(transport, i + 1);
            }
        }

        await ResendAsync(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ResendAsync(Warmup, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {Measured} packets sent, NACKed, resent through the pacer, and protected again.");
        Assert.Equal(total, transport.Statistics.RetransmittedPackets);
        Assert.True(allocated <= 16 * 1024, $"{allocated} bytes were allocated over {Measured} packets.");
    }
}

internal static class RtpSenderTesting
{
    public static ushort LastSequence(RtpSender sender) => sender.LastSequenceNumberForTesting;
}
