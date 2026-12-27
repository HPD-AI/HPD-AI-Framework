#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The header-extension registry (design 3.1, 12.1): every kind in the one-byte and two-byte forms, mixed forms, unknown URIs,
/// directions, the one-ID-space rules, and <c>MaximumBlockBytes</c>. Layouts: RFC 8285 sections 4.2 and 4.3 for the forms,
/// RFC 6464 for the audio level, draft-holmer-rmcat-transport-wide-cc-extensions-01 section 2.2 for the sequence number, the
/// webrtc.org <c>transport-wide-cc-02</c> text for its optional feedback request, the webrtc.org <c>abs-send-time</c> text for the
/// 24-bit 6.18 time, and RFC 8852 section 3.3 for the stream identifiers. The data bytes are the tests' own.
/// </summary>
public sealed class HeaderExtensionRegistryTests
{
    private static RtpHeaderExtension Ext(int id, string uri, RtpHeaderExtensionDirection direction = RtpHeaderExtensionDirection.SendReceive) =>
        new() { Id = id, Uri = uri, Direction = direction };

    private static RtpHeaderExtensionMap Map(bool allowMixed, params RtpHeaderExtension[] entries) => RtpHeaderExtensionMap.Create(entries, allowMixed);

    private static byte[] Plain() => Wire.Rtp(Wire.LocalSsrc, 7, 9000, payloadLength: 4, fill: 0x77);

    private static byte[] Write(RtpHeaderExtensionMap map, RtpExtensionValues values, RtpTransportValues transport, out int omitted)
    {
        byte[] plain = Plain();
        byte[] destination = new byte[plain.Length + 256];
        Assert.True(RtpHeaderExtensionWriter.TryWrite(map, plain, values, transport, destination, out int written, out omitted));
        return destination[..written];
    }

    private static RtpReceivedExtensionsSnapshot Read(RtpHeaderExtensionMap map, byte[] packet)
    {
        Assert.True(RtpWire.TryParse(packet, out RtpWireView view));
        return RtpReceivedExtensionsSnapshot.Of(RtpHeaderExtensionReader.Read(map, packet, view));
    }

    private static readonly RtpHeaderExtension[] AllKinds =
    [
        Ext(1, RtpHeaderExtension.AudioLevelUri),
        Ext(2, RtpHeaderExtension.MidUri),
        Ext(3, RtpHeaderExtension.TransportSequenceNumberUri),
        Ext(5, RtpHeaderExtension.AbsoluteSendTimeUri),
        Ext(6, RtpHeaderExtension.RidUri),
        Ext(7, RtpHeaderExtension.RepairedRidUri)
    ];

    private static RtpTransportValues EveryValue() => new()
    {
        Mid = Wire.Ascii("av"),
        HasTransportSequence = true,
        TransportSequence = 0xABCD,
        HasAbsoluteSendTime = true,
        AbsoluteSendTime = 0x123456,
        Rid = Wire.Ascii("hi"),
        RepairedRid = Wire.Ascii("lo")
    };

