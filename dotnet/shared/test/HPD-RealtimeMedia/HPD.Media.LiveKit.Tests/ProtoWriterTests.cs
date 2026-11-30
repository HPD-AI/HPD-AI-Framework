#nullable enable

using System.Buffers;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests;

public sealed class ProtoWriterTests
{
    [Theory]
    [InlineData(0u, "00")]
    [InlineData(1u, "01")]
    [InlineData(127u, "7f")]
    [InlineData(128u, "8001")]
    [InlineData(300u, "ac02")]
    [InlineData(16_383u, "ff7f")]
    [InlineData(16_384u, "808001")]
    [InlineData(uint.MaxValue, "ffffffff0f")]
    public void Varint32_UsesBase128LittleEndianGroups(uint value, string hex)
    {
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteVarint32(value)));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeVarint32Size(value));
    }

    [Theory]
    [InlineData(0ul, "00")]
    [InlineData(1ul << 35, "808080808001")]
    [InlineData(ulong.MaxValue, "ffffffffffffffffff01")]
    [InlineData(long.MaxValue, "ffffffffffffffff7f")]
    public void Varint64_EncodesUpToTenBytes(ulong value, string hex)
    {
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteVarint64(value)));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeVarint64Size(value));
    }

    [Theory]
    [InlineData(-1, "ffffffffffffffffff01")]
    [InlineData(int.MinValue, "80808080f8ffffffff01")]
    [InlineData(-2, "feffffffffffffffff01")]
    [InlineData(int.MaxValue, "ffffffff07")]
    public void Int32_NegativeValuesAreSignExtendedToTenBytes(int value, string hex)
    {
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteInt32(value)));
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteEnum(value)));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeInt32Size(value));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeEnumSize(value));
    }

    [Theory]
    [InlineData(0, 0u)]
    [InlineData(-1, 1u)]
    [InlineData(1, 2u)]
    [InlineData(-2, 3u)]
    [InlineData(int.MaxValue, 0xFFFF_FFFEu)]
    [InlineData(int.MinValue, 0xFFFF_FFFFu)]
    public void ZigZag32_MapsSignedToUnsigned(int value, uint encoded)
    {
        Assert.Equal(encoded, ProtoWriter.EncodeZigZag32(value));
        string hex = Write((ref ProtoWriter writer) => writer.WriteSInt32(value));
        Assert.Equal(Write((ref ProtoWriter writer) => writer.WriteVarint32(encoded)), hex);
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeSInt32Size(value));
        Assert.Equal(value, Read(hex, static (ref ProtoReader reader) => reader.ReadSInt32()));
    }

    [Theory]
    [InlineData(0L, 0ul)]
    [InlineData(-1L, 1ul)]
    [InlineData(1L, 2ul)]
    [InlineData(long.MaxValue, 0xFFFF_FFFF_FFFF_FFFEul)]
    [InlineData(long.MinValue, 0xFFFF_FFFF_FFFF_FFFFul)]
    public void ZigZag64_MapsSignedToUnsigned(long value, ulong encoded)
    {
        Assert.Equal(encoded, ProtoWriter.EncodeZigZag64(value));
        string hex = Write((ref ProtoWriter writer) => writer.WriteSInt64(value));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeSInt64Size(value));
        Assert.Equal(value, Read(hex, static (ref ProtoReader reader) => reader.ReadSInt64()));
    }

    [Fact]
    public void FixedWidthValues_AreLittleEndian()
    {
        Assert.Equal("78563412", Write((ref ProtoWriter writer) => writer.WriteFixed32(0x12345678)));
        Assert.Equal("efcdab9078563412", Write((ref ProtoWriter writer) => writer.WriteFixed64(0x1234567890ABCDEF)));
        Assert.Equal("ffffffff", Write((ref ProtoWriter writer) => writer.WriteSFixed32(-1)));
        Assert.Equal("0000000000000080", Write((ref ProtoWriter writer) => writer.WriteSFixed64(long.MinValue)));
        Assert.Equal("0000803f", Write((ref ProtoWriter writer) => writer.WriteFloat(1f)));
        Assert.Equal("00000000000004c0", Write((ref ProtoWriter writer) => writer.WriteDouble(-2.5)));
        Assert.Equal("00000080", Write((ref ProtoWriter writer) => writer.WriteFloat(-0f)));
    }

    [Fact]
    public void Bool_IsOneByteVarint()
    {
        Assert.Equal("01", Write((ref ProtoWriter writer) => writer.WriteBool(true)));
        Assert.Equal("00", Write((ref ProtoWriter writer) => writer.WriteBool(false)));
    }

    [Theory]
    [InlineData("", "00")]
    [InlineData("a", "0161")]
    [InlineData("é", "02c3a9")]
    [InlineData("€", "03e282ac")]
    [InlineData("😀", "04f09f9880")]
    public void String_IsLengthPrefixedUtf8(string value, string hex)
    {
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteString(value)));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeStringSize(value));
        Assert.Equal(value, Read(hex, static (ref ProtoReader reader) => reader.ReadString()));
    }

    [Fact]
    public void String_WithLoneSurrogate_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => Write((ref ProtoWriter writer) => writer.WriteString("a\uD800b")));
        Assert.Throws<ArgumentException>(() => ProtoWriter.ComputeStringSize("\uDC00"));
    }

    [Fact]
    public void Bytes_AreLengthPrefixed()
    {
        Assert.Equal("00", Write((ref ProtoWriter writer) => writer.WriteBytes([])));
        Assert.Equal("0300ff7f", Write((ref ProtoWriter writer) => writer.WriteBytes([0x00, 0xff, 0x7f])));
        Assert.Equal(1 + 300 + 1, ProtoWriter.ComputeBytesSize(new byte[300]));
    }

    [Theory]
    [InlineData(1, (int)ProtoWireType.Varint, "08")]
    [InlineData(2, (int)ProtoWireType.LengthDelimited, "12")]
    [InlineData(15, (int)ProtoWireType.Fixed32, "7d")]
    [InlineData(16, (int)ProtoWireType.LengthDelimited, "8201")]
    [InlineData(2047, (int)ProtoWireType.Fixed64, "f97f")]
    [InlineData(ProtoWriter.MaxFieldNumber, (int)ProtoWireType.Fixed32, "fdffffff0f")]
    public void Tag_CombinesFieldNumberAndWireType(int field, int wireType, string hex)
    {
        Assert.Equal(hex, Write((ref ProtoWriter writer) => writer.WriteTag(field, (ProtoWireType)wireType)));
        Assert.Equal(hex.Length / 2, ProtoWriter.ComputeTagSize(field));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ProtoWriter.MaxFieldNumber + 1)]
    public void Tag_OutsideTheFieldNumberRange_IsRejected(int field)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Write((ref ProtoWriter writer) => writer.WriteTag(field, ProtoWireType.Varint)));
    }

    [Fact]
    public void Writer_OverAStingyBufferWriter_ProducesTheSameBytes()
    {
        JoinResponse response = SampleMessages.LargeJoinResponse();
        byte[] expected = response.ToByteArray();

        var stingy = new StingyBufferWriter();
        var writer = new ProtoWriter(stingy);
        response.WriteTo(ref writer);
        writer.Flush();

        Assert.Equal(expected, stingy.Written.ToArray());
        Assert.Equal(response.CalculateSize(), expected.Length);
        Assert.True(stingy.Segments > 100);
    }

    [Fact]
    public void Writer_CountsBufferedAndCommittedBytes()
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new ProtoWriter(output);
        writer.WriteVarint32(300);
        Assert.Equal(2, writer.BytesWritten);
        Assert.Equal(0, output.WrittenCount);
        writer.Flush();
        Assert.Equal(2, output.WrittenCount);
        writer.WriteFixed64(1);
        writer.Flush();
        Assert.Equal(10, writer.BytesWritten);
        Assert.Equal(10, output.WrittenCount);
    }

    [Fact]
    public void WriteMessage_RejectsAMessageWhoseSizeDoesNotMatchWhatItWrites()
    {
        var output = new ArrayBufferWriter<byte>();
        Assert.Throws<InvalidOperationException>(() =>
        {
            var writer = new ProtoWriter(output);
            writer.WriteMessage(new LyingMessage());
        });
        Assert.Throws<InvalidOperationException>(() => new LyingMessage().ToByteArray());
    }

    [Fact]
    public void ToByteArray_OfAnEmptyMessage_IsEmpty()
    {
        Assert.Empty(new Ping().ToByteArray());
        Assert.Equal(0, new JoinRequest().CalculateSize());
    }

    private static string Write(WriteAction action)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new ProtoWriter(output);
        action(ref writer);
        writer.Flush();
        return Convert.ToHexStringLower(output.WrittenSpan);
    }

    private static T Read<T>(string hex, ReadFunc<T> read)
    {
        var reader = new ProtoReader(Convert.FromHexString(hex));
        T value = read(ref reader);
        Assert.True(reader.IsAtLimit);
        return value;
    }

    private delegate void WriteAction(ref ProtoWriter writer);

    private delegate T ReadFunc<T>(ref ProtoReader reader);

    // Hands out spans of exactly the requested size, so every value lands in a new segment.
    private sealed class StingyBufferWriter : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _inner = new();
        private byte[] _current = [];

        public int Segments { get; private set; }

        public ReadOnlySpan<byte> Written => _inner.WrittenSpan;

        public void Advance(int count)
        {
            _inner.Write(_current.AsSpan(0, count));
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Segments++;
            _current = new byte[Math.Max(sizeHint, 1)];
            return _current;
        }
    }

    // Claims three bytes but writes one.
    private sealed class LyingMessage : IProtoMessage
    {
        public int CalculateSize() => 3;

        public void MergeFrom(ref ProtoReader reader) => throw new NotSupportedException();

        public void WriteTo(ref ProtoWriter writer) => writer.WriteTag(1, ProtoWireType.Varint);
    }
}
