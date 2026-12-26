#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using HPD.Media.Congestion;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Packets are numbered when they leave the pacer (design V-S4 section 3.2): a dropped media packet leaves a gap at its own place, everything else that
/// is dropped leaves none, a new stream discards what is queued, reports and the resend store count what left, and padding stays out of frames. The
/// tests read what the peer would: plain RTP on the path, each payload tagged.
/// </summary>
public sealed class PacketNumberingTests
{
    private const uint SecondSsrc = 0x22222222;
    private const uint VideoSsrc = 0x31313131;
    private const byte VideoPayloadType = 96;
    private const byte RtxPayloadType = 97;

    private static RtpCodecParameters Video() => new() { PayloadType = VideoPayloadType, MimeType = "video/VP8", ClockRate = 90_000, RtcpFeedback = [RtpRtcpFeedback.Nack] };

    private static RtpTransportOptions Small(RtpTransportOptions options) => options with
    {
        MaxPacketSize = 9000,
        Pacer = new RtpPacerOptions { AudioQueueBytes = 4096, VideoQueueBytes = 4096, RetransmissionQueueBytes = 4096 },
        Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
    };

    private static void Send(RtpSender sender, int tag, int length = 1000, bool marker = false, RtpPacketPriority priority = RtpPacketPriority.Audio, uint? timestamp = null)
    {
        byte[] payload = new byte[length];
        BinaryPrimitives.WriteInt32BigEndian(payload, tag);
        sender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = timestamp ?? (uint)tag * 960, Marker = marker, Priority = priority });
    }

    private static int Tag(byte[] datagram)
    {
        Assert.True(RtpWire.TryParse(datagram, out RtpWireView view));
        return BinaryPrimitives.ReadInt32BigEndian(datagram.AsSpan(view.PayloadOffset, 4));
    }

    private static List<(int Tag, ushort Sequence)> Wired(IEnumerable<byte[]> sent, uint ssrc = Wire.LocalSsrc) =>
        [.. sent.Where(d => !Wire.IsRtcp(d) && Wire.Ssrc(d) == ssrc).Select(static d => (Tag(d), Wire.Sequence(d)))];

    /// <summary>The distances between consecutive numbers on the wire: 1 is no gap, 2 is one packet missing.</summary>
    private static List<int> Steps(List<(int Tag, ushort Sequence)> wired) => [.. wired.Zip(wired.Skip(1), static (a, b) => (int)(ushort)(b.Sequence - a.Sequence))];

    /// <summary>An audio sender whose first packet is held inside the path, so that what is sent next waits in the pacer.</summary>
    private static async Task<(TransportKit Kit, TaskCompletionSource Gate)> HeldAsync(RtpKeying? keying = null)
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath { SendGate = gate.Task };
        TransportKit kit = TransportKit.Create(keying, Small, path);
        Send(kit.Sender, 0);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        return (kit, gate);
    }

    private static async Task<List<(int Tag, ushort Sequence)>> DrainAsync(TransportKit kit, TaskCompletionSource gate, int packets, uint ssrc = Wire.LocalSsrc)
    {
        gate.SetResult();
        await SendPathTests.WaitUntilAsync(() => Wired(kit.Path.Sent, ssrc).Count >= packets);
        await FakePath.SettleAsync();
        return Wired(kit.Path.Sent, ssrc);
    }

    // Rule 1: a dropped new media packet skips one number, at its place ----------------------------------------

    [Fact]
    public async Task TheOldestQueuedPacketDropped_LeavesAGapBeforeTheNextOne()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        for (int tag = 1; tag <= 6; tag++)
        {
            Send(kit.Sender, tag);                                           // four of 1,012 bytes fit: 1 and 2 are dropped
        }

        List<(int Tag, ushort Sequence)> wired = await DrainAsync(kit, gate, 5);

        Assert.Equal([0, 3, 4, 5, 6], wired.Select(static w => w.Tag));
        Assert.Equal([3, 1, 1, 1], Steps(wired));
        Assert.Equal(2, kit.Transport.Statistics.PacerDroppedPackets);
    }

    [Fact]
    public async Task TheNewestPacketRefused_LeavesItsGapAfterTheQueuedOnes_NotBeforeThem()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        Send(kit.Sender, 1);
        Send(kit.Sender, 2);
        Send(kit.Sender, 3, length: 5000);                                   // larger than the whole queue
        Send(kit.Sender, 4);

        List<(int Tag, ushort Sequence)> wired = await DrainAsync(kit, gate, 4);

        Assert.Equal([0, 1, 2, 4], wired.Select(static w => w.Tag));
        Assert.Equal([1, 1, 2], Steps(wired));
    }

    [Fact]
    public async Task ARefusedPacketAsTheLaneIsEmpty_SkipsBeforeTheNextOneQueued()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        Send(kit.Sender, 1, length: 5000);                                   // nothing is queued
        Send(kit.Sender, 2, length: 5000);
        Send(kit.Sender, 3);

        List<(int Tag, ushort Sequence)> wired = await DrainAsync(kit, gate, 2);

        Assert.Equal([0, 3], wired.Select(static w => w.Tag));
        Assert.Equal([3], Steps(wired));
    }

    [Fact]
    public async Task AnOverflowThatEmptiesTheLane_SkipsBeforeThePacketThatCausedIt()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        Send(kit.Sender, 1, length: 100);
        Send(kit.Sender, 2, length: 100);
        Send(kit.Sender, 3, length: 4000);                                   // drops both

        List<(int Tag, ushort Sequence)> wired = await DrainAsync(kit, gate, 2);

        Assert.Equal([0, 3], wired.Select(static w => w.Tag));
        Assert.Equal([3], Steps(wired));
    }

    [Fact]
    public void ADropWhileTheSendLoopHoldsAPacket_SkipsAfterThatPacket_NotBeforeIt()
    {
        var pacer = new RtpPacer(new RtpPacerOptions { VideoQueueBytes = 4096 }, TimeSpan.TicksPerSecond, 100_000_000, 1200);
        static PacerItem Item(uint tag)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(2000);
            buffer[1] = VideoPayloadType;
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4), tag);
            return new PacerItem { Buffer = buffer, Length = 2000, Ssrc = 7, Priority = RtpPacketPriority.Video, Kind = RtpMediaKind.Video };
        }

        pacer.Enqueue(Item(1), 0, out _, out _);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem first, out _));   // in the send loop's hand, not numbered yet
        pacer.Enqueue(Item(2), 0, out _, out _);
        pacer.Enqueue(Item(3), 0, out _, out _);
        pacer.Enqueue(Item(4), 0, out _, out _);                                                // two of 2,000 bytes fit: 2 goes

        Assert.Equal(0, first.Skip);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem third, out _));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(third.Buffer.AsSpan(4)));
        Assert.Equal(1, third.Skip);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem fourth, out _));
        Assert.Equal(0, fourth.Skip);
    }

    [Fact]
    public async Task OneSendersOverflowThatDropsAnothersPacket_SkipsInTheOtherSendersStream()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = SecondSsrc });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = "0" }, new RtpSenderParameters { Sender = second, Codec = Codecs.Opus(), Mid = "1" }]
        });
        Send(second, 100);
        Send(kit.Sender, 1);
        Send(second, 101);
        Send(second, 102);
        Send(second, 103);                                                   // the class is full: the oldest, the second's 100, goes
        Send(second, 104);                                                   // now the oldest is the first sender's 1
        Send(kit.Sender, 2);                                                 // and this one drops 101

        gate.SetResult();
        await SendPathTests.WaitUntilAsync(() => Wired(kit.Path.Sent).Count == 2 && Wired(kit.Path.Sent, SecondSsrc).Count == 3);

        Assert.Equal([0, 2], Wired(kit.Path.Sent).Select(static w => w.Tag));
        Assert.Equal([2], Steps(Wired(kit.Path.Sent)));                            // 1 is missing
        Assert.Equal([102, 103, 104], Wired(kit.Path.Sent, SecondSsrc).Select(static w => w.Tag));
        Assert.Equal([1, 1], Steps(Wired(kit.Path.Sent, SecondSsrc)));             // 100 and 101 were before its first packet on the wire
        Assert.Equal(3, kit.Transport.Statistics.PacerDroppedPackets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADroppedResendOrRtxPacket_SkipsNothing(bool rtx)
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(
            RtpKeying.None, static o => Small(o) with { Congestion = new RtpCongestionOptions { FixedRate = 50_000_000 } }, path, negotiate: false);
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders = [new RtpSenderParameters { Sender = video, Codec = Video(), Mid = "1", Rtx = rtx ? new RtpRtxParameters(RtxPayloadType) : null }]
        });
        for (int tag = 0; tag < 8; tag++)
        {
            Send(video, tag, marker: true, priority: RtpPacketPriority.Video);
            await path.WaitForSentAsync(tag + 1);                                  // four fit the queue: one at a time
        }

        ushort[] sent = [.. Wired(path.Sent, VideoSsrc).Select(static w => w.Sequence)];
        path.SendGate = gate.Task;
        Send(video, 8, marker: true, priority: RtpPacketPriority.Video);     // held in the path: the resends wait
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Video) == 0);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sent)));   // 8 resends of about 1,000 bytes into 4,096

        Assert.True(kit.Transport.Pacer.Dropped(RtpPacketPriority.Retransmission) > 0);
        int queued = kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission);
        Send(video, 9, marker: true, priority: RtpPacketPriority.Video);
        gate.SetResult();
        await path.WaitForSentAsync(9 + queued + 1);
        await FakePath.SettleAsync();

        List<byte[]> media = [.. path.Sent.Where(d => !Wire.IsRtcp(d) && Wire.Ssrc(d) == VideoSsrc && (d[1] & 0x7F) == VideoPayloadType)];
        List<ushort> fresh = [.. media.Select(Wire.Sequence).Distinct()];
        Assert.Equal(10, fresh.Count);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (ushort)(fresh[0] + i)), fresh);
        if (rtx)
        {
            uint rtxSsrc = video.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();
            List<ushort> repair = [.. path.Sent.Where(d => !Wire.IsRtcp(d) && Wire.Ssrc(d) == rtxSsrc).Select(Wire.Sequence)];
            Assert.Equal(queued, repair.Count);
            Assert.Equal(Enumerable.Range(0, queued).Select(i => (ushort)(repair[0] + i)), repair);   // the dropped ones took no RTX number
            Assert.Equal(queued, video.GetStatistics(0).RtxPacketsSent);
        }
    }

    // Losses after the number was taken ------------------------------------------------------------------------

    [Fact]
    public async Task APayloadSentBeforeTheKeys_IsSuppressed_AndTakesNoNumber()
    {
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: path, configure: static o => o with { Keying = null });
        kit.Sender.SetNextSequenceNumberForTesting(100);
        Assert.False(kit.Sender.CanSend);
        Assert.Equal(RtpSendResult.Suppressed, kit.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[20], Timestamp = 960 }));

        (RtpKeying left, _) = Keys.Pair();
        await kit.Transport.UpdateKeyingAsync(left);
        Assert.True(kit.Sender.CanSend);
        Send(kit.Sender, 2);

        Assert.Equal(100, Wire.Sequence((await path.WaitForSentAsync(1))[0]));
        Assert.Equal(1, kit.Sender.GetStatistics(0).PacketsSuppressed);
        Assert.Equal(0, kit.Transport.Statistics.SendDroppedPackets);
    }

    [Fact]
    public async Task APacketThePathRefused_LeavesAGap()
    {
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(RtpKeying.None, path: path);
        Send(kit.Sender, 1);
        await path.WaitForSentAsync(1);
        path.SendFailure = new InvalidOperationException("consent expired");
        Send(kit.Sender, 2);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SendDroppedPackets == 1);
        path.SendFailure = null;
        Send(kit.Sender, 3);
        await path.WaitForSentAsync(2);

        Assert.Equal([2], Steps(Wired(path.Sent)));
    }

    [Fact]
    public async Task APacketProtectionRefused_HasTakenItsNumber()
    {
        (RtpKeying left, _) = Keys.Pair(leftOutboundLifetime: 1);
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(left, path: path);
        Send(kit.Sender, 1);
        await path.WaitForSentAsync(1);
        Send(kit.Sender, 2);                                                 // the key protected its one packet
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SendDroppedPackets == 1);

        Assert.Equal((ushort)(Wire.Sequence(path.Sent[0]) + 1), kit.Sender.LastSequenceNumberForTesting);
    }

    // Losses that never had a number -----------------------------------------------------------------------------

    [Fact]
    public async Task ASuppressedPayload_AndAResendTheBudgetRefuses_SkipNothing()
    {
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(
            RtpKeying.None, static o => o with { Congestion = new RtpCongestionOptions { FixedRate = 8000 } }, path);
        Send(kit.Sender, 1, length: 600);
        await path.WaitForSentAsync(1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, [Wire.Sequence(path.Sent[0])])));
        Assert.Equal(1, kit.Sender.GetStatistics(0).RetransmissionsSkipped);             // 600 bytes do not fit 500 ms of 8 kbit/s

        RtpSendParameters parameters = kit.Sender.GetParameters();
        kit.Sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });
        Send(kit.Sender, 2);
        parameters = kit.Sender.GetParameters();
        kit.Sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = true }] });
        Send(kit.Sender, 3);
        await path.WaitForSentAsync(2);

        Assert.Equal([1], Steps(Wired(path.Sent)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APacketTheSendLoopHoldsAsItsStreamEnds_IsNotNumberedAndNotSent(bool remove)
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        Send(kit.Sender, 1);
        Assert.Equal(PacerOutcome.Released, kit.Transport.Pacer.TryDequeue(kit.Time.GetTimestamp(), out PacerItem held, out var _));   // as the loop takes it
        ushort before = kit.Sender.LastSequenceNumberForTesting;

        if (remove)
        {
            kit.Transport.RemoveSender(kit.Sender);
        }
        else
        {
            kit.Sender.ReplaceSsrc(0, SecondSsrc);
        }

        Assert.False(held.Stream!.TryRelease(ref held, kit.Time.GetTimestamp()));
        Assert.True(remove ? kit.Sender.LastSequenceNumberForTesting == before : kit.Sender.GetStatistics(0).PacketCount == 0);
        RtpPacer.ReturnBuffer(held);
        gate.SetResult();
    }

    [ReleaseOnlyFact]
    public async Task DroppingAndRefusingQueuedPackets_AllocatesNothing()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        var outgoing = new RtpOutgoingPayload { Payload = new byte[1000], Timestamp = 960 };
        var tooLarge = new RtpOutgoingPayload { Payload = new byte[5000], Timestamp = 960 };

        void Overflow(int packets)
        {
            for (int i = 0; i < packets; i++)
            {
                Assert.True(kit.Sender.Send(0, outgoing) == RtpSendResult.Queued);         // the full queue drops its oldest
                Assert.True(kit.Sender.Send(0, tooLarge) == RtpSendResult.Queued);         // and refuses what can never fit
            }
        }

        Overflow(500);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Overflow(2000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(kit.Transport.Statistics.PacerDroppedPackets >= 4000);
        Assert.True(allocated <= 4096, $"{allocated} bytes were allocated over 4000 dropped packets.");
        gate.SetResult();
    }

    // Streams that end ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingTheSsrcOrRemovingTheSender_DiscardsWhatIsQueued_ResendsIncluded_AndStillSendsTheBye(bool remove)
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(RtpKeying.None, Small, path);
        Send(kit.Sender, 0);
        ushort first = Wire.Sequence((await path.WaitForSentAsync(1))[0]);
        path.SendGate = gate.Task;
        Send(kit.Sender, 1);                                                 // held in the path: it goes out
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, [first])));
        Send(kit.Sender, 2);
        Assert.Equal(1, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));

        if (remove)
        {
            kit.Transport.RemoveSender(kit.Sender);
        }
        else
        {
            kit.Sender.ReplaceSsrc(0, SecondSsrc);
        }

        // Discarded at once, not at release: it takes no room and no time in the pacer.
        Assert.Equal((0, 0), (kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio), kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission)));
        if (!remove)
        {
            Send(kit.Sender, 3);
        }

        gate.SetResult();
        await path.WaitForSentAsync(remove ? 3 : 4);
        await FakePath.SettleAsync();

        Assert.Equal([0, 1], Wired(path.Sent).Select(static w => w.Tag));
        Assert.Contains(path.Sent, p => Wire.IsRtcp(p) && SendPathTests.ContainsByeFor(p, Wire.LocalSsrc));
        Assert.Equal(remove ? 0 : 1, Wired(path.Sent, SecondSsrc).Count);
    }

    [Fact]
    public async Task AQueuedPacketAlone_IsEnoughForAByeAndForANewClockRateToGetANewSsrc()
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath { SendGate = gate.Task };
        await using TransportKit kit = TransportKit.Create(RtpKeying.None, path: path);
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = SecondSsrc });
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus() }, new RtpSenderParameters { Sender = second, Codec = Codecs.Opus() }]
        });
        Send(kit.Sender, 0);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        Send(second, 1);                                                     // queued, never numbered

        Assert.Equal(0u, second.GetStatistics(0).PacketCount);
        kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = second, Codec = Codecs.Pcmu() }] });
        Assert.NotEqual(SecondSsrc, second.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        gate.SetResult();
        await path.WaitForSentAsync(2);
        await FakePath.SettleAsync();

        Assert.Empty(Wired(path.Sent, SecondSsrc));
        Assert.Contains(path.Sent, p => Wire.IsRtcp(p) && SendPathTests.ContainsByeFor(p, SecondSsrc));
    }

    // Concurrency ---------------------------------------------------------------------------------------------

    /// <summary>A path slow enough that the queues overflow while the real send loop drains them.</summary>
    private sealed class SlowPath : IDatagramPath
    {
        private readonly ConcurrentQueue<byte[]> sent = new();

        public IReadOnlyList<byte[]> Sent => [.. sent];

        public int SentCount => sent.Count;

        public System.Net.IPEndPoint LocalEndPoint { get; } = new(System.Net.IPAddress.Loopback, 10002);

        public System.Net.IPEndPoint RemoteEndPoint { get; } = new(System.Net.IPAddress.Loopback, 20002);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PathStateChange?>(null);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            sent.Enqueue(payload.ToArray());
            Thread.SpinWait(2000);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SeveralThreadsQueueIntoTwoSenders_EveryNumberOnTheWireMatchesThePayloadsPlaceInItsStream(int seed)
    {
        const int PerSender = 4000;
        var path = new SlowPath();
        var time = TimeProvider.System;
        RtpTransportOptions options = Small(TransportKit.Options(path, time)) with
        {
            Congestion = new RtpCongestionOptions { FixedRate = 1_000_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
        };
        await using RtpTransport transport = RtpTransport.Create(options);
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpSender video = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        RtpSender other = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = SecondSsrc });
        transport.Apply(new RtpTransportParameters
        {
            Senders =
            [
                new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus() },
                new RtpSenderParameters { Sender = other, Codec = Codecs.Opus() },
                new RtpSenderParameters { Sender = video, Codec = Video() }
            ]
        });

        // Two audio senders share a class, so one's overflow drops the other's packets; video has a class of its own. A tag is the packet's place in its
        // sender's stream: two threads share each sender and take turns at tagging and queueing.
        (RtpSender Sender, RtpPacketPriority Priority, uint Ssrc)[] streams =
            [(audio, RtpPacketPriority.Audio, Wire.LocalSsrc), (other, RtpPacketPriority.Audio, SecondSsrc), (video, RtpPacketPriority.Video, VideoSsrc)];
        foreach ((RtpSender sender, RtpPacketPriority priority, uint _) in streams)
        {
            Send(sender, 0, marker: true, priority: priority);
        }

        await SendPathTests.WaitUntilAsync(() => path.SentCount >= 3);
        var turns = streams.Select(static _ => new object()).ToArray();
        var next = new int[streams.Length];
        var threads = new List<Thread>();
        for (int t = 0; t < streams.Length * 2; t++)
        {
            int index = t % streams.Length;
            var random = new Random((seed * 100) + t);
            threads.Add(new Thread(() =>
            {
                for (int i = 0; i < PerSender / 2; i++)
                {
                    // One in fifty is larger than the whole queue and is refused.
                    int length = random.Next(50) == 0 ? 5000 : random.Next(100, 1100);
                    lock (turns[index])
                    {
                        Send(streams[index].Sender, ++next[index], length, marker: i % 3 == 0, priority: streams[index].Priority);
                    }

                    Thread.SpinWait(random.Next(4000));
                }
            }));
        }

        threads.ForEach(static t => t.Start());
        threads.ForEach(static t => t.Join());
        await SendPathTests.WaitUntilAsync(() => streams.All(s => transport.Pacer.QueuedBytesOf(s.Ssrc) == 0), 30_000);

        // A last packet of each stream closes the gaps at its end.
        for (int i = 0; i < streams.Length; i++)
        {
            Send(streams[i].Sender, PerSender + 1, marker: true, priority: streams[i].Priority);
        }

        await SendPathTests.WaitUntilAsync(() => streams.All(s => Wired(path.Sent, s.Ssrc) is [.., var last] && last.Tag == PerSender + 1), 30_000);

        Assert.True(transport.Statistics.PacerDroppedPackets > 0, "Nothing was dropped, so nothing was tested.");
        foreach ((RtpSender sender, RtpPacketPriority _, uint ssrc) in streams)
        {
            List<(int Tag, ushort Sequence)> wired = Wired(path.Sent, ssrc);
            ushort first = wired[0].Sequence;
            Assert.All(wired.Zip(wired.Skip(1)), static pair => Assert.True(pair.Second.Tag > pair.First.Tag, "Packets left out of order."));
            Assert.All(wired, w => Assert.Equal((ushort)(first + w.Tag), w.Sequence));
            Assert.Equal((uint)wired.Count, sender.GetStatistics(0).PacketCount);
        }
    }

    [Fact]
    public async Task ReplacingTheSsrcWhilePacketsAreQueuedAndSent_NeverSendsAPacketOfASsrcAfterItsBye()
    {
        var path = new SlowPath();
        RtpTransportOptions options = Small(TransportKit.Options(path, TimeProvider.System));
        await using RtpTransport transport = RtpTransport.Create(options);
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus() }] });
        var stop = false;
        var writer = new Thread(() =>
        {
            for (int tag = 0; !Volatile.Read(ref stop); tag++)
            {
                Send(audio, tag, length: 200);
                Thread.SpinWait(1000);
            }
        });
        writer.Start();
        for (int i = 0; i < 100; i++)
        {
            int before = path.SentCount;
            await SendPathTests.WaitUntilAsync(() => path.SentCount > before + 3);
            audio.ReplaceSsrc(0);
        }

        Volatile.Write(ref stop, true);
        writer.Join();
        await SendPathTests.WaitUntilAsync(() => transport.Pacer.QueuedBytes(RtpPacketPriority.Audio) == 0);
        await FakePath.SettleAsync();

        var ended = new HashSet<uint>();
        var last = new Dictionary<uint, ushort>();
        int byes = 0;
        foreach (byte[] datagram in path.Sent)
        {
            if (Wire.IsRtcp(datagram))
            {
                foreach (uint ssrc in last.Keys.Where(s => !ended.Contains(s) && SendPathTests.ContainsByeFor(datagram, s)).ToList())
                {
                    ended.Add(ssrc);
                    byes++;
                }

                continue;
            }

            uint from = Wire.Ssrc(datagram);
            Assert.DoesNotContain(from, ended);
            if (last.TryGetValue(from, out ushort previous))
            {
                Assert.InRange((int)(ushort)(Wire.Sequence(datagram) - previous), 1, 0x3FFF);
            }

            last[from] = Wire.Sequence(datagram);
        }

        Assert.True(byes >= 50, $"Only {byes} streams ended with a BYE.");
    }

    // Rollover -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SkipsAcrossTheRollover_AreAuthenticatedByThePeer_AndAResendFromBeforeItToo()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var gate = new TaskCompletionSource();
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(left, Small, path);
        await using TransportKit peer = TransportKit.Create(right, ssrc: Wire.PeerSsrc, negotiate: false);
        peer.Transport.Apply(TransportKit.Parameters(peer.Sender, peer.Receiver, peerSsrc: Wire.LocalSsrc));
        kit.Sender.SetNextSequenceNumberForTesting(0xFFFD);
        Send(kit.Sender, 0);
        await path.WaitForSentAsync(1);
        path.SendGate = gate.Task;
        Send(kit.Sender, 1);                                                 // 0xFFFE, held in the path
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        for (int tag = 2; tag <= 9; tag++)
        {
            Send(kit.Sender, tag);                                           // 2 to 5 are dropped: 0xFFFF to 0x0002 are skipped
        }

        gate.SetResult();
        IReadOnlyList<byte[]> sent = await path.WaitForSentAsync(6);
        Assert.Equal([0xFFFD, 0xFFFE, 0x0003, 0x0004, 0x0005, 0x0006], sent.Select(static d => (int)Wire.Sequence(d)));
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(RetransmissionTests.NackFromPeer(right, 0xFFFE));
        sent = await path.WaitForSentAsync(7);

        Assert.Equal(sent[1], sent[6]);
        foreach (byte[] datagram in sent.Take(6))
        {
            peer.Process(datagram);
        }

        Assert.Equal(6, peer.Receiver.Statistics.PacketsReceived);
        Assert.Equal(0, peer.Transport.Statistics.RejectedSrtpPackets);
    }

    // What left, not what was queued ---------------------------------------------------------------------------

    [Fact]
    public async Task TheResendStoresAge_CountsFromSending_SoAPacketThatWaitedInThePacerIsResent()
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath { SendGate = gate.Task };
        await using TransportKit kit = TransportKit.Create(
            RtpKeying.None, static o => o with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 64 } }, path);
        Send(kit.Sender, 0);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        Send(kit.Sender, 1);
        kit.Time.Advance(TimeSpan.FromSeconds(1.5));
        gate.SetResult();
        ushort late = Wire.Sequence((await path.WaitForSentAsync(2))[1]);
        kit.Time.Advance(TimeSpan.FromMilliseconds(500));

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, [late])));

        await SendPathTests.WaitUntilAsync(() => Wired(path.Sent).Count(w => w.Sequence == late) == 2);
    }

    [Fact]
    public async Task TheSendersCounts_AreOfWhatLeft()
    {
        (TransportKit kit, TaskCompletionSource gate) = await HeldAsync();
        await using TransportKit _ = kit;
        for (int tag = 1; tag <= 6; tag++)
        {
            Send(kit.Sender, tag);
        }

        Assert.Equal((1u, 1000u, 0u), (kit.Sender.GetStatistics(0).PacketCount, kit.Sender.GetStatistics(0).OctetCount, kit.Sender.GetStatistics(0).LastRtpTimestamp));
        await DrainAsync(kit, gate, 5);

        Assert.Equal((5u, 5000u, 6u * 960), (kit.Sender.GetStatistics(0).PacketCount, kit.Sender.GetStatistics(0).OctetCount, kit.Sender.GetStatistics(0).LastRtpTimestamp));
    }

    // Padding and probes between frames ------------------------------------------------------------------------

    private static (TransportKit Kit, RtpSender Video) VideoKit(bool rtx)
    {
        var path = new FakePath();
        TransportKit kit = TransportKit.Create(RtpKeying.None, // A fixed rate: the controller asks for no probes and no padding of its own.
            static o => o with { Congestion = new RtpCongestionOptions { FixedRate = 50_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } } }, path, negotiate: false);
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = video, Codec = Video(), Rtx = rtx ? new RtpRtxParameters(RtxPayloadType) : null }] });
        return (kit, video);
    }

    private static bool CanPad(TransportKit kit, RtpSender video)
    {
        if (!video.TryCreatePadding(100, 0, kit.Transport.RtxSlab, kit.Time.GetTimestamp(), out PacerItem item))
        {
            return false;
        }

        kit.Transport.RtxSlab.Return(item.Buffer);
        return true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutRtx_PaddingWaitsForMediaAndGoesAfterAMarker_NeverInsideAFrame(bool rtx)
    {
        (TransportKit kit, RtpSender video) = VideoKit(rtx);
        await using TransportKit _ = kit;

        // Nothing, RTX padding included, goes out for a sender that has sent no media (design V-S5 section 4.2).
        Assert.False(CanPad(kit, video));

        Send(video, 1, priority: RtpPacketPriority.Video, timestamp: 3000);
        await kit.Path.WaitForSentAsync(1);
        Assert.Equal(rtx, CanPad(kit, video));                                     // RTX padding is on a stream of its own

        Send(video, 2, priority: RtpPacketPriority.Video, timestamp: 3000);
        await kit.Path.WaitForSentAsync(2);
        Assert.Equal(rtx, CanPad(kit, video));

        Send(video, 3, marker: true, priority: RtpPacketPriority.Video, timestamp: 3000);
        await kit.Path.WaitForSentAsync(3);
        Assert.True(CanPad(kit, video));
    }

    private static ProbeClusterConfig Cluster() => new()
    {
        Id = 1,
        TargetBitrate = 1_000_000,
        TargetDuration = TimeSpan.FromMilliseconds(15),
        MinPacketDelta = TimeSpan.FromMilliseconds(2),
        MinPacketCount = 5,
        MinBytes = 1000
    };

    [Fact]
    public async Task WithoutRtx_AProbeClusterWaitsForTheEndOfTheFrame_DoesNotAge_AndCompletes()
    {
        (TransportKit kit, RtpSender video) = VideoKit(rtx: false);
        await using TransportKit _ = kit;
        Send(video, 1, priority: RtpPacketPriority.Video, timestamp: 3000);
        await kit.Path.WaitForSentAsync(1);

        kit.Transport.Pacer.AddProbeCluster(Cluster());
        kit.Time.Advance(TimeSpan.FromSeconds(1));                                 // far past the lateness that discards a started cluster
        Send(video, 2, priority: RtpPacketPriority.Video, timestamp: 3000);    // the cluster holds no media
        await kit.Path.WaitForSentAsync(2);
        Assert.Equal(1, kit.Transport.Pacer.PendingClusters);
        Assert.Equal(0, kit.Transport.Statistics.PaddingPacketsSent);

        Send(video, 3, marker: true, priority: RtpPacketPriority.Video, timestamp: 3000);
        for (int step = 0; step < 200 && kit.Transport.Pacer.PendingClusters > 0; step++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(2));
        }

        Assert.Equal(0, kit.Transport.Pacer.PendingClusters);
        Assert.Equal(0, kit.Transport.Pacer.ClustersDiscarded);
        List<byte[]> media = [.. kit.Path.Sent.Where(static d => !Wire.IsRtcp(d))];
        Assert.True(media.Count >= 8);
        Assert.All(media.Take(3), static d => Assert.Equal(0, d[0] & 0x20));       // the frame whole,
        Assert.All(media.Skip(3), static d => Assert.Equal(0x20, d[0] & 0x20));    // then the probe
        Assert.Equal(Enumerable.Range(0, media.Count).Select(i => (ushort)(Wire.Sequence(media[0]) + i)), media.Select(Wire.Sequence));
    }
}
