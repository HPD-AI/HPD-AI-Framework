#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using HPD.Media.Congestion;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The video rules of the sending side (design V-S4 sections 3.2 to 3.4 and 3.8).</summary>
public sealed class VideoSendTests
{
    private const byte VideoPayloadType = 96;
    private const byte RtxPayloadType = 97;
    private const uint VideoSsrc = 0x31313131;
    private const uint Requester = 0xA1;

    private static RtpCodecParameters Vp8() => new()
    {
        PayloadType = VideoPayloadType,
        MimeType = "video/VP8",
        ClockRate = 90_000,
        RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest]
    };

    private static RtpHeaderExtension[] VideoExtensions() =>
    [
        new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.AudioLevelUri },
        new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri },
        new RtpHeaderExtension { Id = 3, Uri = RtpHeaderExtension.TransportSequenceNumberUri },
        new RtpHeaderExtension { Id = 6, Uri = RtpHeaderExtension.VideoOrientationUri },
        new RtpHeaderExtension { Id = 7, Uri = RtpHeaderExtension.PlayoutDelayUri }
    ];

    private static (TransportKit Kit, RtpSender Video) Create(bool rtx = false, int videoQueueBytes = 1_000_000, RtpKeying? keying = null, int maxPacketSize = 1200)
    {
        var path = new FakePath();
        TransportKit kit = TransportKit.Create(
            keying ?? RtpKeying.None,
            o => o with
            {
                // A fixed rate: the controller asks for no probes and no padding of its own.
                Congestion = new RtpCongestionOptions { FixedRate = 50_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
                Pacer = new RtpPacerOptions { VideoQueueBytes = videoQueueBytes },
                MaxPacketSize = maxPacketSize
            },
            path,
            negotiate: false);
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = VideoExtensions(),
            Senders = [new RtpSenderParameters { Sender = video, Codec = Vp8(), Mid = "1", Rtx = rtx ? new RtpRtxParameters(RtxPayloadType) : null }]
        });
        return (kit, video);
    }

    private static RtpSendResult Send(RtpSender sender, uint timestamp, bool key = false, int length = 1000, bool marker = true) =>
        sender.Send(0, new RtpOutgoingPayload { Payload = new byte[length], Timestamp = timestamp, Marker = marker, IsKeyFrame = key, Priority = RtpPacketPriority.Video });

    private static async Task SendAndWaitAsync(TransportKit kit, RtpSender sender, uint timestamp, bool key = false)
    {
        int before = kit.Path.Sent.Count(FakePath.IsMedia);
        Assert.Equal(RtpSendResult.Queued, Send(sender, timestamp, key));
        await kit.Path.WaitForMediaAsync(before + 1);
    }

    /// <summary>Holds the path and lets the send loop take one packet, so what is queued after it stays in the pacer.</summary>
    private static async Task<TaskCompletionSource> HoldAsync(TransportKit kit, RtpSender sender)
    {
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;
        Send(sender, 1);
        await SendPathTests.WaitUntilHeldAsync(kit, RtpPacketPriority.Video);
        return gate;
    }

    private static List<byte[]> Wired(TransportKit kit, uint ssrc) => [.. kit.Path.Sent.Where(d => !Wire.IsRtcp(d) && Wire.Ssrc(d) == ssrc)];

    private static void AssertContiguous(List<byte[]> packets)
    {
        ushort first = Wire.Sequence(packets[0]);
        Assert.Equal(Enumerable.Range(0, packets.Count).Select(i => (ushort)(first + i)), packets.Select(Wire.Sequence));
    }

    // DiscardQueued -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardQueued_RemovesNewPacketsAndResends_SkipsNothing_AndTheHeldPacketStillGoes(bool rtx)
    {
        (TransportKit kit, RtpSender video) = Create(rtx, videoQueueBytes: 4096);
        await using TransportKit _ = kit;
        await SendAndWaitAsync(kit, video, 100);
        ushort first = Wire.Sequence(Wired(kit, VideoSsrc)[0]);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        TaskCompletionSource gate = await HoldAsync(kit, video);
        for (uint i = 0; i < 6; i++)
        {
            Send(video, 200 + i);                                  // four fit: an overflow left a number to skip
        }

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, first)));
        Assert.True(kit.Transport.Pacer.Dropped(RtpPacketPriority.Video) > 0);
        Assert.Equal(1, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));

        Assert.True(video.DiscardQueued(0));

        Assert.Equal(0, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Video));
        Assert.Equal(0, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));
        Send(video, 300, key: true);
        gate.SetResult();
        await kit.Path.WaitForMediaAsync(3);
        await RepairKit.SettleAsync(kit.Path);

        List<byte[]> media = Wired(kit, VideoSsrc);
        Assert.Equal(3, media.Count);                              // the first, the held one, the key frame; no resend
        AssertContiguous(media);
    }

    [Fact]
    public async Task DiscardQueued_DoesNothingWhileAKeyFrameIsQueued()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        TaskCompletionSource gate = await HoldAsync(kit, video);
        Send(video, 2);
        Send(video, 3, key: true, marker: false);
        Send(video, 3, key: true);

        Assert.False(video.DiscardQueued(0));
        Assert.Equal(3, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Video));

        gate.SetResult();
        await kit.Path.WaitForMediaAsync(4);
        Assert.True(video.DiscardQueued(0));
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("refused")]
    [InlineData("replaced")]
    public async Task AKeyFrameThatWasCut_DoesNotStayQueued(string how)
    {
        (TransportKit kit, RtpSender video) = Create(videoQueueBytes: 4096, maxPacketSize: 9000);
        await using TransportKit _ = kit;
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;
        Send(video, 1, length: 100);
        await SendPathTests.WaitUntilHeldAsync(kit, RtpPacketPriority.Video);

        Send(video, 2, key: true, length: how == "refused" ? 5000 : 1000);
        if (how == "overflow")
        {
            for (uint i = 0; i < 4; i++)
            {
                Send(video, 3 + i);                                  // drops the key frame as the oldest
            }
        }
        else if (how == "replaced")
        {
            video.ReplaceSsrc(0);
        }

        Assert.Equal(0, video.QueuedKeyFramePacketsForTesting);
        Assert.True(video.DiscardQueued(0));
        gate.SetResult();
    }

    // Picture loss indications and full intra requests ----------------------------------------------------------

    private static long Served(RtpSender video) => video.GetStatistics(0).KeyFrameRequestsServed;

    private static void Pli(TransportKit kit, RtpSender video) => video.Stream(0).OnPictureLossIndication(kit.Time.GetTimestamp());

    [Fact]
    public async Task APli_IsDroppedWhileAKeyFrameIsQueued_AndTheWindowStartsAsItLeaves_NotAsItWasQueued()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        TaskCompletionSource gate = await HoldAsync(kit, video);
        Send(video, 2, key: true);
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        Pli(kit, video);
        Assert.Equal(0, Served(video));

        gate.SetResult();
        await kit.Path.WaitForMediaAsync(2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(499));
        Pli(kit, video);
        Assert.Equal(0, Served(video));
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        Pli(kit, video);
        Assert.Equal(1, Served(video));
    }

    [Fact]
    public async Task APli_WindowIsTheRoundTripWhenThatIsLonger()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(500));
        await SendAndWaitAsync(kit, video, 1, key: true);

        kit.Time.Advance(TimeSpan.FromMilliseconds(499));
        Pli(kit, video);
        Assert.Equal(0, Served(video));
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        Pli(kit, video);
        Assert.Equal(1, Served(video));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APli_HasNoWindowAfterAKeyFrameThatLostAPacketHere(bool suppressed)
    {
        (TransportKit kit, RtpSender video) = Create(videoQueueBytes: 4096);
        await using TransportKit _ = kit;
        if (suppressed)
        {
            RtpSendParameters parameters = video.GetParameters();
            video.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });
            Assert.Equal(RtpSendResult.Suppressed, Send(video, 5, key: true, marker: false));
            parameters = video.GetParameters();
            video.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = true }] });
            await SendAndWaitAsync(kit, video, 5, key: true);         // the rest of the same key frame
        }
        else
        {
            TaskCompletionSource gate = await HoldAsync(kit, video);
            Send(video, 5, key: true, marker: false);
            for (int i = 0; i < 4; i++)
            {
                Send(video, 5, key: true);                            // the last of these drops the first packet of the key frame
            }

            gate.SetResult();
            await kit.Path.WaitForMediaAsync(5);
        }

        await SendPathTests.WaitUntilAsync(() => video.QueuedKeyFramePacketsForTesting == 0);
        Pli(kit, video);
        Assert.Equal(1, Served(video));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(300)]
    [InlineData(500)]
    public async Task APliStorm_GetsOneKeyFramePerRequest(int roundTripMilliseconds)
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        if (roundTripMilliseconds > 0)
        {
            kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(roundTripMilliseconds));
        }

        await SendAndWaitAsync(kit, video, 1);
        kit.Time.Advance(TimeSpan.FromSeconds(1));

        // The peer asks every 20 ms until the key frame reaches it; what it sent within a round trip of the key frame leaving is still on its way.
        Pli(kit, video);
        Assert.Equal(1, Served(video));
        await SendAndWaitAsync(kit, video, 2, key: true);
        for (int at = 0; at < roundTripMilliseconds; at += 20)
        {
            Pli(kit, video);
            kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        }

        Assert.Equal(1, Served(video));
    }

    [Fact]
    public async Task TheLastPacketOfA100KilobyteKeyFrame_At500KilobitsASecond_CanBeResent()
    {
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(
            RtpKeying.None,
            static o => o with { Congestion = new RtpCongestionOptions { FixedRate = 500_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } } },
            path,
            negotiate: false);
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = video, Codec = Vp8(), Rtx = new RtpRtxParameters(RtxPayloadType) }] });
        for (int i = 0; i < 100; i++)
        {
            Send(video, 3000, key: true, marker: i == 99);
        }

        DateTimeOffset started = kit.Time.GetUtcNow();
        for (int step = 0; step < 400 && path.SentCount < 100; step++)
        {
            await RepairKit.StepAsync(kit.Time, path, TimeSpan.FromMilliseconds(10));
        }

        Assert.Equal(100, Wired(kit, VideoSsrc).Count);
        Assert.True(kit.Time.GetUtcNow() - started > TimeSpan.FromSeconds(1), "The key frame was not paced out over more than a second.");
        ushort last = Wire.Sequence(Wired(kit, VideoSsrc)[^1]);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, last)));
        for (int step = 0; step < 50 && Wired(kit, video.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()).Count == 0; step++)
        {
            await RepairKit.StepAsync(kit.Time, path, TimeSpan.FromMilliseconds(10));
        }

        Assert.Single(Wired(kit, video.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()));
    }

    [Fact]
    public async Task AFir_RepetitionsAreRecognisedPerRequester_AtMostEight()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;

        video.Stream(0).OnFullIntraRequest(Requester, 1, kit.Time.GetTimestamp());
        video.Stream(0).OnFullIntraRequest(Requester + 1, 1, kit.Time.GetTimestamp());                   // another requester with the same number
        video.Stream(0).OnFullIntraRequest(Requester, 1, kit.Time.GetTimestamp());                       // a repetition
        Assert.Equal(2, Served(video));

        for (uint other = 2; other <= 8; other++)
        {
            video.Stream(0).OnFullIntraRequest(Requester + other, 1, kit.Time.GetTimestamp());           // nine requesters in all: the first is forgotten
        }

        video.Stream(0).OnFullIntraRequest(Requester + 1, 1, kit.Time.GetTimestamp());
        Assert.Equal(9, Served(video));
        video.Stream(0).OnFullIntraRequest(Requester, 1, kit.Time.GetTimestamp());
        Assert.Equal(10, Served(video));
    }

    // Send and CanSend -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("direction")]
    [InlineData("inactive")]
    [InlineData("breaker")]
    public async Task Send_IsSuppressed_AndCanSendSaysSo(string why)
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        Assert.True(video.CanSend);
        if (why == "direction")
        {
            kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = video, Codec = Vp8(), CanSend = false }] });
        }
        else if (why == "inactive")
        {
            RtpSendParameters parameters = video.GetParameters();
            video.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });
        }
        else
        {
            kit.Transport.StopForTesting(CircuitBreakerReason.MediaTimeout, TimeSpan.FromSeconds(15));
        }

        Assert.False(video.CanSend);
        Assert.Equal(RtpSendResult.Suppressed, Send(video, 1));
        Assert.Equal(1, video.GetStatistics(0).PacketsSuppressed);
    }

    [Fact]
    public async Task AClockRate_AfterTheCodecWasNegotiatedAway_StillGetsANewSsrc()
    {
        await using TransportKit kit = TransportKit.Create(RtpKeying.None);
        await kit.SendAsync(0);
        kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = null }] });
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());

        kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Pcmu() }] });

        Assert.NotEqual(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        Assert.Equal(8000, kit.Sender.NegotiatedCodec!.ClockRate);
    }

    [Fact]
    public async Task APacketQueuedWhileTheClockRateChanges_NeverFailsTheApply_NorSharesAnSsrcWithTheOtherClock()
    {
        await using TransportKit kit = TransportKit.Create(RtpKeying.None);
        var opus = new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus() }] };
        var pcmu = new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Pcmu() }] };
        var payload = new byte[10];
        for (int round = 0; round < 3000; round++)
        {
            kit.Sender.ReplaceSsrc(0);
            kit.Transport.Apply(opus);
            uint before = kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault();
            using var start = new Barrier(2);
            var sending = new Thread(() =>
            {
                start.SignalAndWait();
                Thread.SpinWait(round % 200);
                kit.Sender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = 1 });
            });
            sending.Start();
            start.SignalAndWait();

            // The scheduler may let the change win every race, so in some rounds the packet is there first for certain.
            bool packetFirst = round % 10 == 0;
            if (packetFirst)
            {
                sending.Join();
            }

            kit.Transport.Apply(pcmu);
            sending.Join();

            // What is on this SSRC, if anything, is of the new clock: a packet that came first stayed on the old one.
            Assert.Equal(8000, kit.Sender.NegotiatedCodec!.ClockRate);
            Assert.False(kit.Sender.NeedsNewSsrc(kit.Sender.Stream(0), Codecs.Pcmu()));
            if (packetFirst)
            {
                Assert.NotEqual(before, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
            }
        }
    }

    // Sizes ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFullSizePacket_AndItsRtxResend_BothFitMaxPacketSize()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        (TransportKit kit, RtpSender video) = Create(rtx: true, keying: left);
        await using TransportKit _ = kit;
        ushort sequence = (ushort)(video.LastSequenceNumberForTesting + 1);
        var values = new RtpExtensionValues
        {
            VideoOrientation = new RtpVideoOrientation(90),
            PlayoutDelay = new RtpPlayoutDelay(TimeSpan.Zero, TimeSpan.FromSeconds(1))
        };

        video.Send(0, new RtpOutgoingPayload { Payload = new byte[video.MaxPayloadSize], Timestamp = 1, Extensions = values, Priority = RtpPacketPriority.Video });
        await kit.Path.WaitForMediaAsync(1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(RetransmissionTests.Protect(right, Wire.PeerSsrc, Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sequence))));
        await kit.Path.WaitForMediaAsync(2);

        List<byte[]> sent = [.. kit.Path.Sent.Where(static d => !Wire.IsRtcp(d))];
        Assert.Equal(sent[0].Length + 2, sent[1].Length);
        Assert.InRange(sent[1].Length, 1190, 1200);
    }

    [Fact]
    public async Task ADependencyDescriptor_IsSentOnlyWithTwoByteElements_AndThePayloadLeavesRoomForTheShortOne()
    {
        await using TransportKit kit = TransportKit.Create(RtpKeying.None, negotiate: false);
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video });
        var parameters = new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = video, Codec = new RtpCodecParameters { PayloadType = 98, MimeType = "video/VP9", ClockRate = 90_000 } }],
            AllowMixedHeaderExtensions = true,
        };
        kit.Transport.Apply(parameters);
        int without = video.MaxPayloadSize;
        Assert.False(video.SendsDependencyDescriptor);

        RtpHeaderExtension descriptor = new() { Id = 9, Uri = RtpHeaderExtension.DependencyDescriptorUri };
        kit.Transport.Apply(parameters with { HeaderExtensions = [descriptor], AllowMixedHeaderExtensions = false });
        Assert.False(video.SendsDependencyDescriptor);
        kit.Transport.Apply(parameters with { HeaderExtensions = [descriptor with { Direction = RtpHeaderExtensionDirection.ReceiveOnly }] });
        Assert.False(video.SendsDependencyDescriptor);

        kit.Transport.Apply(parameters with { HeaderExtensions = [descriptor] });
        Assert.True(video.SendsDependencyDescriptor);
        Assert.Equal(12, without - video.MaxPayloadSize);

        // The first packet of a keyframe has a longer one, and as much less payload.
        byte[] bytes = [.. Enumerable.Range(1, 20).Select(static i => (byte)i)];
        video.Send(0, new RtpOutgoingPayload
        {
            Payload = new byte[video.MaxPayloadSize - 20],
            Timestamp = 1,
            Extensions = new RtpExtensionValues { DependencyDescriptor = new RtpExtensionBytes(bytes) },
            Priority = RtpPacketPriority.Video,
        });
        await kit.Path.WaitForMediaAsync(1);
        byte[] sent = kit.Path.Sent.First(FakePath.IsMedia);
        Assert.True(RtpWire.TryParse(sent, out RtpWireView view));
        Assert.Equal(bytes, RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, sent, view).DependencyDescriptor.ToArray());
        Assert.InRange(sent.Length, 1180, 1200);
    }

    [Fact]
    public async Task MaxPayloadSize_LeavesRoomForTheOsnOnlyWithRtx_AndAudioLosesNothingToVideoExtensions()
    {
        (TransportKit plain, RtpSender without) = Create(rtx: false);
        await using TransportKit _ = plain;
        (TransportKit repair, RtpSender with) = Create(rtx: true);
        await using TransportKit __ = repair;
        Assert.Equal(without.MaxPayloadSize - 2, with.MaxPayloadSize);

        await using TransportKit audio = TransportKit.Create(RtpKeying.None, negotiate: false);
        var parameters = new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = audio.Sender, Codec = Codecs.Opus(), Mid = "0" }] };
        audio.Transport.Apply(parameters with { HeaderExtensions = [.. VideoExtensions().Take(3)] });
        (int size, int overhead) = (audio.Sender.MaxPayloadSize, audio.Sender.PacketOverheadBytes);
        audio.Transport.Apply(parameters with { HeaderExtensions = VideoExtensions() });

        Assert.Equal((size, overhead), (audio.Sender.MaxPayloadSize, audio.Sender.PacketOverheadBytes));
    }

    [Fact]
    public async Task AValueOfTheOtherMediaKind_IsNotWritten()
    {
        await using TransportKit kit = TransportKit.Create(RtpKeying.None, negotiate: false);
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = VideoExtensions(),
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus() }]
        });

        kit.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 1, Extensions = new RtpExtensionValues { VideoOrientation = new RtpVideoOrientation(90) } });
        await kit.Path.WaitForMediaAsync(1);
        byte[] sent = kit.Path.Sent.First(FakePath.IsMedia);

        Assert.True(RtpWire.TryParse(sent, out RtpWireView view));
        Assert.Null(RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, sent, view).VideoOrientation);
    }

    // Smaller rules -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RetransmittedBitrate_IsTheBitsResentInTheLastFiveSeconds_CountedAsTheyLeave()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        await SendAndWaitAsync(kit, video, 1);
        ushort sequence = video.LastSequenceNumberForTesting;
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        TaskCompletionSource gate = await HoldAsync(kit, video);
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sequence)));
        Assert.Equal(1, video.GetStatistics(0).RetransmittedPackets);
        Assert.Equal(0, video.RetransmittedBitrate(0));                  // queued, not sent

        gate.SetResult();
        await kit.Path.WaitForMediaAsync(3);
        long expected = (1000 + video.PacketOverheadBytes) * 8 / 5;
        Assert.Equal(expected, video.RetransmittedBitrate(0));
        kit.Time.Advance(TimeSpan.FromMilliseconds(4800));
        Assert.Equal(expected, video.RetransmittedBitrate(0));
        kit.Time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, video.RetransmittedBitrate(0));
    }

    [Fact]
    public async Task TheRtxSequenceNumber_IsTakenAsThePacketLeaves()
    {
        (TransportKit kit, RtpSender video) = Create(rtx: true);
        await using TransportKit _ = kit;
        await SendAndWaitAsync(kit, video, 1);
        ushort sequence = video.LastSequenceNumberForTesting;
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sequence)));
        await kit.Path.WaitForMediaAsync(2);                            // a first resend leaves
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        TaskCompletionSource gate = await HoldAsync(kit, video);
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sequence)));
        Assert.True(video.DiscardQueued(0));                            // the queued resend goes, and takes no number with it
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, VideoSsrc, sequence)));
        gate.SetResult();
        await kit.Path.WaitForMediaAsync(4);

        Assert.Equal(2, Wired(kit, video.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()).Count);
        AssertContiguous(Wired(kit, video.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()));
    }

    [Fact]
    public async Task TheAllocationMaximum_IsTheEncodings_ElseTheAllocationParameters_ElseTheKindsDefault()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        long Maximum() => video.BuildAllocationConfig().Encodings.Span[0].MaxBitrate;
        Assert.Equal(RtpAllocationParameters.DefaultVideoMaxBitrate, Maximum());

        video.SetAllocationParameters(RtpAllocationParameters.Default(RtpMediaKind.Video) with { MaxBitrate = 700_000 });
        Assert.Equal(700_000, Maximum());

        RtpSendParameters parameters = video.GetParameters();
        video.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { MaxBitrate = 400_000 }] });
        Assert.Equal(400_000, Maximum());
        Assert.Throws<ArgumentOutOfRangeException>(() => video.SetAllocationParameters(RtpAllocationParameters.Default(RtpMediaKind.Video) with { MaxBitrate = 0 }));
    }

    [Fact]
    public async Task VideoPayloadBuffers_ComeFromTheTransportsSlab_AndGoBackToIt()
    {
        (TransportKit kit, RtpSender video) = Create();
        await using TransportKit _ = kit;
        TaskCompletionSource gate = await HoldAsync(kit, video);
        Send(video, 2);
        Send(video, 3);
        Assert.Equal(3, kit.Transport.VideoSlabForTesting!.Outstanding);

        gate.SetResult();
        await kit.Path.WaitForMediaAsync(3);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.VideoSlabForTesting!.Outstanding == 0);
    }

    // Threads ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SendingDiscardingReplacingAndPliAtOnce_LeavesNoKeyFrameQueued()
    {
        var path = new FakePath();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, TimeProvider.System, RtpKeying.None, static o => o with
        {
            Pacer = new RtpPacerOptions { VideoQueueBytes = 6000 },
            Congestion = new RtpCongestionOptions { FixedRate = 20_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
        }));
        RtpSender video = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = video, Codec = Vp8() }] });
        using var stop = new CancellationTokenSource();
        Thread Loop(Action<int> action)
        {
            var thread = new Thread(() =>
            {
                for (int i = 0; !stop.IsCancellationRequested; i++)
                {
                    action(i);
                    Thread.SpinWait(500);
                }
            });
            thread.Start();
            return thread;
        }

        Thread[] threads =
        [
            Loop(i => Send(video, (uint)(i / 3), key: i % 30 < 12, marker: i % 3 == 2)),
            Loop(i => { if (i % 50 == 0) { video.DiscardQueued(0); } }),
            Loop(i => { if (i % 997 == 0) { video.ReplaceSsrc(0); } }),
            Loop(_ => video.Stream(0).OnPictureLossIndication(TimeProvider.System.GetTimestamp()))
        ];
        await Task.Delay(1500);
        stop.Cancel();
        Array.ForEach(threads, static t => t.Join());

        await SendPathTests.WaitUntilAsync(() => transport.Pacer.QueuedPackets(RtpPacketPriority.Video) == 0, 30_000);
        Assert.Equal(0, video.QueuedKeyFramePacketsForTesting);
        Assert.True(video.DiscardQueued(0));
        Assert.Contains(path.Sent, FakePath.IsMedia);          // the counts restart with each new SSRC, the path does not
    }
}
