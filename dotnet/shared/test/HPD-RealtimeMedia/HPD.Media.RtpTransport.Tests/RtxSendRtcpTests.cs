#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The RTX stream in RTCP and in the transport's bookkeeping (RFC 4588 sections 4, 5.2 and 6.1; design section 3.5): SR, SDES, BYE, collision, numbering.</summary>
public sealed class RtxSendRtcpTests
{
    private static byte[] NackOf(params ushort[] lost) => Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, lost));

    private static async Task<TransportKit> CreateAsync(RtpKeying? keying = null)
    {
        TransportKit kit = TransportKit.Create(keying, negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null, nack: true, rtxSend: true));
        await Task.CompletedTask;
        return kit;
    }

    private static async Task<(IReadOnlyList<byte[]> Original, uint RtxSsrc)> SendAndResendAsync(TransportKit kit, int media, int resends)
    {
        for (uint i = 0; i < media; i++)
        {
            await kit.SendAsync(i * 960);
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(media);
        for (int i = 0; i < resends; i++)
        {
            kit.Process(NackOf(Wire.Sequence(original[i])));
            await kit.Path.WaitForSentAsync(media + i + 1);
        }

        return (original, kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value);
    }

    private static List<RtcpItem> Rtcp(TransportKit kit) => [.. kit.Path.Sent.Where(Wire.IsRtcp).SelectMany(RepairKit.Split)];

    [Fact]
    public async Task TheRtxStream_SendsItsOwnSenderReport_WithItsOwnCounts()
    {
        await using TransportKit kit = await CreateAsync();
        (_, uint rtxSsrc) = await SendAndResendAsync(kit, media: 5, resends: 2);

        kit.Time.Advance(TimeSpan.FromSeconds(6));
        await SendPathTests.WaitUntilAsync(() => Rtcp(kit).Any(static i => i.Type == 200));

        // RFC 4588 section 6.1: both streams are senders of the session; each has a report with its own packet and octet counts (RFC 3550 section 6.4.1).
        List<RtcpItem> reports = [.. Rtcp(kit).Where(static i => i.Type == 200)];
        RtcpItem media = reports.Single(r => r.SenderSsrc == Wire.LocalSsrc);
        RtcpItem rtx = reports.Single(r => r.SenderSsrc == rtxSsrc);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32BigEndian(media.Bytes.AsSpan(20, 4)));
        Assert.Equal(100u, BinaryPrimitives.ReadUInt32BigEndian(media.Bytes.AsSpan(24, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(rtx.Bytes.AsSpan(20, 4)));          // two RTX packets
        Assert.Equal(44u, BinaryPrimitives.ReadUInt32BigEndian(rtx.Bytes.AsSpan(24, 4)));         // 2 x (2-byte OSN + 20-byte payload)
    }

    [Fact]
    public async Task TheRtxStream_IsListedInSdes_WithTheCnameAndMidOfItsMedia()
    {
        await using TransportKit kit = await CreateAsync();
        (_, uint rtxSsrc) = await SendAndResendAsync(kit, media: 3, resends: 1);

        kit.Time.Advance(TimeSpan.FromSeconds(6));
        await SendPathTests.WaitUntilAsync(() => Rtcp(kit).Any(static i => i.Type == 202));

        // RFC 4588 section 5.2: "a sender MUST use the same RTCP CNAME for an original stream and its associated retransmission stream."
        var chunks = new List<(uint Ssrc, string? Cname, string? Mid)>();
        foreach (RtcpItem sdes in Rtcp(kit).Where(static i => i.Type == 202))
        {
            var enumerator = new RtcpSdesChunkEnumerator(sdes.Bytes);
            while (enumerator.MoveNext())
            {
                string? cname = null;
                string? mid = null;
                RtcpSdesItemEnumerator items = enumerator.Current.GetItems();
                while (items.MoveNext())
                {
                    string text = System.Text.Encoding.UTF8.GetString(items.Current.Utf8Value);
                    if (items.Current.Type == 1)
                    {
                        cname = text;
                    }
                    else if (items.Current.Type == 15)
                    {
                        mid = text;
                    }
                }

                chunks.Add((enumerator.Current.Ssrc, cname, mid));
            }
        }

        Assert.Contains((Wire.LocalSsrc, "hpd-test", "0"), chunks);
        Assert.Contains((rtxSsrc, "hpd-test", "0"), chunks);
    }

    [Fact]
    public async Task TheClosingBye_NamesBothStreams()
    {
        TransportKit kit = await CreateAsync();
        (_, uint rtxSsrc) = await SendAndResendAsync(kit, media: 3, resends: 1);
        await kit.DisposeAsync();

        List<RtcpItem> byes = [.. Rtcp(kit).Where(static i => i.Type == 203)];
        var named = new List<uint>();
        foreach (RtcpItem bye in byes)
        {
            for (int i = 0; i < bye.Format; i++)
            {
                named.Add(BinaryPrimitives.ReadUInt32BigEndian(bye.Bytes.AsSpan(4 + (i * 4), 4)));
            }
        }

        Assert.Contains(Wire.LocalSsrc, named);
        Assert.Contains(rtxSsrc, named);
    }

    [Fact]
    public async Task RemovingTheSender_SendsAByeForBothStreams()
    {
        await using TransportKit kit = await CreateAsync();
        (_, uint rtxSsrc) = await SendAndResendAsync(kit, media: 3, resends: 1);

        Assert.True(kit.Transport.RemoveSender(kit.Sender));
        await SendPathTests.WaitUntilAsync(() => Rtcp(kit).Any(static i => i.Type == 203));

        RtcpItem bye = Rtcp(kit).First(static i => i.Type == 203);
        var named = new List<uint>();
        for (int i = 0; i < bye.Format; i++)
        {
            named.Add(BinaryPrimitives.ReadUInt32BigEndian(bye.Bytes.AsSpan(4 + (i * 4), 4)));
        }

        Assert.Equal(new HashSet<uint> { Wire.LocalSsrc, rtxSsrc }, new HashSet<uint>(named));
    }

    [Fact]
    public async Task ACollisionOfTheRtxSsrc_ChangesOnlyTheRtxStream_AndEndsOnlyItWithABye()
    {
        // RFC 4588 section 4, SSRC multiplexing: "only the stream that experienced SSRC collision MUST choose a new SSRC value", and the BYE is for
        // that stream alone.
        await using TransportKit kit = await CreateAsync();
        (IReadOnlyList<byte[]> original, uint oldRtx) = await SendAndResendAsync(kit, media: 3, resends: 1);

        uint newRtx = kit.Transport.ReplaceRtxSsrc(kit.Sender.Stream(0));

        Assert.NotEqual(0u, newRtx);
        Assert.NotEqual(oldRtx, newRtx);
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        Assert.Equal(newRtx, kit.Sender.GetParameters().Encodings[0].RtxSsrc);
        await SendPathTests.WaitUntilAsync(() => Rtcp(kit).Any(static i => i.Type == 203));
        RtcpItem bye = Rtcp(kit).First(static i => i.Type == 203);
        Assert.Equal(1, bye.Format);
        Assert.Equal(oldRtx, BinaryPrimitives.ReadUInt32BigEndian(bye.Bytes.AsSpan(4, 4)));

        // The next RTX packet goes out on the new SSRC with a sequence number of the new stream.
        // The count is read before the NACK: the egress loop may send the resend before Process returns.
        int before = kit.Path.SentCount;
        kit.Process(NackOf(Wire.Sequence(original[1])));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(before + 1);
        Assert.Equal(newRtx, Wire.Ssrc(sent[^1]));
    }

    [Fact]
    public async Task ReplacingTheMediaSsrc_ReplacesTheRtxSsrcToo_AndEndsBothStreamsWithAByeEach()
    {
        // RFC 7160 section 4.1 and RFC 9429 section 5.11: a media clock change replaces the media SSRC. The RTX stream's timestamps are the media's, so
        // its stream ends with it and starts anew; both end with a BYE (RFC 4588 section 6.1).
        await using TransportKit kit = await CreateAsync();
        (_, uint oldRtx) = await SendAndResendAsync(kit, media: 3, resends: 1);

        uint newMedia = kit.Sender.ReplaceSsrc(0);

        uint newRtx = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;
        Assert.NotEqual(newMedia, newRtx);
        Assert.NotEqual(oldRtx, newRtx);
        await SendPathTests.WaitUntilAsync(() => Rtcp(kit).Any(static i => i.Type == 203));
        RtcpItem bye = Rtcp(kit).First(static i => i.Type == 203);
        Assert.Equal(2, bye.Format);
    }

    [Fact]
    public async Task APeerPacketWithOurRtxSsrc_IsACollision_AndMovesOnlyTheRtxStream()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = await CreateAsync(left);
        (_, uint oldRtx) = await SendAndResendAsync(kit, media: 1, resends: 0);
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;

        // A packet that authenticates with the peer's keys and names our RTX SSRC as its own source (RFC 3550 section 8.2).
        byte[] foreign = Wire.Rtp(rtxSsrc, 5000, 123, payloadType: 111);
        IPacketProtector protector = right.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, rtxSsrc);
        byte[] buffer = new byte[foreign.Length + 64];
        foreign.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, foreign.Length, out int length));
        kit.Process(buffer[..length]);

        await SendPathTests.WaitUntilAsync(() => kit.Sender.GetParameters().Encodings[0].RtxSsrc != rtxSsrc);
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        Assert.NotEqual(oldRtx, kit.Sender.GetParameters().Encodings[0].RtxSsrc);
        Assert.Equal(0, kit.Receiver.Statistics.PacketsReceived);          // the colliding packet is no media
    }

    [Fact]
    public async Task EveryStream_StartsInTheLowerHalfOfTheSequenceNumbers()
    {
        // A receiver that loses a stream's first packets takes the one it gets for rollover 0 (RFC 3711 section 3.3.1), so a
        // stream that started just below the rollover would never authenticate. Before anything is sent, the last number is
        // the one before the first. Sixty-four draws of each kind: from the whole range one would be too high.
        for (int i = 0; i < 64; i++)
        {
            await using TransportKit applied = await CreateAsync();
            AssertLowerHalf(applied.Sender);
            applied.Transport.ReplaceRtxSsrc(applied.Sender.Stream(0));
            AssertLowerHalf(applied.Sender);
            applied.Sender.ReplaceSsrc(0);
            AssertLowerHalf(applied.Sender);

            await using TransportKit reserved = TransportKit.Create(null, negotiate: false);
            reserved.Transport.ReserveRtxSsrc(reserved.Sender);
            AssertLowerHalf(reserved.Sender);
        }

        static void AssertLowerHalf(RtpSender sender)
        {
            Assert.InRange(sender.LastSequenceNumberForTesting + 1, 1, 0x7FFF);
            Assert.InRange(sender.LastRtxSequenceNumberForTesting + 1, 1, 0x7FFF);
        }
    }

    [Fact]
    public async Task AReservedRtxSsrc_IsDistinct_IsKeptByAnApplyThatNegotiatesRtx_AndDroppedByOneThatDoesNot()
    {
        await using TransportKit kit = TransportKit.Create(null, negotiate: false);

        kit.Transport.ReserveRtxSsrc(kit.Sender);
        uint reserved = kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();

        Assert.NotEqual(0u, reserved);
        Assert.NotEqual(Wire.LocalSsrc, reserved);
        Assert.Equal(reserved, kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        Assert.Equal(reserved, kit.Sender.GetParameters().Encodings[0].RtxSsrc);
        kit.Transport.ReserveRtxSsrc(kit.Sender);
        Assert.Equal(reserved, kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        Assert.Throws<ArgumentException>(() => kit.Transport.ReserveRtxSsrc(TransportKit.Create(null, negotiate: false).Sender));

        // The apply that negotiates RTX uses the reserved SSRC and draws no other.
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null, nack: true, rtxSend: true));
        Assert.Equal(reserved, kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());

        // One that negotiates none ends the reservation.
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null, nack: true, rtxSend: false));
        Assert.Equal(0u, kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        Assert.Null(kit.Sender.GetParameters().Encodings[0].RtxSsrc);
    }

    [Fact]
    public async Task APeerPacketWithAReservedRtxSsrc_IsACollision_AndMovesOnlyThatStream()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left, negotiate: false);
        kit.Transport.ReserveRtxSsrc(kit.Sender);
        uint reserved = kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();

        byte[] foreign = Wire.Rtp(reserved, 5000, 123, payloadType: 111);
        IPacketProtector protector = right.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, reserved);
        byte[] buffer = new byte[foreign.Length + 64];
        foreign.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, foreign.Length, out int length));
        kit.Process(buffer[..length]);

        await SendPathTests.WaitUntilAsync(() => kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault() != reserved);
        Assert.NotEqual(0u, kit.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
    }

    [Fact]
    public async Task TheSendersPacketOverhead_IsTheHeaderTheExtensionBlockAndTheSrtpTag()
    {
        (RtpKeying left, _) = Keys.Pair();
        await using TransportKit keyed = TransportKit.Create(left);
        await using TransportKit plain = TransportKit.Create(null);

        // Plain RTP carries no tag; SRTP adds its authentication tag (10 bytes for HMAC-SHA1-80, 16 for GCM), and both carry the 12-byte header.
        Assert.True(plain.Sender.PacketOverheadBytes >= 12);
        Assert.True(keyed.Sender.PacketOverheadBytes >= plain.Sender.PacketOverheadBytes + 10);
        Assert.Equal(1200 - plain.Sender.MaxPayloadSize, plain.Sender.PacketOverheadBytes);
        Assert.Equal(1200 - keyed.Sender.MaxPayloadSize, keyed.Sender.PacketOverheadBytes);
    }

    [Fact]
    public async Task RtxPackets_AreNumberedBySequencer_AndAnOriginalsResendRepeatsItsNumber()
    {
        // Design section 3.1 and handover from Q1: RTX and padding items leave PinnedMap and Recorder null, so they take fresh transport values; a
        // same-SSRC resend repeats the original's.
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack], FeedbackKit.Extensions(), time: time, attachSink: true);
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = FeedbackKit.Extensions(),
            Senders =
            [
                new RtpSenderParameters
                {
                    Sender = kit.Sender,
                    Codec = FeedbackKit.Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack),
                    AuxiliaryCodecs = [Codecs.TelephoneEvent()],
                    Mid = "0",
                    Rtx = new RtpRtxParameters(RepairKit.RtxPayloadType)
                }
            ],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [FeedbackKit.Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;
        await kit.SendAsync(0);
        await kit.SendAsync(960);
        ushort first = Wire.Sequence(kit.Path.Sent[0]);

        byte[] nack = NackOf(first);
        kit.Transport.ProcessDatagram(nack, nack.Length);
        await kit.Path.WaitForSentAsync(3);
        await SequencerTests.WaitUntilAsync(() => kit.Sink.SentSnapshot().Length == 3);

        // Three numbered packets: two media, one RTX, each with its own transport-wide number, in the order they left.
        SentPacket[] sent = kit.Sink.SentSnapshot();
        Assert.Equal([0L, 1L, 2L], sent.Select(static p => p.TransportSequence).ToArray());
        Assert.Equal(rtxSsrc, sent[2].Ssrc);
        byte[] rtx = kit.Path.Sent[2];
        Assert.True(RtpWire.TryParse(rtx, out RtpWireView view));
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, rtx, view);
        Assert.True(extensions.HasTransportSequence);
        Assert.Equal(2, extensions.TransportSequence);
    }

    [Fact]
    public async Task AReportBlockAndARembAboutTheRtxSsrc_ReachTheSink_ButNeverTheMediaReportOfTheSender()
    {
        // Design section 3.5 and handover from Q2: FindSender resolves RTX SSRCs, so the circuit breaker and the controller hear about the RTX stream, while the
        // sender's own remote report stays about its media stream.
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.Nack, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate], FeedbackKit.Extensions(), time: time);
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = FeedbackKit.Extensions(),
            Senders =
            [
                new RtpSenderParameters
                {
                    Sender = kit.Sender,
                    Codec = FeedbackKit.Opus(RtpRtcpFeedback.Nack, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate),
                    Mid = "0",
                    Rtx = new RtpRtxParameters(RepairKit.RtxPayloadType)
                }
            ],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [FeedbackKit.Opus(RtpRtcpFeedback.Nack)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;
        await kit.SendAsync(0);
        RtcpReceptionReportBlock media = Wire.Block(Wire.LocalSsrc, highest: 7);
        RtcpReceptionReportBlock rtx = Wire.Block(rtxSsrc, highest: 3);

        byte[] mediaReport = Wire.ReceiverReport(Wire.PeerSsrc, media);
        kit.Transport.ProcessDatagram(mediaReport, mediaReport.Length);
        RtcpReceptionReportBlock? remote = kit.Sender.GetStatistics(0).RemoteReport;
        byte[] rtxReport = Wire.ReceiverReport(Wire.PeerSsrc, rtx);
        kit.Transport.ProcessDatagram(rtxReport, rtxReport.Length);
        byte[] remb = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Remb(Wire.PeerSsrc, rtxSsrc, 800_000));
        kit.Transport.ProcessDatagram(remb, remb.Length);
        byte[] nackOfRtx = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, rtxSsrc, 5));
        kit.Transport.ProcessDatagram(nackOfRtx, nackOfRtx.Length);

        Assert.Equal([Wire.LocalSsrc, rtxSsrc], kit.Sink.Blocks.Select(static b => b.Ssrc).ToArray());
        Assert.Equal(7u, remote!.Value.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(7u, kit.Sender.GetStatistics(0).RemoteReport!.Value.ExtendedHighestSequenceNumberReceived);       // the RTX block did not replace it
        Assert.Equal(1, kit.Sender.GetStatistics(0).RembReceived);
        Assert.Equal([800_000L], kit.Sink.RemoteLimits.ToArray());
        Assert.Equal(0, kit.Sender.GetStatistics(0).NacksReceived);                                                    // RFC 4588 section 6.3: a NACK is for the original stream only
    }
}
