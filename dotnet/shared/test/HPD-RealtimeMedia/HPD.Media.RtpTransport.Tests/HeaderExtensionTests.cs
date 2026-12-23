#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The RFC 8285 extension writer and reader. The layouts follow the examples of RFC 8285 section 4.2 (one-byte form: ID and
/// length nibbles, 0xBEDE, padding to a 32-bit boundary) and section 4.3 (two-byte form: 0x100 and appbits, ID and length
/// bytes); the data bytes are the tests' own.
/// </summary>
public sealed class HeaderExtensionTests
{
    private const string Audio = RtpHeaderExtension.AudioLevelUri;
    private const string MidUri = RtpHeaderExtension.MidUri;

    private static RtpHeaderExtensionMap Map(bool allowMixed = false, params (int Id, string Uri)[] entries) =>
        RtpHeaderExtensionMap.Create(
            [.. entries.Select(static entry => new RtpHeaderExtension { Id = entry.Id, Uri = entry.Uri })],
            allowMixed);

    private static RtpHeaderExtensionMap Map(bool allowMixed, params RtpHeaderExtension[] entries) => RtpHeaderExtensionMap.Create(entries, allowMixed);

    private static RtpTransportValues Mid(string mid) => new() { Mid = Wire.Ascii(mid) };

    private static byte[] Plain(int payloadLength = 4) => Wire.Rtp(Wire.LocalSsrc, 7, 9000, payloadLength: payloadLength, fill: 0x77);

    private static byte[] Write(RtpHeaderExtensionMap map, byte[] packet, RtpExtensionValues values, string? mid, out int omitted) =>
        Write(map, packet, values, mid is null ? default : Mid(mid), out omitted);

    private static byte[] Write(RtpHeaderExtensionMap map, byte[] packet, RtpExtensionValues values, RtpTransportValues transport, out int omitted)
    {
        byte[] destination = new byte[packet.Length + 128];
        Assert.True(RtpHeaderExtensionWriter.TryWrite(map, packet, values, transport, destination, out int written, out omitted));
        return destination[..written];
    }

