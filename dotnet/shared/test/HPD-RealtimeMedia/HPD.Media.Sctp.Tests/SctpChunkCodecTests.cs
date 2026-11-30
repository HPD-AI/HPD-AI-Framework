#nullable enable

using System.Buffers.Binary;
using System.Text;

namespace HPD.Media.Sctp.Tests;

public sealed class SctpChunkCodecTests
{
    [Fact]
    public void Crc32c_MatchesTheCastagnoliCheckValue()
    {
        // The standard CRC-32C check value of "123456789" (RFC 3720 appendix B.4 family).
        Assert.Equal(0xE3069283u, SctpCrc32c.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(0x8A9136AAu, SctpCrc32c.Compute(new byte[32]));
    }

    [Fact]
    public void Checksum_IsLittleEndianOverThePacketWithAZeroField()
    {
        byte[] packet = Packets.Build(0x01020304, Packets.Chunk((byte)SctpChunkType.CookieAck, 0, []));
        uint stored = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8));
        byte[] zeroed = packet.ToArray();
        zeroed.AsSpan(8, 4).Clear();
        Assert.Equal(SctpCrc32c.Compute(zeroed), stored);
        Assert.True(SctpCrc32c.Verify(packet));
        packet[^1] ^= 0x40;
        Assert.False(SctpCrc32c.Verify(packet));
        Assert.False(SctpCrc32c.Verify(new byte[11]));
    }

    [Fact]
    public void CommonHeader_RoundTrips()
    {
        byte[] packet = Packets.Build(0xCAFEBABE, Packets.Chunk((byte)SctpChunkType.CookieAck, 0, []));
        Assert.True(SctpCommonHeader.TryRead(packet, out SctpCommonHeader header));
        Assert.Equal(5000, header.SourcePort);
        Assert.Equal(5000, header.DestinationPort);
        Assert.Equal(0xCAFEBABEu, header.VerificationTag);
        Assert.False(SctpCommonHeader.TryRead(new byte[11], out _));
    }

    [Fact]
    public void Data_RoundTripsWithFlagsAndPadding()
    {
        byte[] buffer = new byte[256];
        var writer = new SctpPacketWriter(buffer, 5000, 5000, 7);
        Assert.True(writer.TryWriteData(0xFFFFFFFE, 100, 65535, 53, DataChunkView.FlagBeginning | DataChunkView.FlagUnordered, [1, 2, 3]));
        Assert.True(writer.TryWriteData(0xFFFFFFFF, 101, 0, 51, DataChunkView.FlagEnd, "x"u8));
        int length = writer.Finish();
        Assert.Equal(0, length % 4);
        var reader = new SctpChunkReader(buffer.AsSpan(0, length));
        Assert.True(reader.TryRead(out SctpChunk first));
        Assert.True(DataChunkView.TryParse(first.Flags, first.Value, out DataChunkView data));
        Assert.Equal(0xFFFFFFFEu, data.Tsn);
        Assert.Equal(100, data.StreamId);
        Assert.Equal(65535, data.Ssn);
        Assert.Equal(53u, data.Ppid);
        Assert.True(data.Beginning && data.Unordered && !data.End);
        Assert.Equal(new byte[] { 1, 2, 3 }, data.Payload.ToArray());
        Assert.True(reader.TryRead(out SctpChunk second));
        Assert.True(DataChunkView.TryParse(second.Flags, second.Value, out DataChunkView end));
        Assert.True(end.End && !end.Beginning && !end.Unordered);
        Assert.False(reader.TryRead(out _));
        Assert.False(reader.IsMalformed);
    }

    [Fact]
    public void Init_RoundTripsEveryParameter()
    {
        byte[] cookie = Enumerable.Range(0, 37).Select(i => (byte)i).ToArray();
        byte[] value = new byte[InitChunkWriter.ValueLength(cookie.Length, 0, preservative: true)];
        InitChunkWriter.Write(value, 0x11223344, 131072, 1024, 2048, 0xABCDEF01, cookie, [], 2500);
        Assert.True(InitChunkView.TryParse(value, out InitChunkView init));
        Assert.Equal(0x11223344u, init.InitiateTag);
        Assert.Equal(131072u, init.AdvertisedReceiverWindow);
        Assert.Equal(1024, init.OutboundStreams);
        Assert.Equal(2048, init.InboundStreams);
        Assert.Equal(0xABCDEF01u, init.InitialTsn);
        Assert.Equal(cookie, init.StateCookie.ToArray());
        Assert.True(init.SupportsForwardTsn);
        Assert.True(init.SupportsReconfig);
        Assert.Equal(2500u, init.CookiePreservativeMs);
    }

    [Fact]
    public void Init_RejectsTruncationAndMalformedParameters()
    {
        Assert.False(InitChunkView.TryParse(new byte[15], out _));
        byte[] value = new byte[16 + 6];
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(16), 7);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(18), 40); // longer than what is left
        Assert.False(InitChunkView.TryParse(value, out _));
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(18), 3); // shorter than a parameter header
        Assert.False(InitChunkView.TryParse(value, out _));
    }

    [Fact]
    public void Sack_RoundTripsGapsAndDuplicates()
    {
        byte[] value = new byte[12 + 8 + 4];
        BinaryPrimitives.WriteUInt32BigEndian(value, 1000);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(4), 65536);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(14), 3);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(16), 5);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(18), 9);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(20), 998);
        Assert.True(SackChunkView.TryParse(value, out SackChunkView sack));
        Assert.Equal(1000u, sack.CumulativeTsnAck);
        Assert.Equal(65536u, sack.AdvertisedReceiverWindow);
        Assert.Equal(2, sack.GapBlockCount);
        Assert.Equal(((ushort)2, (ushort)3), sack.GapBlock(0));
        Assert.Equal(((ushort)5, (ushort)9), sack.GapBlock(1));
        Assert.Equal(1, sack.DuplicateCount);
        Assert.Equal(998u, sack.Duplicate(0));
    }

    [Theory]
    [InlineData(0, 3)] // a gap may not start at the cumulative ack
    [InlineData(4, 3)] // end before start
    [InlineData(2, 6)] // overlaps the next block (5-9)
    public void Sack_RejectsInvalidGapBlocks(int start, int end)
    {
        byte[] value = new byte[12 + 8];
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(12), (ushort)start);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(14), (ushort)end);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(16), 5);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(18), 9);
        Assert.False(SackChunkView.TryParse(value, out _));
    }

    [Fact]
    public void Sack_RejectsCountsBeyondTheChunk()
    {
        byte[] value = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(8), 1);
        Assert.False(SackChunkView.TryParse(value, out _));
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(10), 1);
        Assert.False(SackChunkView.TryParse(value, out _));
        Assert.False(SackChunkView.TryParse(new byte[11], out _));
    }

    [Fact]
    public void ForwardTsn_RoundTripsStreamsAndRejectsOddLengths()
    {
        byte[] value = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(value, 77);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(4), 100);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(6), 9);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(8), 101);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(10), 3);
        Assert.True(ForwardTsnChunkView.TryParse(value, out ForwardTsnChunkView forward));
        Assert.Equal(77u, forward.NewCumulativeTsn);
        Assert.Equal(2, forward.StreamCount);
        Assert.Equal(((ushort)101, (ushort)3), forward.Stream(1));
        Assert.False(ForwardTsnChunkView.TryParse(new byte[3], out _));
        Assert.False(ForwardTsnChunkView.TryParse(new byte[6], out _));
    }

    [Fact]
    public void Data_RejectsATruncatedHeader() => Assert.False(DataChunkView.TryParse(0, new byte[11], out _));

    [Fact]
    public void CauseChunks_AndShutdown_RoundTrip()
    {
        byte[] buffer = new byte[128];
        var writer = new SctpPacketWriter(buffer, 5000, 5000, 9);
        Assert.True(writer.TryWriteCause(SctpChunkType.Abort, 1, SctpErrorCause.UserInitiatedAbort, "bye"u8));
        Assert.True(writer.TryWriteShutdown(0x01020304));
        Assert.True(writer.TryWriteEmpty(SctpChunkType.ShutdownAck));
        Assert.True(writer.TryWriteEmpty(SctpChunkType.ShutdownComplete, 1));
        Assert.True(writer.TryWriteEmpty(SctpChunkType.CookieAck));
        byte[] packet = buffer.AsSpan(0, writer.Finish()).ToArray();
        var chunks = Packets.Chunks(packet).ToList();
        Assert.Equal([(byte)SctpChunkType.Abort, (byte)SctpChunkType.Shutdown, (byte)SctpChunkType.ShutdownAck, (byte)SctpChunkType.ShutdownComplete, (byte)SctpChunkType.CookieAck], chunks.Select(c => c.Type));
        var causes = new SctpTlvReader(chunks[0].Value);
        Assert.True(causes.TryRead(out ushort cause, out ReadOnlySpan<byte> info, out _));
        Assert.Equal(SctpErrorCause.UserInitiatedAbort, cause);
        Assert.Equal("bye", Encoding.ASCII.GetString(info));
        Assert.Equal(1, chunks[0].Flags);
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32BigEndian(chunks[1].Value));
    }

    [Fact]
    public void ChunkReader_StopsAtMalformedLengths()
    {
        byte[] packet = Packets.Build(1, Packets.Chunk((byte)SctpChunkType.CookieAck, 0, []));
        byte[] tooLong = packet.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(tooLong.AsSpan(14), 400);
        var reader = new SctpChunkReader(tooLong);
        Assert.False(reader.TryRead(out _));
        Assert.True(reader.IsMalformed);

        byte[] tooShort = packet.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(tooShort.AsSpan(14), 2);
        reader = new SctpChunkReader(tooShort);
        Assert.False(reader.TryRead(out _));
        Assert.True(reader.IsMalformed);

        byte[] trailing = [.. packet, 0, 0];
        reader = new SctpChunkReader(trailing);
        Assert.True(reader.TryRead(out _));
        Assert.False(reader.TryRead(out _));
        Assert.True(reader.IsMalformed);
    }

    [Fact]
    public void Writer_RefusesChunksThatDoNotFit()
    {
        byte[] buffer = new byte[32];
        var writer = new SctpPacketWriter(buffer, 5000, 5000, 1);
        Assert.False(writer.TryWriteData(1, 0, 0, 53, 3, new byte[8]));
        Assert.True(writer.TryWriteData(1, 0, 0, 53, 3, new byte[4]));
        Assert.Equal(0, writer.Remaining);
    }

    [Fact]
    public void StateCookie_RoundTripsAndRejectsTamperingOrAnotherKey()
    {
        byte[] key = new byte[32];
        key[0] = 1;
        var cookie = new SctpStateCookie
        {
            CreatedAtMs = 1_700_000_000_000,
            LifespanMs = 60000,
            LocalTag = 1,
            PeerTag = 2,
            LocalInitialTsn = 3,
            PeerInitialTsn = 4,
            PeerReceiverWindow = 5,
            PeerOutboundStreams = 6,
            PeerInboundStreams = 7,
            PeerSupportsForwardTsn = true,
            PeerSupportsReconfig = false,
            LocalTieTag = 8,
            PeerTieTag = 9,
            LocalOutboundStreams = 10,
            LocalInboundStreams = 11
        };
        byte[] bytes = new byte[SctpStateCookie.Length];
        cookie.Write(bytes, key);
        Assert.True(SctpStateCookie.TryRead(bytes, key, out SctpStateCookie read));
        Assert.Equal(cookie, read);

        for (int i = 0; i < bytes.Length; i++)
        {
            byte[] tampered = bytes.ToArray();
            tampered[i] ^= 0x01;
            Assert.False(SctpStateCookie.TryRead(tampered, key, out _));
        }

        byte[] otherKey = key.ToArray();
        otherKey[31] = 9;
        Assert.False(SctpStateCookie.TryRead(bytes, otherKey, out _));
        Assert.False(SctpStateCookie.TryRead(bytes.AsSpan(0, bytes.Length - 1), key, out _));
    }

    [Fact]
    public void SerialArithmetic_Wraps()
    {
        Assert.True(Serial.Lt(0xFFFFFFFFu, 0u));
        Assert.True(Serial.Gt(5u, 0xFFFFFFF0u));
        Assert.True(Serial.Le(7u, 7u));
        Assert.True(Serial.Lt((ushort)65535, (ushort)0));
        Assert.True(Serial.Gt((ushort)2, (ushort)65530));
    }

    [Fact]
    public void TsnSet_FindsRunsAcrossWordsAndTheWrap()
    {
        var set = new TsnSet();
        uint baseTsn = 0xFFFFFFC0;
        foreach (uint offset in new uint[] { 2, 3, 4, 70, 71, 200 })
        {
            set.Add(baseTsn + offset);
        }

        Assert.True(set.TryFindNext(baseTsn + 1, baseTsn + 300, present: true, out uint first));
        Assert.Equal(baseTsn + 2, first);
        Assert.True(set.TryFindNext(first, baseTsn + 300, present: false, out uint hole));
        Assert.Equal(baseTsn + 5, hole);
        Assert.True(set.TryFindNext(hole, baseTsn + 300, present: true, out uint second));
        Assert.Equal(baseTsn + 70, second);
        Assert.True(set.TryFindNext(baseTsn + 72, baseTsn + 300, present: true, out uint third));
        Assert.Equal(baseTsn + 200, third);
        Assert.False(set.TryFindNext(baseTsn + 201, baseTsn + 300, present: true, out _));
    }
}