    [Fact]
    public void Registry_ResolvesEveryUriToItsKind_AndAnUnknownUriToNone()
    {
        Assert.Equal(RtpHeaderExtensionKind.AudioLevel, new RtpHeaderExtension { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.Mid, new RtpHeaderExtension { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:sdes:mid" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumber, new RtpHeaderExtension { Id = 1, Uri = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumberV2, new RtpHeaderExtension { Id = 1, Uri = "http://www.webrtc.org/experiments/rtp-hdrext/transport-wide-cc-02" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.AbsoluteSendTime, new RtpHeaderExtension { Id = 1, Uri = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.Rid, new RtpHeaderExtension { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id" }.Kind);
        Assert.Equal(RtpHeaderExtensionKind.RepairedRid, new RtpHeaderExtension { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id" }.Kind);
        Assert.Null(new RtpHeaderExtension { Id = 1, Uri = "urn:example:unknown" }.Kind);
        Assert.Null(RtpHeaderExtension.KindOf("urn:IETF:params:rtp-hdrext:sdes:mid"));      // ordinal, as URIs are
        Assert.Equal(RtpHeaderExtensionKind.Mid, RtpHeaderExtension.KindOf(RtpHeaderExtension.MidUri));
    }

    [Fact]
    public void EveryKindRoundTripsThroughTheOneByteForm_WithTheLayoutsOfTheirTexts()
    {
        RtpHeaderExtensionMap map = Map(false, AllKinds);
        byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, voice: true) }, EveryValue(), out int omitted);

        Assert.Equal(0, omitted);
        Assert.Equal(0xBE, packet[12]);
        Assert.Equal(0xDE, packet[13]);

        // Elements follow the order of the kinds. Each: one descriptor byte (ID << 4 | length - 1), then the data.
        byte[] expected =
        [
            0x10, 0x80 | 20,                         // ID 1 audio level: V=1, level 20 (RFC 6464)
            0x21, (byte)'a', (byte)'v',              // ID 2 mid "av"
            0x31, 0xAB, 0xCD,                        // ID 3 draft-01 sequence 0xABCD, big-endian (draft 2.2)
            0x52, 0x12, 0x34, 0x56,                  // ID 5 abs-send-time 0x123456, 24 bits big-endian
            0x61, (byte)'h', (byte)'i',              // ID 6 rid "hi"
            0x71, (byte)'l', (byte)'o'               // ID 7 repaired rid "lo"
        ];
        Assert.Equal(18, expected.Length);
        int words = (expected.Length + 3) / 4;
        Assert.Equal(words, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)));
        Assert.Equal(expected, packet.AsSpan(16, expected.Length).ToArray());
        Assert.All(packet.AsSpan(16 + expected.Length, (words * 4) - expected.Length).ToArray(), static b => Assert.Equal(0, b));

        RtpReceivedExtensionsSnapshot read = Read(map, packet);
        Assert.Equal(20, read.Level.Level);
        Assert.True(read.Level.Voice);
        Assert.Equal(Wire.Ascii("av"), read.Mid);
        Assert.True(read.HasTransportSequence);
        Assert.Equal(0xABCD, read.TransportSequence);
        Assert.True(read.HasAbsoluteSendTime);
        Assert.Equal(0x123456u, read.AbsoluteSendTime);
        Assert.Equal(Wire.Ascii("hi"), read.Rid);
        Assert.Equal(Wire.Ascii("lo"), read.RepairedRid);
        Assert.Equal(0, read.RequestCount);
    }