    [Fact]
    public void OneByteForm_WritesAudioLevelAndMid_AsInRfc8285Section42()
    {
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));
        byte[] packet = Write(map, Plain(), new RtpExtensionValues { AudioLevel = new RtpAudioLevel(20, voice: true) }, "0", out int omitted);

        Assert.Equal(0, omitted);
        Assert.Equal(0x90, packet[0]);                           // V=2, X=1
        Assert.Equal(0xBE, packet[12]);                          // "defined by profile" 0xBEDE, RFC 8285 section 4.2
        Assert.Equal(0xDE, packet[13]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)));  // 4 bytes of elements = 1 word
        Assert.Equal(0x10, packet[16]);                          // ID 1, len field 0 (one data byte)
        Assert.Equal(0x80 | 20, packet[17]);                     // RFC 6464: V bit and level
        Assert.Equal(0x40, packet[18]);                          // ID 4, len field 0
        Assert.Equal((byte)'0', packet[19]);
        Assert.Equal(12 + 4 + 4 + 4, packet.Length);
        Assert.Equal(Plain().AsSpan(12).ToArray(), packet.AsSpan(20).ToArray());
        Assert.Equal(Plain().AsSpan(1, 11).ToArray(), packet.AsSpan(1, 11).ToArray());
    }

    [Fact]
    public void OneByteForm_PadsTheBlockWithZeroBytesToAWordBoundary()
    {
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri));
        byte[] packet = Write(map, Plain(), new RtpExtensionValues { AudioLevel = new RtpAudioLevel(5, voice: false) }, null, out _);

        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)));
        Assert.Equal([0x10, 0x05, 0x00, 0x00], packet.AsSpan(16, 4).ToArray());
    }

    [Fact]
    public void Writer_LeavesThePacketAloneWhenNothingIsNegotiatedOrNoValueExists()
    {
        byte[] plain = Plain();
        Assert.Equal(plain, Write(RtpHeaderExtensionMap.Empty, plain, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(5, true) }, "0", out _));
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));
        Assert.Equal(plain, Write(map, plain, default, (string?)null, out _));
    }

    [Fact]
    public void Writer_MidOnly_WhenThereIsNoAudioLevelValue()
    {
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));
        byte[] packet = Write(map, Plain(), default, "audio-1", out _);

        Assert.Equal(0x46, packet[16]);                          // ID 4, 7 data bytes
        Assert.Equal(Wire.Ascii("audio-1"), packet.AsSpan(17, 7).ToArray());
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)));
    }

    [Fact]
    public void Writer_RejectsAPacketThatAlreadyCarriesAnExtensionOrCsrcs()
    {
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri));
        byte[] withExtension = Wire.Rtp(Wire.LocalSsrc, 1, 1, extension: Wire.OneByteExtension((2, [1])));
        byte[] withCsrc = Plain();
        withCsrc[0] |= 0x01;
        byte[] destination = new byte[256];

        Assert.False(RtpHeaderExtensionWriter.TryWrite(map, withExtension, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(1, true) }, default(RtpTransportValues), destination, out _, out _));
        Assert.False(RtpHeaderExtensionWriter.TryWrite(map, withCsrc, new RtpExtensionValues { AudioLevel = new RtpAudioLevel(1, true) }, default(RtpTransportValues), destination, out _, out _));
    }

    [Fact]
    public void TwoByteForm_IsUsedForAnElementThatNeedsIt_WhenMixingWasNegotiated()
    {
        // ID 20 does not fit the one-byte form (1-14): with extmap-allow-mixed the whole packet uses the two-byte form (RFC 8285 sections 4.3 and 6).
        RtpHeaderExtensionMap map = Map(true, (20, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));
        byte[] packet = Write(map, Plain(), new RtpExtensionValues { AudioLevel = new RtpAudioLevel(9, voice: true) }, "0", out int omitted);

        Assert.Equal(0, omitted);
        Assert.Equal(0x10, packet[12]);                          // 0x100 with appbits 0
        Assert.Equal(0x00, packet[13]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14)));       // 6 element bytes padded to 8
        Assert.Equal([20, 1, 0x89], packet.AsSpan(16, 3).ToArray());   // ID byte, length byte, data
        Assert.Equal([4, 1, (byte)'0'], packet.AsSpan(19, 3).ToArray());
        Assert.Equal(0, packet[22]);                             // padding
        Assert.Equal(0, packet[23]);
    }

    [Fact]
    public void ElementThatNeedsTheTwoByteForm_IsLeftOutAndCounted_WhenMixingWasNotNegotiated()
    {
        // RFC 8285 section 6: without extmap-allow-mixed a stream carries one form; the one-byte form is the one that must be supported.
        RtpHeaderExtensionMap map = Map(false, (20, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));
        byte[] packet = Write(map, Plain(), new RtpExtensionValues { AudioLevel = new RtpAudioLevel(9, voice: true) }, "0", out int omitted);

        Assert.Equal(1, omitted);
        Assert.Equal(0xBE, packet[12]);
        Assert.Equal(0x40, packet[16]);                          // only the mid is written
        Assert.Equal((byte)'0', packet[17]);
    }

    [Fact]
    public void MidLongerThanSixteenBytes_NeedsTheTwoByteForm()
    {
        string longMid = new('m', 20);
        RtpHeaderExtensionMap withMixing = Map(true, (4, RtpHeaderExtension.MidUri));
        RtpHeaderExtensionMap withoutMixing = Map(false, (4, RtpHeaderExtension.MidUri));

        byte[] mixed = Write(withMixing, Plain(), default, longMid, out int omittedMixed);
        byte[] one = Write(withoutMixing, Plain(), default, longMid, out int omittedOne);

        Assert.Equal(0, omittedMixed);
        Assert.Equal(0x10, mixed[12]);
        Assert.Equal([4, 20], mixed.AsSpan(16, 2).ToArray());
        Assert.Equal(1, omittedOne);
        Assert.Equal(Plain(), one);
    }

    private static RtpReceivedExtensionsSnapshot Read(RtpHeaderExtensionMap map, ushort profile, params byte[] block) =>
        RtpReceivedExtensionsSnapshot.Of(RtpHeaderExtensionReader.Read(map, profile, block));

    [Fact]
    public void Reader_FindsElementsOfBothForms_AndSkipsPadding()
    {
        RtpHeaderExtensionMap oneByteMap = Map(false, (1, Audio), (2, RtpHeaderExtension.RidUri));
        byte[] oneByte = [0x00, 0x10, 0xAA, 0x00, 0x21, 0xBB, 0xCC, 0x00];   // pad, ID 1 (1 byte), pad, ID 2 (2 bytes), pad
        RtpReceivedExtensionsSnapshot first = Read(oneByteMap, 0xBEDE, oneByte);
        Assert.Equal(0x2A, first.Level.Level);
        Assert.True(first.Level.Voice);
        Assert.Equal([0xBB, 0xCC], first.Rid);

        RtpHeaderExtensionMap twoByteMap = Map(true, (32, MidUri), (33, RtpHeaderExtension.RidUri));
        byte[] twoByte = [0x00, 0x20, 0x00, 0x21, 0x02, 0xDD, 0xEE];             // pad, ID 32 with no data, ID 33 with 2 bytes
        RtpReceivedExtensionsSnapshot second = Read(twoByteMap, 0x1000, twoByte);
        Assert.Equal([0xDD, 0xEE], second.Rid);
        Assert.Empty(second.Mid);                                                 // present with no data: nothing to route by
    }

    [Fact]
    public void Reader_AcceptsTheTwoByteProfileWithApplicationBits()
    {
        RtpHeaderExtensionMap map = Map(true, (5, Audio));
        byte[] block = [0x05, 0x01, 0x99, 0x00];
        Assert.Equal(0x19, Read(map, 0x1007, block).Level.Level);
        Assert.False(Read(map, 0x2000, block).Level.HasValue);                    // not a defined form
    }

    [Fact]
    public void Reader_IgnoresUnknownIds_AndIdZeroIsNeverAnElement()
    {
        RtpHeaderExtensionMap map = Map(false, (1, Audio));
        byte[] block = [0x30, 0x01, 0x10, 0x02, 0x00, 0x00, 0x00, 0x00];        // ID 3 (not in the map), ID 1
        Assert.Equal(2, Read(map, 0xBEDE, block).Level.Level);
        Assert.False(Read(map, 0xBEDE, [0x00, 0x00, 0x00, 0x00]).Level.HasValue);
    }

    [Fact]
    public void Reader_StopsAtIdZeroWithALength_KeepingTheElementsBefore()
    {
        // RFC 8285 section 4.1.2: an element with ID 0 and a length above 0 ends processing; only the elements before it count.
        RtpHeaderExtensionMap map = Map(false, (1, Audio), (4, MidUri));
        RtpReceivedExtensionsSnapshot read = Read(map, 0xBEDE, 0x10, 0x07, 0x01, 0xEE, 0x40, 0x31);   // ID 1; then 0x01 = ID 0, length field 1; then ID 4 after it
        Assert.Equal(7, read.Level.Level);
        Assert.Empty(read.Mid);
    }

    [Fact]
    public void Reader_StopsAtId15InTheOneByteForm_KeepingTheElementsBefore()
    {
        // RFC 8285 sections 4.1.2 and 4.2: ID 15 ends processing; the elements before it are considered.
        RtpHeaderExtensionMap map = Map(false, (1, Audio), (4, MidUri));
        RtpReceivedExtensionsSnapshot read = Read(map, 0xBEDE, 0x10, 0x07, 0xF0, 0x00, 0x40, 0x31);
        Assert.Equal(7, read.Level.Level);
        Assert.Empty(read.Mid);
    }

    [Fact]
    public void Reader_Id15IsAnOrdinaryIdInTheTwoByteForm()
    {
        RtpHeaderExtensionMap map = Map(true, (15, Audio));
        Assert.Equal(0x66, Read(map, 0x1000, 15, 0x01, 0x66, 0x00).Level.Level);
    }

    [Fact]
    public void Reader_StopsAtAnElementThatRunsPastTheBlock()
    {
        RtpHeaderExtensionMap one = Map(false, (1, Audio));
        RtpHeaderExtensionMap two = Map(true, (1, Audio));
        Assert.False(Read(one, 0xBEDE, 0x15, 0x01).Level.HasValue);
        Assert.False(Read(two, 0x1000, 0x01, 0x05, 0x01).Level.HasValue);
        Assert.False(Read(two, 0x1000, 0x01).Level.HasValue);
    }

    [Fact]
    public void Reader_TakesTheFirstElementOfARepeatedIdentifier_AndSkipsOnesWhoseLengthTheKindForbids()
    {
        RtpHeaderExtensionMap map = Map(false, (1, Audio), (2, RtpHeaderExtension.AbsoluteSendTimeUri));
        // ID 2 with 2 bytes (abs-send-time is 3: ignored); ID 1 twice; the first counts.
        RtpReceivedExtensionsSnapshot read = Read(map, 0xBEDE, 0x21, 0xAA, 0xBB, 0x10, 0x05, 0x10, 0x09);
        Assert.False(read.HasAbsoluteSendTime);
        Assert.Equal(5, read.Level.Level);
    }

    [Fact]
    public void Reader_ReadsNothingForADirectionTheTransportDoesNotReceive()
    {
        RtpHeaderExtensionMap map = RtpHeaderExtensionMap.Create(
            [new RtpHeaderExtension { Id = 1, Uri = Audio, Direction = RtpHeaderExtensionDirection.SendOnly }], false);
        Assert.False(Read(map, 0xBEDE, 0x10, 0x05, 0x00, 0x00).Level.HasValue);
    }

    [Fact]
    public void WriterThenReader_RoundTripTheValues()
    {
        RtpHeaderExtensionMap map = Map(false, (3, Audio), (9, MidUri));
        byte[] packet = Write(map, Plain(), new RtpExtensionValues { AudioLevel = new RtpAudioLevel(33, voice: false) }, "mid1", out _);

        Assert.True(RtpWire.TryParse(packet, out RtpWireView view));
        RtpReceivedExtensions read = RtpHeaderExtensionReader.Read(map, packet, view);
        Assert.True(read.AudioLevel.HasValue);
        Assert.Equal(33, read.AudioLevel.Level);
        Assert.False(read.AudioLevel.Voice);
        Assert.Equal(Wire.Ascii("mid1"), read.Mid.ToArray());
        Assert.Equal(4, view.PayloadLength);
    }

    [Fact]
    public void WireParser_AcceptsAPacketWhoseExtensionHoldsTheReservedId15()
    {
        // The packet is valid; only the elements from ID 15 on are ignored (RFC 8285 section 4.2, RFC 8834 section 4.1).
        byte[] packet = Wire.Rtp(Wire.PeerSsrc, 5, 100, extension: [0x10, 0x85, 0xF0, 0x01, 0x02, 0x03, 0x00, 0x00]);

        Assert.True(RtpWire.TryParse(packet, out RtpWireView view));
        RtpAudioLevel level = RtpHeaderExtensionReader.Read(Map(false, (1, Audio)), packet, view).AudioLevel;
        Assert.True(level.HasValue);
        Assert.Equal(5, level.Level);
        Assert.True(level.Voice);
    }

    [Fact]
    public void WireParser_RejectsMalformedStructure()
    {
        Assert.False(RtpWire.TryParse(new byte[8], out _));
        byte[] badVersion = Plain();
        badVersion[0] = 0x40;
        Assert.False(RtpWire.TryParse(badVersion, out _));
        byte[] truncatedExtension = Wire.Rtp(Wire.PeerSsrc, 1, 1, payloadLength: 0, extension: [0x10, 0x01, 0x00, 0x00]);
        BinaryPrimitives.WriteUInt16BigEndian(truncatedExtension.AsSpan(14), 9);
        Assert.False(RtpWire.TryParse(truncatedExtension, out _));
        byte[] badPadding = Plain();
        badPadding[0] |= 0x20;
        badPadding[^1] = 200;
        Assert.False(RtpWire.TryParse(badPadding, out _));
    }

    [Fact]
    public void Map_RefusesDuplicateIdsAndUrisAndIdsOutOfRange()
    {
        Assert.Throws<ArgumentException>(() => Map(false, (1, RtpHeaderExtension.AudioLevelUri), (1, RtpHeaderExtension.MidUri)));
        Assert.Throws<ArgumentException>(() => Map(false, (1, RtpHeaderExtension.AudioLevelUri), (2, RtpHeaderExtension.AudioLevelUri)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Map(false, (0, RtpHeaderExtension.AudioLevelUri)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Map(false, (256, RtpHeaderExtension.AudioLevelUri)));
    }

    [Fact]
    public void Map_HonorsTheDirectionOfEachExtension()
    {
        RtpHeaderExtensionMap map = RtpHeaderExtensionMap.Create(
            [
                new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.AudioLevelUri, Direction = RtpHeaderExtensionDirection.ReceiveOnly },
                new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri, Direction = RtpHeaderExtensionDirection.SendOnly }
            ],
            false);

        Assert.Equal(0, map.SendId(RtpHeaderExtensionKind.AudioLevel));
        Assert.Equal(1, map.ReceiveId(RtpHeaderExtensionKind.AudioLevel));
        Assert.Equal(4, map.SendId(RtpHeaderExtensionKind.Mid));
        Assert.Equal(0, map.ReceiveId(RtpHeaderExtensionKind.Mid));
        Assert.False(map.CanSend(RtpHeaderExtensionKind.AudioLevel));
        Assert.True(map.CanReceive(RtpHeaderExtensionKind.AudioLevel));
    }

    [Fact]
    public void MaximumBlockBytes_CoversTheWorstCaseOfTheNegotiatedExtensions()
    {
        RtpHeaderExtensionMap map = Map(false, (1, RtpHeaderExtension.AudioLevelUri), (4, RtpHeaderExtension.MidUri));

        Assert.Equal(0, RtpHeaderExtensionMap.Empty.MaximumBlockBytes(RtpMediaKind.Audio, 1));
        Assert.Equal(4 + 4, map.MaximumBlockBytes(RtpMediaKind.Audio, 1));          // 2 + 2 element bytes padded to 4, plus the block header
        Assert.Equal(4 + 20, map.MaximumBlockBytes(RtpMediaKind.Audio, 16));        // 2 + 17 = 19 padded to 20
        Assert.Equal(4 + 4, Map(false, (1, RtpHeaderExtension.AudioLevelUri)).MaximumBlockBytes(RtpMediaKind.Audio, 5));
    }
}

/// <summary>A copy of <see cref="RtpReceivedExtensions"/> that tests can hold (the real one points into the packet).</summary>
internal sealed record RtpReceivedExtensionsSnapshot(
    RtpAudioLevel Level,
    byte[] Mid,
    byte[] Rid,
    byte[] RepairedRid,
    bool HasTransportSequence,
    ushort TransportSequence,
    ushort RequestCount,
    bool RequestWithTiming,
    bool HasAbsoluteSendTime,
    uint AbsoluteSendTime)
{
    public static RtpReceivedExtensionsSnapshot Of(in RtpReceivedExtensions read) => new(
        read.AudioLevel,
        read.Mid.ToArray(),
        read.Rid.ToArray(),
        read.RepairedRid.ToArray(),
        read.HasTransportSequence,
        read.TransportSequence,
        read.FeedbackRequestCount,
        read.FeedbackRequestWithTiming,
        read.HasAbsoluteSendTime,
        read.AbsoluteSendTime);
}
