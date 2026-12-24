#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// RTX on the receive side (design section 3.6, RFC 4588 sections 4, 5.3 and 6, RFC 9143 section 9.2): the unwrap before the demultiplexer, the three
/// associations, padding-only packets, duplicates, and what a recovered packet does to the statistics (none of the media stream's reception report).
/// </summary>
public sealed class RtxReceiveTests
{
    private static byte[] Original(ushort sequence, byte fill = 0x42, int length = 20, uint? timestamp = null, bool marker = false) =>
        Wire.Rtp(Wire.PeerSsrc, sequence, timestamp ?? (uint)sequence * 960, 111, length, marker, fill);

    private static async Task<TransportKit> CreateAsync(uint? rtxSsrc = RepairKit.RtxPeerSsrc, bool nack = true)
    {
        TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, rtxSsrc, nack));
        await Task.CompletedTask;
        return kit;
    }

    private static async Task<RtpIncomingPacket> ReadAsync(TransportKit kit) =>
        (await kit.Receiver.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token))!.Value;

    [Fact]
    public async Task ARecoveredPacket_IsRestoredToTheOriginal_AndMarkedRecovered()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(101));
        kit.Process(Original(103));
        using (await ReadAsync(kit)) { }
        using (await ReadAsync(kit)) { }
        using (await ReadAsync(kit)) { }

        // The RTX packet of 102: its own sequence number (7000), the original timestamp and marker, 20 bytes of 0x42 after the OSN.
        kit.Process(RepairKit.Rtx(102, 7000, 102 * 960u, [.. Enumerable.Repeat((byte)0x42, 20)], marker: true));

        using RtpIncomingPacket recovered = await ReadAsync(kit);
        Assert.True(recovered.IsRecovered);
        Assert.False(recovered.IsSkipped);
        Assert.Equal(102, recovered.Header.SequenceNumber);                  // the OSN
        Assert.Equal(Wire.PeerSsrc, recovered.Header.Ssrc);                  // the media SSRC
        Assert.Equal(111, recovered.Header.PayloadType);                     // the apt of the RTX format
        Assert.Equal(102 * 960u, recovered.Header.Timestamp);
        Assert.True(recovered.Header.Marker);
        Assert.Equal(20, recovered.Payload.Length);
        Assert.All(recovered.Payload.ToArray(), static b => Assert.Equal(0x42, b));
        Assert.Equal(1, kit.Receiver.Statistics.RecoveredPackets);
        Assert.Equal(1, kit.Transport.Statistics.RtxPacketsReceived);
        Assert.Equal(0, kit.Transport.Statistics.RtxPacketsDropped);
    }

    [Fact]
    public async Task AnOriginalPacket_IsNotMarkedRecovered()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));

        using RtpIncomingPacket packet = await ReadAsync(kit);

        Assert.False(packet.IsRecovered);
    }

    [Fact]
    public async Task ARecoveredPacket_StopsTheRequests_AndTheRtxStreamIsNeverRoutedAsMedia()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, [.. Enumerable.Repeat((byte)1, 20)]));
        int seen = RepairKit.Nacks(kit.Path.Sent).Count;
        for (int i = 0; i < 20; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(seen, RepairKit.Nacks(kit.Path.Sent).Count);
        Assert.Equal(new[] { Wire.PeerSsrc }, kit.Receiver.RemoteSsrcs.ToArray());           // the RTX SSRC is routed to no receiver
        Assert.Equal(3, kit.Receiver.Statistics.PacketsReceived);                             // 100, 102 and the recovered 101; no skipped sequence numbers of the RTX stream
        Assert.Equal(0, kit.Transport.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public async Task ARecoveredPacket_DoesNotFeedTheInterarrivalJitter_AndStaysLostInTheReport()
    {
        // RFC 3550 section 6.4.1: a recovered packet's arrival is not the original's. 20 ms of 48 kHz audio is 960 units, arrivals are exactly 20 ms apart,
        // so the jitter is 0; an RTX packet 500 ms late would add about 24,000 units / 16 each if it counted.
        await using TransportKit kit = await CreateAsync();
        for (ushort sequence = 100; sequence < 110; sequence++)
        {
            if (sequence != 104)
            {
                kit.Process(Original(sequence));
            }

            kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        }

        kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        kit.Process(RepairKit.Rtx(104, 7000, 104 * 960u, [.. Enumerable.Repeat((byte)1, 20)]));
        kit.Process(RepairKit.Rtx(104, 7001, 104 * 960u, [.. Enumerable.Repeat((byte)1, 20)]));     // a second RTX packet in sequence: the RTX source is valid after two (RFC 3550 appendix A.1)
        kit.Time.Advance(TimeSpan.FromSeconds(3));
        await WaitForReportBlocksAsync(kit, Wire.PeerSsrc, RepairKit.RtxPeerSsrc);

        RtcpReceptionReportBlock media = ReportBlock(kit, Wire.PeerSsrc);
        RtcpReceptionReportBlock rtx = ReportBlock(kit, RepairKit.RtxPeerSsrc);
        Assert.Equal(0u, media.InterarrivalJitter);
        Assert.Equal(1, media.CumulativePacketsLost);          // 104 was lost on the path, and RTX recovering it does not hide that (RFC 4588 section 7)
        Assert.Equal(0u, rtx.InterarrivalJitter);              // RFC 4588 section 4: the RTX stream's jitter says nothing about the network
    }

    // The report blocks travel in the periodic report only. Other RTCP can go out before it (the NACK of a gap is an early compound with an empty
    // receiver report), and the egress loop sends both after the fake time has moved: wait for the blocks themselves, not for any RTCP.
    private static Task WaitForReportBlocksAsync(TransportKit kit, params uint[] ssrcs) =>
        SendPathTests.WaitUntilAsync(() => ssrcs.All(ssrc => FindReportBlock(kit, ssrc) is not null));

    private static RtcpReceptionReportBlock ReportBlock(TransportKit kit, uint ssrc) =>
        FindReportBlock(kit, ssrc) ?? throw new InvalidOperationException($"No report block for SSRC {ssrc:X8}.");

    private static RtcpReceptionReportBlock? FindReportBlock(TransportKit kit, uint ssrc)
    {
        foreach (byte[] datagram in kit.Path.Sent.Where(Wire.IsRtcp))
        {
            foreach (RtcpItem item in RepairKit.Split(datagram).Where(static i => i.Type is 200 or 201))
            {
                var blocks = new RtcpReceptionReportBlock[31];
                if (item.Type == 201 && RtcpPacketReader.TryParseReceiverReport(item.Bytes, blocks, out RtcpReceiverReport rr) == RtcpPacketStatus.Success)
                {
                    foreach (RtcpReceptionReportBlock block in rr.Reports.Span)
                    {
                        if (block.Ssrc == ssrc)
                        {
                            return block;
                        }
                    }
                }
            }
        }

        return null;
    }

    [Fact]
    public async Task TheRtxSsrc_HasItsOwnReportBlock_RFC4588Section6()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(101));
        kit.Process(RepairKit.Rtx(100, 7000, 100 * 960u, new byte[20]));
        kit.Process(RepairKit.Rtx(101, 7001, 101 * 960u, new byte[20]));
        kit.Time.Advance(TimeSpan.FromSeconds(3));
        await WaitForReportBlocksAsync(kit, RepairKit.RtxPeerSsrc);

        RtcpReceptionReportBlock rtx = ReportBlock(kit, RepairKit.RtxPeerSsrc);
        Assert.Equal(RepairKit.RtxPeerSsrc, rtx.Ssrc);
    }

    [Fact]
    public async Task APaddedRtxPacket_LosesItsPadding()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        using (await ReadAsync(kit)) { }

        // The RTX packet is padded (RFC 4588 section 4: "padding MUST be performed as with any RTP packets"): P=1 and 5 bytes of padding.
        kit.Process(RepairKit.Rtx(99, 7000, 99 * 960u, [1, 2, 3], padding: 5));

        using RtpIncomingPacket recovered = await ReadAsync(kit);
        Assert.Equal(new byte[] { 1, 2, 3 }, recovered.Payload.ToArray());
        Assert.False(recovered.Header.Padding);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaddingOnlyRtxPacket_IsNoErrorAndNeverDelivered(bool withPaddingBit)
    {
        // RFC 4588 section 4: probes and padding ride the RTX stream. After the RTP padding is removed there is no payload, so no OSN and no original:
        // not an error (review standards V5), counted, recorded for feedback, and never delivered.
        await using TransportKit kit = await CreateAsync();
        byte[] packet = withPaddingBit
            ? RepairKit.Rtx(0, 7000, 5000, [], padding: 20)[..12].Concat(new byte[19].Concat(new byte[] { 20 })).ToArray()
            : RepairKit.Rtx(0, 7000, 5000, [])[..12];
        if (withPaddingBit)
        {
            packet[0] |= 0x20;
        }

        kit.Process(packet);
        await FakePath.SettleAsync();

        Assert.Equal(1, kit.Transport.Statistics.PaddingPacketsReceived);
        Assert.Equal(1, kit.Transport.Statistics.RtxPacketsReceived);
        Assert.Equal(0, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(0, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(0, kit.Transport.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public async Task APaddingOnlyRtxPacket_IsInTheArrivalRecordForTransportCc()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack], FeedbackKit.Extensions());
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = FeedbackKit.Extensions(),
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = FeedbackKit.Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack), Mid = "0" }],
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [FeedbackKit.Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.Nack), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc, RepairKit.RtxPeerSsrc)]
                }
            ]
        });

        // A padding-only packet on the RTX SSRC that carries transport-wide sequence number 4242 (draft-holmer-rmcat-transport-wide-cc-extensions-01).
        byte[] extension = Wire.OneByteExtension((FeedbackKit.SequenceId, [0x10, 0x92]));
        byte[] packet = Wire.Rtp(RepairKit.RtxPeerSsrc, 9000, 1, RepairKit.RtxPayloadType, payloadLength: 7, extension: extension);
        packet[0] |= 0x20;
        packet[^1] = 7;
        kit.Transport.ProcessDatagram(packet, packet.Length);

        Assert.True(kit.Transport.ReceiveFeedback.ArrivalOf(4242) >= 0);
        Assert.Equal(1, kit.Transport.Statistics.PaddingPacketsReceived);
        Assert.Equal(0, kit.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task AOneBytePayload_AndAnUnknownRtxPayloadType_AreDroppedAndCounted()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));

        byte[] oneByte = Wire.Rtp(RepairKit.RtxPeerSsrc, 7000, 1, RepairKit.RtxPayloadType, payloadLength: 1);
        kit.Process(oneByte);
        kit.Process(RepairKit.Rtx(99, 7001, 99 * 960u, new byte[20], payloadType: 113));      // the SSRC is the RTX SSRC but the type is nobody's
        kit.Process(Wire.Rtp(RepairKit.RtxPeerSsrc, 7002, 1, 111, 20));                       // the RTX SSRC with the media payload type: no apt to restore
        await FakePath.SettleAsync();

        Assert.Equal(3, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(1, kit.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task ADuplicate_AnOriginalThatAlreadyArrived_IsDroppedWithoutConcealment()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(101));
        kit.Process(Original(102));
        for (int i = 0; i < 3; i++)
        {
            using RtpIncomingPacket packet = await ReadAsync(kit);
        }

        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, new byte[20]));
        await FakePath.SettleAsync();

        Assert.Equal(3, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(1, kit.Receiver.Statistics.RecoveredDuplicatesDropped);
        Assert.Equal(1, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(0, kit.Receiver.Statistics.RecoveredPackets);
    }

    [Fact]
    public async Task ARecoveredPacket_ThatArrivesTwice_IsDeliveredOnce()
    {
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(102));

        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, new byte[20]));
        kit.Process(RepairKit.Rtx(101, 7001, 101 * 960u, new byte[20]));
        await FakePath.SettleAsync();

        Assert.Equal(3, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(1, kit.Receiver.Statistics.RecoveredPackets);
        Assert.Equal(1, kit.Receiver.Statistics.RecoveredDuplicatesDropped);
    }

    [Fact]
    public async Task AnOriginalThatArrivesAfterItsRtx_IsStillDelivered_TheReaderSortsItOut()
    {
        // Existing behaviour for a duplicate original is unchanged: only a recovered duplicate is dropped by the transport.
        await using TransportKit kit = await CreateAsync();
        kit.Process(Original(100));
        kit.Process(Original(102));
        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, new byte[20]));
        kit.Process(Original(101));
        await FakePath.SettleAsync();

        Assert.Equal(4, kit.Receiver.Statistics.PacketsReceived);
    }

    // The three associations of an RTX stream with its original (design section 3.6).

    [Fact]
    public async Task Association1_ByTheSignaledFidPair()
    {
        await using TransportKit kit = await CreateAsync(rtxSsrc: RepairKit.RtxPeerSsrc);
        kit.Process(Original(100));
        using (await ReadAsync(kit)) { }

        kit.Process(RepairKit.Rtx(99, 7000, 99 * 960u, new byte[20]));

        using RtpIncomingPacket recovered = await ReadAsync(kit);
        Assert.Equal(Wire.PeerSsrc, recovered.Header.Ssrc);
        Assert.Equal(99, recovered.Header.SequenceNumber);
    }

    [Fact]
    public async Task Association2_ByAnRtxPayloadTypeOfOneSection_WhenThatSectionHasOneMediaSourceWithoutRtx()
    {
        // No a=ssrc-group: the RTX payload type 112 belongs to this section alone (RFC 9143 section 9.2), and the section has one media source.
        await using TransportKit kit = await CreateAsync(rtxSsrc: null);
        kit.Process(Original(100));
        using (await ReadAsync(kit)) { }

        kit.Process(RepairKit.Rtx(99, 7000, 99 * 960u, new byte[20], rtxSsrc: 0x44444444));

        using RtpIncomingPacket recovered = await ReadAsync(kit);
        Assert.True(recovered.IsRecovered);
        Assert.Equal(Wire.PeerSsrc, recovered.Header.Ssrc);
        Assert.Equal(99, recovered.Header.SequenceNumber);
        // The association is learned: the next packet of the RTX SSRC needs no search, and its SSRC is no media source.
        kit.Process(RepairKit.Rtx(98, 7001, 98 * 960u, new byte[20], rtxSsrc: 0x44444444));
        using RtpIncomingPacket second = await ReadAsync(kit);
        Assert.Equal(98, second.Header.SequenceNumber);
        Assert.DoesNotContain(0x44444444u, kit.Receiver.RemoteSsrcs.ToArray());
    }

    [Fact]
    public async Task Association3_ByTheSameCnameAndAnOutstandingRequestForTheOsn_WhenTheSectionHasTwoMediaSources()
    {
        // Two media sources in one section and no FID: the payload type cannot say which (two candidates). RFC 4588 section 5.3: the same CNAME, and an
        // RTX packet whose OSN matches an outstanding request of exactly one of those streams.
        const uint other = 0x55555555;
        const uint rtx = 0x44444444;
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null) with
        {
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [Codecs.Opus(), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc), new RtpRemoteSource(other)]
                }
            ]
        });

        // Streams A (peer) and B (other) each have a gap; they use different sequence numbers, so the OSN names one of them.
        kit.Process(Original(100));
        kit.Process(Original(102));                              // A misses 101
        kit.Process(Wire.Rtp(other, 500, 1, 111, 20));
        kit.Process(Wire.Rtp(other, 502, 1, 111, 20));           // B misses 501
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count >= 1);
        for (int i = 0; i < 10; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(20));
        }

        Assert.Contains(RepairKit.Nacks(kit.Path.Sent), n => n.MediaSsrc == Wire.PeerSsrc && n.Sequences.Contains(101));
        Assert.Contains(RepairKit.Nacks(kit.Path.Sent), n => n.MediaSsrc == other && n.Sequences.Contains(501));

        // The same CNAME for A and the RTX stream (SDES, RFC 3550 section 6.5.1), another for B.
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Sdes(Wire.PeerSsrc, "alpha"), Wire.Sdes(rtx, "alpha"), Wire.Sdes(other, "beta")));

        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, new byte[20], rtxSsrc: rtx));

        using RtpIncomingPacket a1 = await ReadAsync(kit);
        using RtpIncomingPacket a2 = await ReadAsync(kit);
        using RtpIncomingPacket b1 = await ReadAsync(kit);
        using RtpIncomingPacket b2 = await ReadAsync(kit);
        using RtpIncomingPacket recovered = await ReadAsync(kit);
        Assert.True(recovered.IsRecovered);
        Assert.Equal(Wire.PeerSsrc, recovered.Header.Ssrc);
        Assert.Equal(101, recovered.Header.SequenceNumber);
    }

    [Fact]
    public async Task Association3_NeedsTheSameCname_AndSettlesOnTheStreamThatAsked()
    {
        const uint other = 0x55555555;
        const uint rtx = 0x44444444;
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null) with
        {
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [Codecs.Opus(), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc), new RtpRemoteSource(other)]
                }
            ]
        });
        kit.Process(Original(100));
        kit.Process(Original(102));
        kit.Process(Wire.Rtp(other, 500, 1, 111, 20));
        kit.Process(Wire.Rtp(other, 502, 1, 111, 20));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count >= 1);

        // No CNAME known for the RTX SSRC: not associated, dropped, counted; and never read as a media source.
        kit.Process(RepairKit.Rtx(101, 7000, 101 * 960u, new byte[20], rtxSsrc: rtx));
        await FakePath.SettleAsync();
        Assert.Equal(1, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(4, kit.Receiver.Statistics.PacketsReceived);

        // Both streams share a CNAME with the RTX SSRC and both have the number outstanding: ambiguous.
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Sdes(Wire.PeerSsrc, "same"), Wire.Sdes(other, "same"), Wire.Sdes(rtx, "same")));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 200, 1, 111, 20));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 202, 1, 111, 20));        // A misses 201
        kit.Process(Wire.Rtp(other, 200, 1, 111, 20));
        kit.Process(Wire.Rtp(other, 202, 1, 111, 20));                // B misses 201 too
        for (int i = 0; i < 10; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(20));
        }

        // The transport never put 201 outstanding on both streams (RFC 4588 section 5.3), so the OSN names exactly one: the stream that asked.
        long before = kit.Transport.Statistics.RtxPacketsDropped;
        uint asked = RepairKit.Nacks(kit.Path.Sent).Where(static n => n.Sequences.Contains(201)).Select(static n => n.MediaSsrc).Distinct().Single();
        kit.Process(RepairKit.Rtx(201, 7001, 1, new byte[20], rtxSsrc: rtx));
        await FakePath.SettleAsync();
        Assert.Equal(before, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(1, kit.Receiver.Statistics.RecoveredPackets);
        Assert.Equal(asked, kit.Receiver.RemoteSsrcs.Intersect([asked]).Single());
    }

    [Fact]
    public async Task BeforeTheAssociationIsSettled_ANumberIsNeverRequestedOnTwoStreams_RFC4588Section5_3()
    {
        // Two sources of one section share sequence number 201 as a gap, and neither has an RTX SSRC yet. "The receiver MUST NOT have two outstanding
        // requests for the same packet sequence number in two different original streams before the association is resolved."
        const uint other = 0x55555555;
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null) with
        {
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [Codecs.Opus(), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc), new RtpRemoteSource(other)]
                }
            ]
        });
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 200, 1, 111, 20));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 202, 1, 111, 20));
        kit.Process(Wire.Rtp(other, 200, 1, 111, 20));
        kit.Process(Wire.Rtp(other, 202, 1, 111, 20));
        for (int i = 0; i < 30; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(20));
        }

        List<(uint MediaSsrc, List<ushort> Sequences)> nacks = RepairKit.Nacks(kit.Path.Sent);
        Assert.Contains(nacks, n => n.Sequences.Contains(201));
        Assert.Single(nacks.Select(static n => n.MediaSsrc).Distinct());      // only one stream asks for 201: the other waits
    }

    [Fact]
    public async Task AnRtxPacketNothingCanAssociate_IsDropped_NotDeliveredAsMediaAndNotCountedAsASkip()
    {
        // The section has two media sources, no FID, and no CNAME: nothing can say which original this RTX packet repairs.
        const uint other = 0x55555555;
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null) with
        {
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [Codecs.Opus(), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc), new RtpRemoteSource(other)]
                }
            ]
        });

        kit.Process(RepairKit.Rtx(1, 7000, 1, new byte[20], rtxSsrc: 0x44444444));
        await FakePath.SettleAsync();

        Assert.Equal(1, kit.Transport.Statistics.RtxPacketsDropped);
        Assert.Equal(0, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
    }

    [Fact]
    public async Task TheRtxFormat_IsNeverAPayloadTypeTheSectionTakesAsMedia()
    {
        await using TransportKit kit = await CreateAsync();

        Assert.False(kit.Receiver.ReceivesPayloadType(RepairKit.RtxPayloadType));
        Assert.True(kit.Receiver.TryGetPayload(RepairKit.RtxPayloadType, out RtpPayloadInfo info));
        Assert.True(info.IsRtx);
        Assert.Equal(111, info.AssociatedPayloadType);
    }

    [Fact]
    public async Task AnRtxFormat_WithoutAptOrNamingAnAbsentPayloadType_IsRefused()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        RtpCodecParameters noApt = RepairKit.RtxCodec() with { SdpFmtpLine = "rtx-time=3000" };
        RtpCodecParameters absent = RepairKit.RtxCodec(apt: 99);

        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus(), noApt] }] }));
        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus(), absent] }] }));
    }

    [Fact]
    public async Task ByeOfTheRtxSsrc_ForgetsItsAssociation_AndTheNextPacketAssociatesAgain()
    {
        await using TransportKit kit = await CreateAsync(rtxSsrc: null);
        kit.Process(Original(100));
        using (await ReadAsync(kit)) { }
        kit.Process(RepairKit.Rtx(99, 7000, 99 * 960u, new byte[20], rtxSsrc: 0x44444444));
        using (await ReadAsync(kit)) { }

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Bye(0x44444444)));
        kit.Process(RepairKit.Rtx(98, 7000, 98 * 960u, new byte[20], rtxSsrc: 0x66666666));

        // RFC 4588 section 5.3: "upon reception of original RTP packets with a new SSRC, the receiver MUST perform the SSRC association again."
        using RtpIncomingPacket again = await ReadAsync(kit);
        Assert.Equal(98, again.Header.SequenceNumber);
    }
}
