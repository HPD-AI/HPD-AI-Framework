#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// A sender with several encodings (design V-S6 section 3.1): each is a stream of its own on the wire (RFC 8853 section 5.2), with its own SSRC,
/// numbering, repair, reports and key frame requests; the sender has one RTP timeline and one turn in the pacer.
/// </summary>
public sealed class SimulcastTests
{
    private const byte VideoPayloadType = 96;
    private const byte RtxPayloadType = 97;
    private const int MidId = 4;
    private const int RidId = 10;
    private const int RepairedRidId = 11;

    private static readonly string[] Rids = ["q", "h", "f"];

    private static RtpCodecParameters Vp8() => new()
    {
        PayloadType = VideoPayloadType,
        MimeType = "video/VP8",
        ClockRate = 90_000,
        RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest]
    };

    private static RtpHeaderExtension[] Extensions() =>
    [
        new RtpHeaderExtension { Id = MidId, Uri = RtpHeaderExtension.MidUri },
        new RtpHeaderExtension { Id = RidId, Uri = RtpHeaderExtension.RidUri },
        new RtpHeaderExtension { Id = RepairedRidId, Uri = RtpHeaderExtension.RepairedRidUri }
    ];

    private static RtpSender AddSimulcast(RtpTransport transport, int count = 3, IRtpSenderClock? clock = null) => transport.AddSender(new RtpSenderInit
    {
        Kind = RtpMediaKind.Video,
        Clock = clock,
        Encodings = count == 1 ? [new RtpEncodingParameters()] : [.. Rids.Take(count).Select(static rid => new RtpEncodingParameters { Rid = rid })]
    });

    private static RtpSenderParameters Negotiated(RtpSender sender, bool rtx = true, string mid = "1") =>
        new() { Sender = sender, Codec = Vp8(), Mid = mid, Rtx = rtx ? new RtpRtxParameters(RtxPayloadType) : null };

    private sealed class Observer : IRtpSenderObserver
    {
        public ConcurrentQueue<RtpKeyFrameRequest> Requests { get; } = new();

        public ConcurrentQueue<long[]> Allocations { get; } = new();

        public void SendingStopping()
        {
        }

        public void KeyFrameRequested(RtpKeyFrameRequest request) => Requests.Enqueue(request);

        public void BitrateAllocated(in RtpSenderAllocation allocation)
        {
            var rates = new long[allocation.EncodingCount];
            for (int i = 0; i < rates.Length; i++)
            {
                rates[i] = allocation.GetLayer(new(i)).Bitrate;
            }

            Allocations.Enqueue(rates);
        }
    }

    /// <summary>The transport allocates on its process timer: the clock moves until the sender's allocation says what is expected. The source runs meanwhile: one that
    /// gives nothing for two seconds is idle, and gets no size turned on.</summary>
    private static Task AllocatedAsync(TransportKit kit, RtpSender video, Func<RtpSenderAllocation, bool> expected) => SendPathTests.WaitUntilAsync(() =>
    {
        video.NoteWork();
        kit.Time.Advance(TimeSpan.FromMilliseconds(25));
        return video.Allocation is { } allocation && expected(allocation);
    });

    private static (TransportKit Kit, RtpSender Video) Create(int count = 3, long rate = 50_000_000, bool rtx = true, RtpHeaderExtension[]? extensions = null)
    {
        var path = new FakePath();
        TransportKit kit = TransportKit.Create(
            RtpKeying.None,
            o => o with { Congestion = new RtpCongestionOptions { FixedRate = rate, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } } },
            path,
            negotiate: false);
        RtpSender video = AddSimulcast(kit.Transport, count);
        kit.Transport.Apply(new RtpTransportParameters { HeaderExtensions = extensions ?? Extensions(), Senders = [Negotiated(video, rtx)] });
        return (kit, video);
    }

    private static RtcpReceptionReportBlock Block(uint ssrc) => new()
    {
        Ssrc = ssrc,
        FractionLost = 0,
        CumulativePacketsLost = 0,
        ExtendedHighestSequenceNumberReceived = 0,
        InterarrivalJitter = 0,
        LastSenderReport = 0,
        DelaySinceLastSenderReport = 0
    };

    private static uint Ssrc(RtpSender sender, int encoding) => sender.CurrentEncoding(encoding).Ssrc!.Value;

    private static RtpSendResult Send(RtpSender sender, int encoding, uint timestamp, bool key = false, int length = 40, byte tag = 0) =>
        sender.Send(encoding, new RtpOutgoingPayload
        {
            Payload = Enumerable.Repeat(tag, length).ToArray(),
            Timestamp = timestamp,
            Marker = true,
            Priority = RtpPacketPriority.Video,
            IsKeyFrame = key
        });

    private static List<byte[]> Media(TransportKit kit) => [.. kit.Path.Sent.Where(static d => !Wire.IsRtcp(d))];

    private static List<uint> Ssrcs(TransportKit kit) => [.. Media(kit).Select(Wire.Ssrc)];

    private static async Task<List<byte[]>> MediaAsync(TransportKit kit, int count)
    {
        await SendPathTests.WaitUntilAsync(() => Media(kit).Count >= count);
        return Media(kit);
    }

    /// <summary>Holds the path with one packet of a stream of its own in the send loop, so that everything queued after it waits in the pacer.</summary>
    private static async Task<TaskCompletionSource> HoldAsync(TransportKit kit, RtpSender sender)
    {
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;
        Send(sender, 0, 1);
        await SendPathTests.WaitUntilHeldAsync(kit, RtpPacketPriority.Video);
        return gate;
    }

    // The elements of a one-byte header extension block (RFC 8285 section 4.2), as text.
    private static Dictionary<int, string> Elements(byte[] packet)
    {
        var elements = new Dictionary<int, string>();
        if ((packet[0] & 0x10) == 0)
        {
            return elements;
        }

        Assert.Equal(0xBEDE, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(12)));
        int end = 16 + (BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)) * 4);
        for (int i = 16; i < end;)
        {
            if (packet[i] == 0)
            {
                i++;
                continue;
            }

            int length = (packet[i] & 0x0F) + 1;
            elements[packet[i] >> 4] = System.Text.Encoding.ASCII.GetString(packet, i + 1, length);
            i += 1 + length;
        }

        return elements;
    }

    // Each encoding is a stream of its own ------------------------------------------------------------------------

    [Fact]
    public async Task ThreeEncodingsOverALossyPath_EachArrivesWhole_WithItsOwnRepairReportsAndStatistics()
    {
        const int Packets = 60;
        (RtpKeying left, RtpKeying right) = Keys.Pair(replayWindow: 1024);

        // The relay below moves the time, so a relay that the machine holds up holds the time up too: by the machine's clock the receiver
        // would go on asking meanwhile, and could have asked for a packet as often as it ever does before the first answer.
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var there = new FakePath();
        var back = new FakePath();
        RtpTransportOptions Options(FakePath path, RtpKeying keying) => TransportKit.Options(path, time, keying, static o => o with
        {
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMilliseconds(100) },
            Congestion = new RtpCongestionOptions { FixedRate = 20_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
        });
        await using RtpTransport sending = RtpTransport.Create(Options(there, left));
        await using RtpTransport receiving = RtpTransport.Create(Options(back, right));
        RtpSender video = AddSimulcast(sending);
        RtpReceiver receiver = receiving.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        sending.Apply(new RtpTransportParameters { HeaderExtensions = Extensions(), Senders = [Negotiated(video)] });
        RtpCodecParameters repair = new() { PayloadType = RtxPayloadType, MimeType = "video/rtx", ClockRate = 90_000, SdpFmtpLine = $"apt={VideoPayloadType}" };
        receiving.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Extensions(),
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = receiver,
                    Codecs = [Vp8(), repair],
                    Mid = "1",
                    RemoteSources = [.. Enumerable.Range(0, 3).Select(i => new RtpRemoteSource(Ssrc(video, i), video.CurrentEncoding(i).RtxSsrc, Rids[i]))]
                }
            ]
        });

        // Every fifth media datagram of the sender is lost, retransmissions too; never the first of a stream, since nothing shows a gap
        // before it.
        bool losing = true;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lossy = Task.Run(async () =>
        {
            int next = 0;
            int answered = 0;
            int media = 0;
            var seen = new HashSet<uint>();
            while (!stop.IsCancellationRequested)
            {
                IReadOnlyList<byte[]> sent = there.Sent;
                for (; next < sent.Count; next++)
                {
                    if (!Wire.IsRtcp(sent[next]) && !seen.Add(Wire.Ssrc(sent[next])) && ++media % 5 == 0 && Volatile.Read(ref losing))
                    {
                        continue;
                    }

                    byte[] copy = sent[next].ToArray();
                    receiving.ProcessDatagram(copy, copy.Length, null);
                }

                for (IReadOnlyList<byte[]> answers = back.Sent; answered < answers.Count; answered++)
                {
                    byte[] copy = answers[answered].ToArray();
                    sending.ProcessDatagram(copy, copy.Length, null);
                }

                await Task.Delay(1);
                time.Advance(TimeSpan.FromMilliseconds(1));
            }
        });

        for (uint i = 0; i < Packets; i++)
        {
            for (int encoding = 0; encoding < 3; encoding++)
            {
                Send(video, encoding, i * 3000, tag: (byte)i);
            }

            await Task.Delay(3);
        }

        // A lost last packet leaves no gap to ask about, so one more of each follows the loss.
        await Task.Delay(100);
        Volatile.Write(ref losing, false);
        for (int encoding = 0; encoding < 3; encoding++)
        {
            Send(video, encoding, Packets * 3000, tag: Packets);
        }

        var got = new HashSet<(uint Ssrc, byte Index)>();
        var sources = Enumerable.Range(0, 3).Select(i => Ssrc(video, i)).ToArray();
        while (got.Count < 3 * (Packets + 1))
        {
            using RtpIncomingPacket packet = (await receiver.ReadAsync(stop.Token))!.Value;
            got.Add((packet.Header.Ssrc, packet.Payload.Span[0]));
        }

        await SendPathTests.WaitUntilAsync(() => Enumerable.Range(0, 3).All(i => video.GetStatistics(i).RemoteReport is not null));
        await stop.CancelAsync();
        await lossy;

        foreach (uint source in sources)
        {
            Assert.Equal(Enumerable.Range(0, Packets + 1).Select(static i => (byte)i), got.Where(g => g.Ssrc == source).Select(static g => g.Index).Order());
        }

        for (int i = 0; i < 3; i++)
        {
            RtpSenderStatistics statistics = video.GetStatistics(i);
            Assert.Equal(sources[i], statistics.Ssrc);
            Assert.Equal((uint)Packets + 1, statistics.PacketCount);
            Assert.True(statistics.NacksReceived > 0, $"encoding {i} heard no NACK");
            Assert.True(statistics.RtxPacketsSent > 0, $"encoding {i} sent no RTX");
            Assert.Equal(sources[i], statistics.RemoteReport!.Value.Ssrc);
        }
    }

    [Fact]
    public async Task TheMidAndTheRid_AreWrittenUntilAReportAboutTheSsrc_AndAgainAfterThePathChanged()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        for (int i = 0; i < 3; i++)
        {
            Send(video, i, 3000);
        }

        List<byte[]> first = await MediaAsync(kit, 3);
        for (int i = 0; i < 3; i++)
        {
            Dictionary<int, string> elements = Elements(first.Single(p => Wire.Ssrc(p) == Ssrc(video, i)));
            Assert.Equal("1", elements[MidId]);
            Assert.Equal(Rids[i], elements[RidId]);
            Assert.False(elements.ContainsKey(RepairedRidId));
        }

        // A resend on the RTX stream names the rid it repairs (RFC 8852 section 3.2).
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        ushort lost = Wire.Sequence(first.Single(p => Wire.Ssrc(p) == Ssrc(video, 1)));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 1), lost)));
        byte[] resent = (await MediaAsync(kit, 4))[3];
        Assert.Equal(video.CurrentEncoding(1).RtxSsrc, Wire.Ssrc(resent));
        Assert.Equal("h", Elements(resent)[RepairedRidId]);
        Assert.False(Elements(resent).ContainsKey(RidId));

        // A report block about one SSRC ends the identifiers on that SSRC alone.
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Block(Ssrc(video, 0))));
        for (int i = 0; i < 3; i++)
        {
            Send(video, i, 6000);
        }

        List<byte[]> later = [.. (await MediaAsync(kit, 7)).Skip(4)];
        Assert.Empty(Elements(later.Single(p => Wire.Ssrc(p) == Ssrc(video, 0))));
        Assert.Equal("h", Elements(later.Single(p => Wire.Ssrc(p) == Ssrc(video, 1)))[RidId]);

        // A new path may end at a peer that has bound nothing.
        Assert.True(await kit.Transport.ReplacePathAsync(_ => ValueTask.FromResult<HPD.Media.Transport.IDatagramPath>(kit.Path)));
        int before = Media(kit).Count;
        Send(video, 0, 9000);
        Assert.Equal("q", Elements((await MediaAsync(kit, before + 1))[before])[RidId]);

        kit.Time.Advance(TimeSpan.FromSeconds(2));
        before = Media(kit).Count;
        Send(video, 0, 12000);
        Assert.Empty(Elements((await MediaAsync(kit, before + 1))[before]));
    }

    [Fact]
    public async Task ANewRtxSsrc_NamesTheRidAgain_ThoughThePeerHadBoundTheOldOne()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        Send(video, 1, 3000);
        ushort sent = Wire.Sequence((await MediaAsync(kit, 1))[0]);

        async Task<byte[]> ResendAsync()
        {
            int before = Media(kit).Count;
            kit.Time.Advance(TimeSpan.FromMilliseconds(200));
            kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 1), sent)));
            return (await MediaAsync(kit, before + 1))[before];
        }

        Assert.Equal("h", Elements(await ResendAsync())[RepairedRidId]);
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Block(video.CurrentEncoding(1).RtxSsrc!.Value)));
        Assert.Empty(Elements(await ResendAsync()));

        uint moved = kit.Transport.ReplaceRtxSsrc(video.Stream(1));
        byte[] resent = await ResendAsync();
        Assert.Equal(moved, Wire.Ssrc(resent));
        Assert.Equal("h", Elements(resent)[RepairedRidId]);
    }

    [Fact]
    public async Task ALoneEncoding_WritesItsMidOnEveryPacket_AndNoRid()
    {
        (TransportKit kit, RtpSender video) = Create(count: 1);
        await using TransportKit _ = kit;
        Send(video, 0, 3000);
        await MediaAsync(kit, 1);
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Block(Ssrc(video, 0))));
        Send(video, 0, 6000);

        Assert.All(await MediaAsync(kit, 2), static packet => Assert.Equal([MidId], Elements(packet).Keys));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAgreedSimulcast_OnlyTheLargestSizeIsSent_WithoutARid(bool none)
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;

        // An empty list: the answer took no simulcast. One rid: the answer left the other out.
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Extensions(),
            Senders = [Negotiated(video) with { SendRids = none ? [] : ["q", "f"] }]
        });
        var results = Enumerable.Range(0, 3).Select(i => Send(video, i, 3000)).ToArray();

        RtpSendResult gone = RtpSendResult.Suppressed;
        RtpSendResult sent = RtpSendResult.Queued;
        Assert.Equal(none ? [gone, gone, sent] : [sent, gone, sent], results);
        List<byte[]> packets = await MediaAsync(kit, none ? 1 : 2);
        if (none)
        {
            Assert.Equal([MidId], Elements(packets[0]).Keys);
        }
        else
        {
            Assert.Equal(["q", "f"], packets.Select(static p => Elements(p)[RidId]));
        }
    }

    // What is off -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 2 })]
    [InlineData(new[] { 0, 1, 2 })]
    public async Task ASuspendedEncoding_IsNotSentAndGetsNothing_WhileTheOthersGoOn(int[] off)
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        var observer = new Observer();
        video.SetObserver(observer);

        await AllocatedAsync(kit, video, static a => !a.Paused && a.GetLayer(new(0)).Bitrate > 0);
        foreach (int encoding in off)
        {
            video.SetSuspended(new(encoding), RtpSuspendReason.PeerRequest, true);
            Assert.True(video.IsSuspended(new(encoding)));
        }

        await AllocatedAsync(kit, video, a => Enumerable.Range(0, 3).All(i => off.Contains(i) == (a.GetLayer(new(i)).Bitrate == 0)));
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(off.Contains(i) ? RtpSendResult.Suppressed : RtpSendResult.Queued, Send(video, i, 3000));
            Assert.Equal(off.Contains(i) ? 1 : 0, video.GetStatistics(i).PacketsSuppressed);
        }

        Assert.Equal(off.Length < 3, video.CanSend);
        await MediaAsync(kit, 3 - off.Length);
        Assert.Equal(Enumerable.Range(0, 3).Except(off).Select(i => Ssrc(video, i)), Ssrcs(kit));
        await SendPathTests.WaitUntilAsync(() =>
        {
            kit.Time.Advance(TimeSpan.FromMilliseconds(25));
            return observer.Allocations.LastOrDefault() is { } last && Enumerable.Range(0, 3).All(i => off.Contains(i) == (last[i] == 0));
        });
        Assert.True(video.CurrentEncoding(off[0]).Active);      // Active stays the application's

        foreach (int encoding in off)
        {
            video.SetSuspended(new(encoding), RtpSuspendReason.PeerRequest, false);
        }

        Assert.All(Enumerable.Range(0, 3), i => Assert.Equal(RtpSendResult.Queued, Send(video, i, 6000)));
    }

    [Fact]
    public async Task AnEncodingIsSentOnlyWhenNoReasonHolds()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        RtpSuspendReason[] reasons = Enum.GetValues<RtpSuspendReason>();

        foreach (RtpSuspendReason reason in reasons)
        {
            video.SetSuspended(new(1), reason, true);
            Assert.Equal(RtpSendResult.Suppressed, Send(video, 1, 3000));
            video.SetSuspended(new(1), reason, false);
            Assert.Equal(RtpSendResult.Queued, Send(video, 1, 3000));
        }

        foreach (RtpSuspendReason reason in reasons)
        {
            video.SetSuspended(new(1), reason, true);
        }

        foreach (RtpSuspendReason reason in reasons)
        {
            Assert.Equal(RtpSendResult.Suppressed, Send(video, 1, 3000));
            video.SetSuspended(new(1), reason, false);
        }

        Assert.Equal(RtpSendResult.Queued, Send(video, 1, 3000));
        Assert.Throws<ArgumentOutOfRangeException>(() => video.SetSuspended(new(1), (RtpSuspendReason)99, true));
    }

    [Fact]
    public async Task MaxTotalBitrate_LimitsTheEncodingsTogether()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        await AllocatedAsync(kit, video, static a => a.Bitrate > 600_000);

        video.MaxTotalBitrate = 600_000;

        Assert.Equal(600_000, video.MaxTotalBitrate);
        await AllocatedAsync(kit, video, static a => a.Bitrate is > 0 and <= 600_000);
        video.MaxTotalBitrate = null;
        await AllocatedAsync(kit, video, static a => a.Bitrate > 600_000);
        Assert.Throws<ArgumentOutOfRangeException>(() => video.MaxTotalBitrate = 0);
    }

    [Fact]
    public async Task APeersScaleAndFrameRate_HaveAMemberOfTheirOwn_AndLeaveTheEncodingsAlone()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;

        video.PeerRequest = new RtpPeerVideoRequest(2, 15);

        Assert.Equal(new RtpPeerVideoRequest(2, 15), video.PeerRequest);
        Assert.Equal([4.0, 2.0, 1.0], Enumerable.Range(0, 3).Select(i => video.CurrentEncoding(i).ScaleResolutionDownBy!.Value));
        Assert.Throws<ArgumentOutOfRangeException>(() => video.PeerRequest = new RtpPeerVideoRequest(0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => video.PeerRequest = new RtpPeerVideoRequest(null, 0));
        Assert.Throws<InvalidOperationException>(() => kit.Sender.PeerRequest = default);
    }

    // Key frames --------------------------------------------------------------------------------------------------

    private static byte[] Fir(uint target, byte sequence)
    {
        byte[] buffer = new byte[20];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteFullIntraRequest(
            new RtcpFullIntraRequest
            {
                SenderSsrc = Wire.PeerSsrc,
                MediaSsrc = 0,
                Entries = new[] { new RtcpFullIntraRequestEntry { Ssrc = target, SequenceNumber = sequence } }
            }, buffer, out int written));
        return Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), buffer[..written]);
    }

    private static byte[] Pli(uint target) => Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Pli(Wire.PeerSsrc, target));

    private static async Task<List<RtpKeyFrameRequest>> RequestsAsync(Observer observer, int count)
    {
        await SendPathTests.WaitUntilAsync(() => observer.Requests.Count >= count);
        await Task.Delay(30);
        return [.. observer.Requests];
    }

    [Fact]
    public async Task ARequestNamesOneEncoding_AndTheSameFirNumberForTwoIsTwoRequests()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        var observer = new Observer();
        video.SetObserver(observer);

        kit.Process(Pli(Ssrc(video, 0)));
        List<RtpKeyFrameRequest> requests = await RequestsAsync(observer, 1);
        Assert.Equal([new RtpKeyFrameRequest(RtpKeyFrameRequestKind.PictureLossIndication, Ssrc(video, 0), 0)], requests);
        Assert.Equal(0, video.GetStatistics(1).PictureLossIndicationsReceived);

        kit.Process(Fir(Ssrc(video, 1), 7));
        kit.Process(Fir(Ssrc(video, 2), 7));
        requests = await RequestsAsync(observer, 3);
        Assert.Equal([1, 2], requests.Skip(1).Select(static r => r.Encoding).Order());
    }

    [Theory]
    [InlineData(0, 500)]
    [InlineData(800, 800)]
    public async Task APliSentBeforeTheKeyFrameArrived_MakesNoSecondOne(int roundTrip, int window)
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        var observer = new Observer();
        video.SetObserver(observer);
        if (roundTrip != 0)
        {
            kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(roundTrip));
        }

        Send(video, 0, 3000, key: true);
        await MediaAsync(kit, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(window - 1));
        kit.Process(Pli(Ssrc(video, 0)));
        await Task.Delay(50);
        Assert.Empty(observer.Requests);

        // The other encoding sent no key frame, so its window is closed to nobody's.
        kit.Process(Pli(Ssrc(video, 1)));
        Assert.Equal(1, Assert.Single(await RequestsAsync(observer, 1)).Encoding);

        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        kit.Process(Pli(Ssrc(video, 0)));
        Assert.Equal(0, (await RequestsAsync(observer, 2))[1].Encoding);
    }

    [Fact]
    public async Task DiscardingOneEncoding_LeavesTheOthers_AndAKeyFrameOfOneHoldsNoOther()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        TaskCompletionSource gate = await HoldAsync(kit, video);
        for (int i = 0; i < 3; i++)
        {
            Send(video, 0, 3000);
            Send(video, 1, 3000);
        }

        Send(video, 2, 3000, key: true);

        Assert.False(video.DiscardQueued(2));               // its key frame is queued
        Assert.True(video.DiscardQueued(1));                // which holds back no other encoding
        Assert.Equal(TimeSpan.Zero, video.QueuedDuration(1));
        Assert.True(video.QueuedDuration(0) > TimeSpan.Zero);
        gate.SetResult();

        await MediaAsync(kit, 5);
        Assert.Equal(4, Ssrcs(kit).Count(s => s == Ssrc(video, 0)));
        Assert.Equal(0, Ssrcs(kit).Count(s => s == Ssrc(video, 1)));
        Assert.Equal(1, Ssrcs(kit).Count(s => s == Ssrc(video, 2)));
    }

    // Reports -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheReportsOfAllEncodings_LieOnOneLineOfTime()
    {
        (TransportKit kit, RtpSender video) = Create(rtx: false);
        await using TransportKit _ = kit;

        // One picture, encoded and sent at three different moments with the one timestamp of its capture.
        for (int i = 0; i < 3; i++)
        {
            Send(video, i, 3000);
            await MediaAsync(kit, i + 1);
            kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        }

        kit.Time.Advance(TimeSpan.FromSeconds(10));
        uint[] sources = [.. Enumerable.Range(0, 3).Select(i => Ssrc(video, i))];
        Dictionary<uint, uint> Reported()
        {
            var reported = new Dictionary<uint, uint>();
            foreach (byte[] datagram in kit.Path.Sent.Where(Wire.IsRtcp))
            {
                for (int at = 0; at + 4 <= datagram.Length; at += (BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(at + 2)) + 1) * 4)
                {
                    if (datagram[at + 1] == 200 && sources.Contains(BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(at + 4))))
                    {
                        reported.TryAdd(BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(at + 4)), BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(at + 16)));
                    }
                }
            }

            return reported;
        }

        await SendPathTests.WaitUntilAsync(() => Reported().Count == 3);

        // RFC 3550 section 6.4.1: the reports of one moment carry one RTP timestamp, since the streams share a timeline and a clock.
        Assert.Single(Reported().Values.Distinct());
    }

    // The pacer ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhileAKeyFrameOfTheLargeSizeLeaves_TheSmallerOnesGoFirst_AlsoWhenResent()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        Send(video, 0, 500);
        Send(video, 2, 500);
        List<byte[]> earlier = await MediaAsync(kit, 2);
        ushort small = Wire.Sequence(earlier.Single(p => Wire.Ssrc(p) == Ssrc(video, 0)));
        ushort large = Wire.Sequence(earlier.Single(p => Wire.Ssrc(p) == Ssrc(video, 2)));
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));

        TaskCompletionSource gate = await HoldAsync(kit, video);
        for (int i = 0; i < 30; i++)
        {
            Send(video, 2, 3000, key: true, length: 1000);
        }

        Send(video, 1, 3000);
        Send(video, 0, 3000);
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 2), large)));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 0), small)));
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission) == 2);
        gate.SetResult();

        List<byte[]> sent = [.. (await MediaAsync(kit, 3 + 34)).Skip(3)];
        uint[] order = [.. sent.Select(Wire.Ssrc)];

        // The small size's resend goes first. The large one's does not go ahead of new video of the smaller sizes; then it does of its own size's.
        Assert.Equal([video.CurrentEncoding(0).RtxSsrc!.Value, Ssrc(video, 0), Ssrc(video, 1), video.CurrentEncoding(2).RtxSsrc!.Value], order[..4]);
        Assert.All(order[4..], ssrc => Assert.Equal(Ssrc(video, 2), ssrc));
    }

    [Fact]
    public async Task ASizeTheAllocatorTurnsOff_LeavesThePacer_AndIsNotResent()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        await AllocatedAsync(kit, video, static a => !a.GetLayer(new(2)).Paused);
        Send(video, 2, 500);
        ushort large = Wire.Sequence((await MediaAsync(kit, 1))[0]);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));

        // Held on whatever leaves next, the small size's packet or a report that is due: everything queued after it waits.
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;
        Send(video, 0, 3000);
        await SendPathTests.WaitUntilAsync(() => kit.Path.IsHolding);
        for (int i = 0; i < 5; i++)
        {
            Send(video, 2, 3000, key: true, length: 1000);
        }

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 2), large)));
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission) == 1);
        video.MaxTotalBitrate = 100_000;
        await AllocatedAsync(kit, video, static a => a.GetLayer(new(2)).Paused && !a.GetLayer(new(0)).Paused);

        await SendPathTests.WaitUntilAsync(() => video.QueuedDuration(2) == TimeSpan.Zero);
        Assert.Equal(0, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));

        // A NACK that comes after is not served either: nobody is to be sent this size now.
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 2), large)));
        Send(video, 0, 6000);
        gate.SetResult();

        List<byte[]> sent = await MediaAsync(kit, 3);
        Assert.Equal([Ssrc(video, 2), Ssrc(video, 0), Ssrc(video, 0)], sent.Select(Wire.Ssrc));
    }

    [Fact]
    public async Task ResendsOfASizeTurnedOff_DoNotKeepTheSmallOneFromItsOwn()
    {
        (TransportKit kit, RtpSender video) = Create(rate: 4_000_000);
        await using TransportKit _ = kit;
        await AllocatedAsync(kit, video, static a => !a.GetLayer(new(1)).Paused);

        async Task<List<byte[]>> SentAsync(int count)
        {
            await SendPathTests.WaitUntilAsync(() =>
            {
                kit.Time.Advance(TimeSpan.FromMilliseconds(5));
                return Media(kit).Count >= count;
            });
            return Media(kit);
        }

        Send(video, 0, 3000, length: 1100);
        for (int i = 0; i < 250; i++)
        {
            Send(video, 1, 3000, length: 1100);
        }

        List<byte[]> first = await SentAsync(251);
        ushort small = Wire.Sequence(first.Single(p => Wire.Ssrc(p) == Ssrc(video, 0)));
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));

        // More of the larger size is asked for than the window's budget of 250,000 bytes holds.
        foreach (byte[] packet in first.Where(p => Wire.Ssrc(p) == Ssrc(video, 1)))
        {
            kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 1), Wire.Sequence(packet))));
        }

        Assert.True(video.GetStatistics(1).RetransmissionsSkipped > 0);
        video.MaxTotalBitrate = 100_000;
        await AllocatedAsync(kit, video, static a => a.GetLayer(new(1)).Paused && !a.GetLayer(new(0)).Paused);
        await SendPathTests.WaitUntilAsync(() => video.QueuedDuration(1) == TimeSpan.Zero);

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Ssrc(video, 0), small)));

        Assert.Equal((1L, 0L), (video.GetStatistics(0).RetransmittedPackets, video.GetStatistics(0).RetransmissionsSkipped));
    }

    // Two videos of one encoding each on one transport, whose target is what both want together at most.
    private static (TransportKit Kit, RtpSender Camera, RtpSender Screen) CreateTwo(long rate)
    {
        (TransportKit kit, RtpSender camera) = Create(count: 1, rate: rate, rtx: false);
        RtpSender screen = AddSimulcast(kit.Transport, 1);
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Extensions(),
            Senders = [Negotiated(camera, rtx: false), Negotiated(screen, rtx: false, mid: "2")]
        });
        return (kit, camera, screen);
    }

    private static void Pass(TransportKit kit, TimeSpan time, params RtpSender[] writing)
    {
        for (TimeSpan at = TimeSpan.Zero; at < time; at += TimeSpan.FromMilliseconds(25))
        {
            foreach (RtpSender sender in writing)
            {
                Send(sender, 0, 3000);
            }

            kit.Time.Advance(TimeSpan.FromMilliseconds(25));
        }
    }

    [Fact]
    public async Task ASenderGivenNothingToSend_LeavesItsShareToTheOther_AndHasItAgainWithItsNextPacket()
    {
        (TransportKit kit, RtpSender camera, RtpSender screen) = CreateTwo(1_000_000);
        await using TransportKit _ = kit;
        await AllocatedAsync(kit, screen, static a => !a.Paused);
        Pass(kit, TimeSpan.FromSeconds(1), camera, screen);
        long shared = camera.Allocation!.Value.Bitrate;
        long before = screen.Allocation!.Value.Bitrate;
        Assert.InRange(shared + before, 900_000, 1_000_000);

        // Just short of two seconds of silence nothing has changed.
        Pass(kit, TimeSpan.FromSeconds(1.9), camera);
        Assert.False(screen.IsIdle);
        Assert.Equal(shared, camera.Allocation!.Value.Bitrate);

        long believed = kit.Transport.Bandwidth.TargetBitrate;
        Pass(kit, TimeSpan.FromSeconds(0.2), camera);
        Assert.True(screen.IsIdle);
        Assert.Equal(believed, kit.Transport.Bandwidth.TargetBitrate);
        Assert.False(camera.IsIdle);
        Assert.InRange(camera.Allocation!.Value.Bitrate, 900_000, 1_000_000);

        // The silent one keeps the share it had, to start with, and may send at once.
        Assert.Equal(before, screen.Allocation!.Value.Bitrate);
        Assert.Equal(RtpSendResult.Queued, Send(screen, 0, 6000));
        kit.Time.Advance(TimeSpan.FromMilliseconds(25));
        Assert.False(screen.IsIdle);
        Assert.Equal((shared, before), (camera.Allocation!.Value.Bitrate, screen.Allocation!.Value.Bitrate));
    }

    [Fact]
    public async Task ASenderHearsOfNoShare_BeforeItIsNegotiated()
    {
        (TransportKit kit, RtpSender camera) = Create(count: 1, rtx: false);
        await using TransportKit _ = kit;
        RtpSender screen = AddSimulcast(kit.Transport, 1);
        Pass(kit, TimeSpan.FromSeconds(1), camera);
        Assert.NotNull(camera.Allocation);
        Assert.Null(screen.Allocation);

        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Extensions(),
            Senders = [Negotiated(camera, rtx: false), Negotiated(screen, rtx: false, mid: "2")]
        });
        Pass(kit, TimeSpan.FromMilliseconds(50), camera);
        Assert.False(screen.Allocation!.Value.Paused);
    }

    [Fact]
    public async Task ASenderThatIsPaused_IsNotIdle_SoItsPauseCanEnd()
    {
        // Enough for the camera's least rate and not for both: the second one is paused, and its source may then well write nothing.
        (TransportKit kit, RtpSender camera, RtpSender screen) = CreateTwo(180_000);
        await using TransportKit _ = kit;
        await AllocatedAsync(kit, camera, static a => !a.Paused);
        RtpSender paused = screen.Allocation is { Paused: true } ? screen : camera;
        RtpSender other = ReferenceEquals(paused, screen) ? camera : screen;
        Assert.True(paused.Allocation!.Value.Paused);

        Pass(kit, TimeSpan.FromSeconds(5), other);
        Assert.False(paused.IsIdle);
        Assert.True(paused.Allocation!.Value.Paused);

        // Once the other has nothing to send, the paused one gets the room, although nothing was written to it.
        Pass(kit, RtpTransport.IdleAfter + TimeSpan.FromMilliseconds(50));
        Assert.True(other.IsIdle);
        Assert.False(paused.Allocation!.Value.Paused);
    }

    [Fact]
    public async Task ASenderWithThreeEncodings_HasOneTurn_AsASenderWithOne()
    {
        (TransportKit kit, RtpSender three) = Create(rtx: false);
        await using TransportKit _ = kit;
        RtpSender one = AddSimulcast(kit.Transport, 1);
        kit.Transport.Apply(new RtpTransportParameters { HeaderExtensions = Extensions(), Senders = [Negotiated(three, rtx: false), Negotiated(one, rtx: false, mid: "2")] });
        TaskCompletionSource gate = await HoldAsync(kit, three);
        for (uint i = 0; i < 8; i++)
        {
            Send(three, 0, i);
            Send(three, 1, i);
            Send(three, 2, i);
            Send(one, 0, i);
        }

        gate.SetResult();
        await MediaAsync(kit, 1 + 32);

        // While both have packets they take turns, one each.
        List<bool> turns = [.. Ssrcs(kit).Skip(1).Take(16).Select(s => s == Ssrc(one, 0))];
        Assert.Equal(8, turns.Count(static t => t));
        Assert.All(turns.Zip(turns.Skip(1)), static pair => Assert.NotEqual(pair.First, pair.Second));
    }

    // Ends --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EveryStreamHasItsSdesAndItsBye()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        for (int i = 0; i < 3; i++)
        {
            Send(video, i, 3000);
        }

        List<byte[]> packets = await MediaAsync(kit, 3);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        foreach (byte[] packet in packets)
        {
            kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.Ssrc(packet), Wire.Sequence(packet))));
        }

        await MediaAsync(kit, 6);
        uint[] media = [.. Enumerable.Range(0, 3).Select(i => Ssrc(video, i))];
        uint[] repair = [.. Enumerable.Range(0, 3).Select(i => video.CurrentEncoding(i).RtxSsrc!.Value)];
        kit.Time.Advance(TimeSpan.FromSeconds(10));
        string[] items = ["q", "h", "f"];
        await SendPathTests.WaitUntilAsync(() => SdesStreamIds(kit).Count >= 6);
        Dictionary<uint, (byte Type, string Id)> ids = SdesStreamIds(kit);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(((byte)12, items[i]), ids[media[i]]);       // RtpStreamId, RFC 8852 section 3.1
            Assert.Equal(((byte)13, items[i]), ids[repair[i]]);      // RepairedRtpStreamId, section 3.2
        }

        Assert.True(kit.Transport.RemoveSender(video));
        await SendPathTests.WaitUntilAsync(() => media.Concat(repair).All(ssrc => kit.Path.Sent.Any(p => Wire.IsRtcp(p) && SendPathTests.ContainsByeFor(p, ssrc))));
    }

    private static Dictionary<uint, (byte Type, string Id)> SdesStreamIds(TransportKit kit)
    {
        var ids = new Dictionary<uint, (byte, string)>();
        foreach (byte[] datagram in kit.Path.Sent.Where(Wire.IsRtcp))
        {
            for (int at = 0; at + 4 <= datagram.Length; at += (BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(at + 2)) + 1) * 4)
            {
                if (datagram[at + 1] != 202)
                {
                    continue;
                }

                int chunk = at + 4;
                for (int n = 0; n < (datagram[at] & 0x1F); n++)
                {
                    uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(chunk));
                    int item = chunk + 4;
                    while (datagram[item] != 0)
                    {
                        if (datagram[item] is 12 or 13)
                        {
                            ids[ssrc] = (datagram[item], System.Text.Encoding.ASCII.GetString(datagram, item + 2, datagram[item + 1]));
                        }

                        item += 2 + datagram[item + 1];
                    }

                    chunk += ((item - chunk) / 4 * 4) + 4;
                }
            }
        }

        return ids;
    }
}