    [Fact]
    public void EveryKindRoundTripsThroughTheTwoByteForm_WhenAnIdentifierNeedsIt()
    {
        // The audio level takes ID 20, which the one-byte form cannot carry (RFC 8285 section 4.2): with mixing negotiated the whole packet is two-byte (section 6).
        RtpHeaderExtension[] kinds = [.. AllKinds];
        kinds[0] = Ext(20, RtpHeaderExtension.AudioLevelUri);
        RtpHeaderExtensionMap map = Map(true, kinds);
        byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, voice: true) }, EveryValue(), out int omitted);

        Assert.Equal(0, omitted);
        Assert.Equal(0x10, packet[12]);
        Assert.Equal(0x00, packet[13]);
        byte[] expected =
        [
            20, 1, 0x80 | 20,
            2, 2, (byte)'a', (byte)'v',
            3, 2, 0xAB, 0xCD,
            5, 3, 0x12, 0x34, 0x56,
            6, 2, (byte)'h', (byte)'i',
            7, 2, (byte)'l', (byte)'o'
        ];
        Assert.Equal(expected, packet.AsSpan(16, expected.Length).ToArray());

        RtpReceivedExtensionsSnapshot read = Read(map, packet);
        Assert.Equal(20, read.Level.Level);
        Assert.Equal(Wire.Ascii("av"), read.Mid);
        Assert.Equal(0xABCD, read.TransportSequence);
        Assert.Equal(0x123456u, read.AbsoluteSendTime);
        Assert.Equal(Wire.Ascii("hi"), read.Rid);
        Assert.Equal(Wire.Ascii("lo"), read.RepairedRid);
    }

    [Fact]
    public void WithoutMixing_AnElementThatNeedsTheTwoByteForm_IsOmittedAndTheRestKeepTheOneByteForm()
    {
        RtpHeaderExtensionMap map = Map(false, Ext(1, RtpHeaderExtension.AudioLevelUri), Ext(20, RtpHeaderExtension.AbsoluteSendTimeUri));
        byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(3, voice: false) }, new RtpTransportValues { HasAbsoluteSendTime = true, AbsoluteSendTime = 5 }, out int omitted);

        Assert.Equal(1, omitted);
        Assert.Equal(0xBE, packet[12]);
        Assert.Equal([0x10, 3, 0, 0], packet.AsSpan(16, 4).ToArray());
        Assert.False(Read(map, packet).HasAbsoluteSendTime);
    }

    [Fact]
    public void TransportSequenceV2_WritesTwoBytes_OrFourWithAFeedbackRequest()
    {
        RtpHeaderExtensionMap map = Map(false, Ext(3, RtpHeaderExtension.TransportSequenceNumberV2Uri));

        // transport-wide-cc-02: 16-bit sequence number; optionally a 16-bit request: the T bit and a 15-bit packet count.
        byte[] two = Write(map, default, new RtpTransportValues { HasTransportSequence = true, TransportSequence = 0x0102 }, out _);
        Assert.Equal([0x31, 0x01, 0x02, 0x00], two.AsSpan(16, 4).ToArray());
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(two.AsSpan(14)));
        RtpReceivedExtensionsSnapshot readTwo = Read(map, two);
        Assert.Equal(0x0102, readTwo.TransportSequence);
        Assert.Equal(0, readTwo.RequestCount);

        byte[] four = Write(map, default, new RtpTransportValues { HasTransportSequence = true, TransportSequence = 0x0102, FeedbackRequestCount = 0x0123, FeedbackRequestWithTiming = true }, out _);
        Assert.Equal([0x33, 0x01, 0x02, 0x81, 0x23, 0x00, 0x00, 0x00], four.AsSpan(16, 8).ToArray());
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(four.AsSpan(14)));
        RtpReceivedExtensionsSnapshot readFour = Read(map, four);
        Assert.Equal(0x0102, readFour.TransportSequence);
        Assert.Equal(0x0123, readFour.RequestCount);
        Assert.True(readFour.RequestWithTiming);

        byte[] noTiming = Write(map, default, new RtpTransportValues { HasTransportSequence = true, TransportSequence = 1, FeedbackRequestCount = 5 }, out _);
        Assert.Equal([0x33, 0x00, 0x01, 0x00, 0x05], noTiming.AsSpan(16, 5).ToArray());
        Assert.False(Read(map, noTiming).RequestWithTiming);
    }

    [Fact]
    public void TransportSequenceV2_ReadsAnElementOfAnyOtherLengthAsNoSequence()
    {
        RtpHeaderExtensionMap map = Map(false, Ext(3, RtpHeaderExtension.TransportSequenceNumberV2Uri));
        byte[] threeBytes = Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((3, [1, 2, 3])));
        Assert.False(Read(map, threeBytes).HasTransportSequence);
    }

    [Fact]
    public void Draft01WinsOverV02_WhenBothAreNegotiated_AndV02AloneIsUsed()
    {
        RtpHeaderExtensionMap both = Map(false, Ext(3, RtpHeaderExtension.TransportSequenceNumberUri), Ext(4, RtpHeaderExtension.TransportSequenceNumberV2Uri));

        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumber, both.TransportSequenceKind);
        Assert.Equal(3, both.SendId(RtpHeaderExtensionKind.TransportSequenceNumber));
        Assert.Equal(0, both.SendId(RtpHeaderExtensionKind.TransportSequenceNumberV2));
        Assert.Equal(0, both.ReceiveId(RtpHeaderExtensionKind.TransportSequenceNumberV2));
        Assert.Equal(2, both.Entries.Count);                                           // -02 is still listed
        byte[] packet = Write(both, default, new RtpTransportValues { HasTransportSequence = true, TransportSequence = 9 }, out _);
        Assert.Equal([0x31, 0x00, 0x09], packet.AsSpan(16, 3).ToArray());               // one element, draft-01's

        // A packet carrying only the ignored -02 element reads as no sequence number.
        byte[] v2Only = Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((4, [0, 7])));
        Assert.False(Read(both, v2Only).HasTransportSequence);

        RtpHeaderExtensionMap alone = Map(false, Ext(4, RtpHeaderExtension.TransportSequenceNumberV2Uri));
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumberV2, alone.TransportSequenceKind);
        Assert.True(Read(alone, v2Only).HasTransportSequence);
        Assert.Null(RtpHeaderExtensionMap.Empty.TransportSequenceKind);
    }

    [Fact]
    public void UnknownUris_AreHeldAndListed_ButNeverWrittenOrRead()
    {
        RtpHeaderExtensionMap map = Map(false, Ext(1, RtpHeaderExtension.AudioLevelUri), Ext(9, "urn:example:something-new"));

        Assert.Equal(2, map.Entries.Count);
        Assert.Equal("urn:example:something-new", map.Entries[1].Uri);
        byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(1, true) }, default, out _);
        Assert.Equal([0x10, 0x81, 0, 0], packet.AsSpan(16, 4).ToArray());               // only the audio level

        byte[] incoming = Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((9, [1, 2, 3]), (1, [0x05])));
        Assert.Equal(5, Read(map, incoming).Level.Level);                               // the unknown element is stepped over
    }

    [Fact]
    public void Directions_DecideWhatIsWrittenAndWhatIsRead()
    {
        RtpHeaderExtensionMap map = Map(
            false,
            Ext(1, RtpHeaderExtension.AudioLevelUri, RtpHeaderExtensionDirection.SendOnly),
            Ext(2, RtpHeaderExtension.AbsoluteSendTimeUri, RtpHeaderExtensionDirection.ReceiveOnly),
            Ext(3, RtpHeaderExtension.TransportSequenceNumberUri));

        Assert.True(map.CanSend(RtpHeaderExtensionKind.AudioLevel));
        Assert.False(map.CanReceive(RtpHeaderExtensionKind.AudioLevel));
        Assert.False(map.CanSend(RtpHeaderExtensionKind.AbsoluteSendTime));
        Assert.True(map.CanReceive(RtpHeaderExtensionKind.AbsoluteSendTime));
        Assert.True(map.CanSend(RtpHeaderExtensionKind.TransportSequenceNumber));
        Assert.True(map.CanReceive(RtpHeaderExtensionKind.TransportSequenceNumber));

        byte[] packet = Write(
            map,
            new RtpExtensionValues { AudioLevel = new RtpAudioLevel(9, true) },
            new RtpTransportValues { HasAbsoluteSendTime = true, AbsoluteSendTime = 1, HasTransportSequence = true, TransportSequence = 2 },
            out _);
        Assert.Equal([0x10, 0x89, 0x31, 0x00, 0x02, 0x00, 0x00, 0x00], packet.AsSpan(16, 8).ToArray());   // no abs-send-time: receive only

        byte[] incoming = Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((1, [0x05]), (2, [0, 0, 7])));
        RtpReceivedExtensionsSnapshot read = Read(map, incoming);
        Assert.False(read.Level.HasValue);                                              // send only: not read
        Assert.True(read.HasAbsoluteSendTime);
        Assert.Equal(7u, read.AbsoluteSendTime);
    }

    [Fact]
    public void Writer_HasNoFixedElementCount_EveryKindFitsInOnePacket()
    {
        RtpHeaderExtensionMap map = Map(false, [.. AllKinds, Ext(4, RtpHeaderExtension.TransportSequenceNumberV2Uri)]);
        byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, true) }, EveryValue(), out int omitted);

        RtpReceivedExtensionsSnapshot read = Read(map, packet);
        Assert.Equal(0, omitted);
        Assert.True(read.Level.HasValue);
        Assert.NotEmpty(read.Mid);
        Assert.True(read.HasTransportSequence);
        Assert.True(read.HasAbsoluteSendTime);
        Assert.NotEmpty(read.Rid);
        Assert.NotEmpty(read.RepairedRid);
    }

    [Fact]
    public void Writer_SkipsAnElementLongerThan255Bytes_AndCountsIt()
    {
        RtpHeaderExtensionMap map = Map(true, Ext(20, RtpHeaderExtension.RidUri), Ext(21, RtpHeaderExtension.MidUri));
        byte[] packet = Write(map, default, new RtpTransportValues { Rid = new byte[256], Mid = Wire.Ascii("0") }, out int omitted);

        Assert.Equal(1, omitted);
        Assert.Equal([21, 1, (byte)'0'], packet.AsSpan(16, 3).ToArray());
    }

    [Fact]
    public void MaximumBlockBytes_SumsEveryKindTheTransportMayWrite()
    {
        Assert.Equal(0, RtpHeaderExtensionMap.Empty.MaximumBlockBytes(RtpMediaKind.Audio, 0, 0));

        // One-byte elements: 1+1 level, 1+16 mid, 1+2 sequence, 1+3 send time, 1+8 rid, 1+8 repaired rid = 44, already a word multiple, plus the 4-byte header.
        RtpHeaderExtensionMap map = Map(false, AllKinds);
        Assert.Equal(4 + 44, map.MaximumBlockBytes(RtpMediaKind.Audio, 16, 8));

        // Kinds with no value to write (a zero-length identifier) add nothing: 2 + 3 + 4 = 9, padded to 12.
        Assert.Equal(4 + 12, map.MaximumBlockBytes(RtpMediaKind.Audio, 0, 0));
    }

    [Fact]
    public void MaximumBlockBytes_CountsTheFourByteSequenceOfV02_AndSkipsKindsTheTransportDoesNotSend()
    {
        RtpHeaderExtensionMap v2 = Map(false, Ext(3, RtpHeaderExtension.TransportSequenceNumberV2Uri));
        Assert.Equal(4 + 8, v2.MaximumBlockBytes(RtpMediaKind.Audio, 0));                                    // 1 + 4 = 5, padded to 8

        RtpHeaderExtensionMap receiveOnly = Map(false, Ext(3, RtpHeaderExtension.TransportSequenceNumberV2Uri, RtpHeaderExtensionDirection.ReceiveOnly));
        Assert.Equal(0, receiveOnly.MaximumBlockBytes(RtpMediaKind.Audio, 0));
    }

    [Fact]
    public void MaximumBlockBytes_TakesTheLargerForm_WhenMixingIsNegotiated_AndLeavesOutWhatCannotBeWrittenWhenItIsNot()
    {
        // Mid of 20 bytes needs the two-byte form.
        RtpHeaderExtensionMap withoutMixing = Map(false, Ext(1, RtpHeaderExtension.AudioLevelUri), Ext(4, RtpHeaderExtension.MidUri));
        Assert.Equal(4 + 4, withoutMixing.MaximumBlockBytes(RtpMediaKind.Audio, 20));                         // only the level fits: 2 bytes padded to 4

        RtpHeaderExtensionMap withMixing = Map(true, Ext(1, RtpHeaderExtension.AudioLevelUri), Ext(4, RtpHeaderExtension.MidUri));
        Assert.Equal(4 + 28, withMixing.MaximumBlockBytes(RtpMediaKind.Audio, 20));                           // two-byte: (2+1) + (2+20) = 25, padded to 28
        Assert.Equal(4 + 8, withMixing.MaximumBlockBytes(RtpMediaKind.Audio, 1));                             // one-byte: 2 + 2 = 4 vs two-byte 3 + 3 = 6; padded 8
    }

    [Fact]
    public void WrittenBlock_NeverExceedsMaximumBlockBytes()
    {
        foreach (bool mixed in new[] { false, true })
        {
            RtpHeaderExtensionMap map = Map(mixed, AllKinds);
            foreach (int midLength in new[] { 1, 8, 16, 17, 60 })
            {
                var transport = new RtpTransportValues
                {
                    Mid = new byte[midLength],
                    HasTransportSequence = true,
                    HasAbsoluteSendTime = true,
                    Rid = Wire.Ascii("r"),
                    RepairedRid = Wire.Ascii("q")
                };
                byte[] packet = Write(map, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(1, true) }, transport, out _);
                int block = packet.Length - Plain().Length;
                Assert.True(block <= map.MaximumBlockBytes(RtpMediaKind.Audio, midLength, 1), $"mixed={mixed} mid={midLength}: wrote {block}, maximum {map.MaximumBlockBytes(RtpMediaKind.Audio, midLength, 1)}");
            }
        }
    }

    [Fact]
    public void Map_OneIdSpace_RefusesTwoUrisOnOneIdAndOneUriOnTwoIds()
    {
        Assert.Throws<ArgumentException>(() => Map(false, Ext(3, RtpHeaderExtension.AbsoluteSendTimeUri), Ext(3, RtpHeaderExtension.TransportSequenceNumberUri)));
        Assert.Throws<ArgumentException>(() => Map(false, Ext(3, RtpHeaderExtension.AbsoluteSendTimeUri), Ext(4, RtpHeaderExtension.AbsoluteSendTimeUri)));
        Assert.Throws<ArgumentException>(() => Map(false, Ext(3, "urn:example:a"), Ext(3, "urn:example:b")));
    }

    [Fact]
    public void FourByteSequenceAndEveryOtherKind_RoundTripThroughTheTwoByteFormToo()
    {
        RtpHeaderExtensionMap map = Map(true, Ext(20, RtpHeaderExtension.TransportSequenceNumberV2Uri));
        byte[] packet = Write(map, default, new RtpTransportValues { HasTransportSequence = true, TransportSequence = 77, FeedbackRequestCount = 3 }, out _);

        Assert.Equal([20, 4, 0, 77, 0, 3], packet.AsSpan(16, 6).ToArray());
        RtpReceivedExtensionsSnapshot read = Read(map, packet);
        Assert.Equal(77, read.TransportSequence);
        Assert.Equal(3, read.RequestCount);
    }
}
