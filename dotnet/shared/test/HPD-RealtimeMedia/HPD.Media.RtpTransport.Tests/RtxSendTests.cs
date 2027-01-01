#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// RTX on the send side (design section 3.5, RFC 4588 sections 4, 5.2, 6.1 and 8.1): a NACK is answered with an RTX packet on the encoding's RTX
/// SSRC, with its own sequence number, the original's timestamp, marker and payload, and fresh transport values.
/// </summary>
public sealed class RtxSendTests
{
    private static byte[] NackOf(params ushort[] lost) => Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, lost));

    private static TransportKit Create(Func<RtpTransportOptions, RtpTransportOptions>? configure = null, bool nack = true, bool rtx = true, RtpRtxParameters? rtxParameters = null, RtpKeying? keying = null)
    {
        TransportKit kit = TransportKit.Create(keying, configure, negotiate: false);
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null, nack, rtxSend: rtx) with
        {
            Senders =
            [
                new RtpSenderParameters
                {
                    Sender = kit.Sender,
                    Codec = Codecs.Opus(nack),
                    AuxiliaryCodecs = [Codecs.TelephoneEvent()],
                    Mid = "0",
                    Rtx = rtx ? rtxParameters ?? new RtpRtxParameters(RepairKit.RtxPayloadType) : null
                }
            ]
        });
        return kit;
    }

    private static List<byte[]> OnSsrc(IEnumerable<byte[]> sent, uint ssrc) => [.. sent.Where(d => !Wire.IsRtcp(d) && Wire.Ssrc(d) == ssrc)];

    [Fact]
    public async Task ANackedPacket_GoesOutAsAnRtxPacket_OnTheRtxSsrc_WithTheOriginalSequenceNumberFirstInItsPayload()
    {
        await using TransportKit kit = Create();
        for (uint i = 0; i < 3; i++)
        {
            await kit.SendAsync(i * 960, length: 20 + (int)i, marker: i == 1);
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(3);
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;
        ushort wanted = Wire.Sequence(original[1]);

        kit.Process(NackOf(wanted));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(4);

        // RFC 4588 section 4, field by field, against the original (the second packet: marker set, 21-byte payload of 0x5A):
        byte[] rtx = sent[3];
        Assert.Equal(rtxSsrc, Wire.Ssrc(rtx));                                  // the RTX stream's own SSRC
        Assert.NotEqual(Wire.LocalSsrc, Wire.Ssrc(rtx));
        Assert.Equal(RepairKit.RtxPayloadType, rtx[1] & 0x7F);                  // the RTX payload type
        Assert.Equal(0x80, rtx[1] & 0x80);                                      // the marker bit of the original, copied
        Assert.Equal(Wire.Timestamp(original[1]), Wire.Timestamp(rtx));         // "MUST be set to the original timestamp"
        Assert.True(RtpWire.TryParse(rtx, out RtpWireView view));
        Assert.Equal(wanted, BinaryPrimitives.ReadUInt16BigEndian(rtx.AsSpan(view.PayloadOffset, 2)));   // the OSN comes first in the payload
        Assert.Equal(21, view.PayloadLength - 2);
        Assert.All(rtx.AsSpan(view.PayloadOffset + 2, view.PayloadLength - 2).ToArray(), static b => Assert.Equal(0x5A, b));
        Assert.Equal(1, kit.Sender.GetStatistics(0).RetransmittedPackets);
        Assert.Equal(1, kit.Sender.GetStatistics(0).RtxPacketsSent);
        Assert.Equal(3u, kit.Sender.GetStatistics(0).PacketCount);                    // the RTX packet is no media packet: the SR packet count stays
    }

    [Fact]
    public async Task TheRtxStream_HasItsOwnSequenceCounter_OneHigherPerRtxPacket()
    {
        await using TransportKit kit = Create();
        for (uint i = 0; i < 4; i++)
        {
            await kit.SendAsync(i * 960);
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(4);
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;

        kit.Process(NackOf(Wire.Sequence(original[0]), Wire.Sequence(original[2])));
        kit.Process(NackOf(Wire.Sequence(original[3])));
        await kit.Path.WaitForSentAsync(7);
        List<byte[]> rtx = OnSsrc(kit.Path.Sent, rtxSsrc);

        Assert.Equal(3, rtx.Count);
        Assert.Equal(new ushort[] { (ushort)(Wire.Sequence(rtx[0]) + 1), (ushort)(Wire.Sequence(rtx[0]) + 2) }, new[] { Wire.Sequence(rtx[1]), Wire.Sequence(rtx[2]) });
        Assert.NotEqual(Wire.Sequence(original[0]), Wire.Sequence(rtx[0]));    // a counter of its own, not the media's
    }

    [Fact]
    public async Task TheRtxPacket_CarriesTheAudioLevelOfTheOriginal_AndFreshMid()
    {
        await using TransportKit kit = Create();
        await kit.SendAsync(0, level: new RtpAudioLevel(33, voice: true));
        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(1);

        kit.Process(NackOf(Wire.Sequence(original[0])));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.True(RtpWire.TryParse(sent[1], out RtpWireView view));
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, sent[1], view);
        Assert.Equal(33, extensions.AudioLevel.Level);
        Assert.True(extensions.AudioLevel.Voice);
        Assert.Equal("0"u8.ToArray(), extensions.Mid.ToArray());
    }

    [Fact]
    public async Task ARepeatWithinOneRoundTrip_IsSkipped_AndALaterOneResends_WithAHundredMillisecondsBeforeAnRttIsKnown()
    {
        await using TransportKit kit = Create();
        await kit.SendAsync(0);
        ushort sequence = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);

        kit.Process(NackOf(sequence));
        await kit.Path.WaitForSentAsync(2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(99));
        kit.Process(NackOf(sequence));
        await FakePath.SettleAsync();
        Assert.Equal(2, kit.Path.SentCount);
        Assert.Equal(1, kit.Sender.GetStatistics(0).RetransmissionsSkipped);

        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        kit.Process(NackOf(sequence));
        await kit.Path.WaitForSentAsync(3);
        Assert.Equal(2, kit.Sender.GetStatistics(0).RetransmittedPackets);
    }

    [Fact]
    public async Task TheRepeatInterval_IsTheMeasuredRoundTrip()
    {
        await using TransportKit kit = Create();
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(20));
        await kit.SendAsync(0);
        ushort sequence = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);

        // A request within one measured round trip of the original's send is skipped (libwebrtc rtp_packet_history.cc): the first one comes after it.
        kit.Process(NackOf(sequence));
        await FakePath.SettleAsync();
        Assert.Equal(1, kit.Path.SentCount);
        kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        kit.Process(NackOf(sequence));
        await kit.Path.WaitForSentAsync(2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(19));
        kit.Process(NackOf(sequence));
        await FakePath.SettleAsync();
        Assert.Equal(2, kit.Path.SentCount);

        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        kit.Process(NackOf(sequence));
        await kit.Path.WaitForSentAsync(3);
    }

    [Fact]
    public async Task ThePacketIsKept_ForTheMaxAge_OrThreeRoundTrips_OrTheRtxTime_WhicheverIsLongest()
    {
        // A store of a one-second MaxAge. RFC 4588 section 8.1: rtx-time is how long the sender keeps a packet, from its first transmission.
        static RtpTransportOptions Short(RtpTransportOptions o) => o with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 512 } };

        await using (TransportKit plain = Create(Short))
        {
            await plain.SendAsync(0);
            ushort sequence = Wire.Sequence((await plain.Path.WaitForSentAsync(1))[0]);
            plain.Time.Advance(TimeSpan.FromMilliseconds(1500));
            plain.Process(NackOf(sequence));
            await FakePath.SettleAsync();
            Assert.Equal(1, plain.Path.SentCount);                                  // past MaxAge: gone
            Assert.Equal(1, plain.Sender.GetStatistics(0).RetransmissionsSkipped);
        }

        await using (TransportKit withRtxTime = Create(Short, rtxParameters: new RtpRtxParameters(RepairKit.RtxPayloadType, TimeSpan.FromSeconds(5))))
        {
            await withRtxTime.SendAsync(0);
            ushort sequence = Wire.Sequence((await withRtxTime.Path.WaitForSentAsync(1))[0]);
            withRtxTime.Time.Advance(TimeSpan.FromMilliseconds(4900));
            withRtxTime.Process(NackOf(sequence));
            await withRtxTime.Path.WaitForSentAsync(2);                              // within rtx-time: kept
        }

        await using (TransportKit slowPath = Create(Short))
        {
            slowPath.Transport.ReportIceRoundTrip(TimeSpan.FromSeconds(2));
            await slowPath.SendAsync(0);
            ushort sequence = Wire.Sequence((await slowPath.Path.WaitForSentAsync(1))[0]);
            slowPath.Time.Advance(TimeSpan.FromMilliseconds(5900));                  // 3 x 2 s = 6 s
            slowPath.Process(NackOf(sequence));
            await slowPath.Path.WaitForSentAsync(2);
        }
    }

    [Fact]
    public async Task ResendsAreLimitedToTheTargetRateTimes500Milliseconds_AndTheRestAreCountedSkipped()
    {
        // 8000 bit/s is 1000 bytes/s: 500 bytes in any 500 ms. Each packet is 12 + 20 bytes, so one RTX packet costs 34 bytes: 14 fit.
        await using TransportKit kit = Create(static o => o with { Congestion = new RtpCongestionOptions { FixedRate = 8000 } });
        for (uint i = 0; i < 20; i++)
        {
            await kit.SendAsync(i * 960);
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(20);
        kit.Process(NackOf([.. original.Select(Wire.Sequence)]));
        await FakePath.SettleAsync();

        Assert.Equal(14, kit.Sender.GetStatistics(0).RetransmittedPackets);
        Assert.Equal(6, kit.Sender.GetStatistics(0).RetransmissionsSkipped);

        // The window slides: 500 ms later the budget is whole again.
        kit.Time.Advance(TimeSpan.FromMilliseconds(600));
        kit.Process(NackOf(Wire.Sequence(original[19])));
        await SendPathTests.WaitUntilAsync(() => kit.Sender.GetStatistics(0).RetransmittedPackets == 15);
    }

    [Fact]
    public async Task APacketOfAnotherPayloadType_IsResentOnTheMediaSsrc_ByteForByte_BecauseNoRtxFormatIsPairedWithIt()
    {
        await using TransportKit kit = Create();
        await kit.SendAsync(0, payloadType: 101);              // a telephone event on the media SSRC and sequence space
        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(1);

        kit.Process(NackOf(Wire.Sequence(original[0])));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.Equal(original[0], sent[1]);
        Assert.Equal(0, kit.Sender.GetStatistics(0).RtxPacketsSent);
        Assert.Equal(1, kit.Sender.GetStatistics(0).RetransmittedPackets);
    }

    [Fact]
    public async Task WithoutRtx_ANackIsAnsweredOnTheMediaSsrc_AsBefore()
    {
        await using TransportKit kit = Create(rtx: false);
        await kit.SendAsync(0);
        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(1);

        kit.Process(NackOf(Wire.Sequence(original[0])));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.Equal(original[0], sent[1]);
        Assert.Null(kit.Sender.GetParameters().Encodings[0].RtxSsrc);
        Assert.False(kit.Transport.Feedback.SendRtx);
    }

    [Fact]
    public async Task RtxNeedsNackOnTheCodec_WithoutIt_NoRtxStreamExists()
    {
        await using TransportKit kit = Create(nack: false, rtx: true);

        Assert.Null(kit.Sender.GetParameters().Encodings[0].RtxSsrc);
        Assert.False(kit.Transport.Feedback.SendRtx);
    }

    [Fact]
    public async Task TheFeedbackSet_SaysRtxIsSent_OnlyWhenResendIsOnAndAFormatIsPaired()
    {
        await using TransportKit kit = Create();

        Assert.True(kit.Transport.Feedback.SendRtx);
        Assert.True(kit.Transport.Feedback.ResendOnNack);
    }

    [Fact]
    public async Task TheRtxPayloadType_IsNeverAnAuxiliaryCodec_SoItCannotGoOutOnTheMediaSsrc()
    {
        await using TransportKit kit = Create();

        ArgumentException failure = await Assert.ThrowsAsync<ArgumentException>(async () => await kit.SendAsync(0, payloadType: RepairKit.RtxPayloadType));

        Assert.Contains("not negotiated", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRtxPayloadType_MustDifferFromTheCodecAndEveryAuxiliaryType()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);

        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Rtx = new RtpRtxParameters(111) }]
        }));
        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), AuxiliaryCodecs = [Codecs.TelephoneEvent()], Rtx = new RtpRtxParameters(101) }]
        }));

        // The refusal comes before anything is applied: the sender is as it was.
        Assert.Null(kit.Sender.NegotiatedCodec);
        Assert.False(kit.Transport.Feedback.SendRtx);
    }

    [Fact]
    public async Task TheRtxSsrc_IsAssignedOnce_UniqueAmongTheTransportsSsrcs_AndReadOnlyInTheEncodings()
    {
        await using TransportKit kit = Create();
        RtpSendParameters parameters = kit.Sender.GetParameters();
        uint rtxSsrc = parameters.Encodings[0].RtxSsrc!.Value;

        Assert.NotEqual(0u, rtxSsrc);
        Assert.NotEqual(kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), rtxSsrc);
        Assert.Equal(rtxSsrc, kit.Sender.GetParameters().Encodings[0].RtxSsrc);       // applying again keeps it
        kit.Transport.Apply(NackGenerationTests.RtxParameters(kit, null, true, rtxSend: true));
        Assert.Equal(rtxSsrc, kit.Sender.GetParameters().Encodings[0].RtxSsrc);

        // The RTX SSRC is a local SSRC: no other sender may take it, nor may the media SSRC be moved onto it.
        Assert.Throws<ArgumentException>(() => kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = rtxSsrc }));
        Assert.Throws<ArgumentException>(() => kit.Sender.ReplaceSsrc(0, rtxSsrc));

        // Read-only: setParameters cannot change it and addTransceiver cannot give it.
        RtpSendParameters changed = kit.Sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => kit.Sender.SetParameters(changed with { Encodings = [changed.Encodings[0] with { RtxSsrc = rtxSsrc + 1 }] }));
        Assert.Throws<ArgumentException>(() => kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Encodings = [new RtpEncodingParameters { RtxSsrc = 77 }] }));
        RtpSendParameters same = kit.Sender.GetParameters();
        kit.Sender.SetParameters(same with { Encodings = [same.Encodings[0] with { MaxBitrate = 32000 }] });
        Assert.Equal(rtxSsrc, kit.Sender.GetParameters().Encodings[0].RtxSsrc);
    }

    [Fact]
    public async Task TheRtxSsrc_IsKeptByTheOutboundContexts_WhenSsrcsThatEndedMakeRoom()
    {
        // The 128-context limit evicts the contexts of SSRCs that are no longer local. The RTX SSRC is local, so its context stays and its SRTP index
        // is never reset (code review I-02).
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = Create(keying: left);
        await kit.SendAsync(0);
        IReadOnlyList<byte[]> first = await kit.Path.WaitForSentAsync(1);
        kit.Process(Protect(right, Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, Wire.Sequence(first[0])))));
        await kit.Path.WaitForSentAsync(2);
        uint rtxSsrc = kit.Sender.GetParameters().Encodings[0].RtxSsrc!.Value;

        for (int i = 0; i < 150; i++)
        {
            RtpSender other = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
            _ = other;
            kit.Transport.RemoveSender(other);
        }

        await kit.SendAsync(960);
        await kit.Path.WaitForSentAsync(3);
        Assert.Equal(0, kit.Transport.Statistics.SendDroppedPackets);
        Assert.Equal(rtxSsrc, kit.Sender.GetParameters().Encodings[0].RtxSsrc);
    }

    private static byte[] Protect(RtpKeying keys, byte[] rtcp)
    {
        IPacketProtector protector = keys.Factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, BinaryPrimitives.ReadUInt32BigEndian(rtcp.AsSpan(4, 4)));
        byte[] buffer = new byte[rtcp.Length + 64];
        rtcp.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, rtcp.Length, out int length));
        return buffer[..length];
    }
}
