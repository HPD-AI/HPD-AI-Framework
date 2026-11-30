#nullable enable

using System.Buffers;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests;

public sealed class ProtoReaderTests
{
    [Fact]
    public void Int32_ReadsTheTenByteNegativeEncoding()
    {
        Assert.Equal(-1, Read("ffffffffffffffffff01", static (ref ProtoReader r) => r.ReadInt32()));
        Assert.Equal(int.MinValue, Read("80808080f8ffffffff01", static (ref ProtoReader r) => r.ReadInt32()));
        Assert.Equal(-1, Read("ffffffffffffffffff01", static (ref ProtoReader r) => r.ReadEnum()));
    }

    [Fact]
    public void Int32_TruncatesAFiveByteVarint_LikeOtherProtobufParsers()
    {
        Assert.Equal(-1, Read("ffffffff0f", static (ref ProtoReader r) => r.ReadInt32()));
        Assert.Equal(uint.MaxValue, Read("ffffffff0f", static (ref ProtoReader r) => r.ReadUInt32()));
    }

    [Fact]
    public void Bool_IsTrueForAnyNonZeroVarint()
    {
        Assert.True(Read("02", static (ref ProtoReader r) => r.ReadBool()));
        Assert.True(Read("8001", static (ref ProtoReader r) => r.ReadBool()));
        Assert.False(Read("00", static (ref ProtoReader r) => r.ReadBool()));
    }

    [Fact]
    public void FixedWidthValues_ReadLittleEndian()
    {
        Assert.Equal(0x12345678u, Read("78563412", static (ref ProtoReader r) => r.ReadFixed32()));
        Assert.Equal(-1, Read("ffffffff", static (ref ProtoReader r) => r.ReadSFixed32()));
        Assert.Equal(long.MinValue, Read("0000000000000080", static (ref ProtoReader r) => r.ReadSFixed64()));
        Assert.Equal(1f, Read("0000803f", static (ref ProtoReader r) => r.ReadFloat()));
        Assert.Equal(-2.5, Read("00000000000004c0", static (ref ProtoReader r) => r.ReadDouble()));
        Assert.Equal(0x1234567890ABCDEFul, Read("efcdab9078563412", static (ref ProtoReader r) => r.ReadFixed64()));
    }

    [Fact]
    public void Bytes_EmptyAllocatesNothing()
    {
        Assert.True(Read("00", static (ref ProtoReader r) => r.ReadBytes()).IsEmpty);
        Assert.Equal(new byte[] { 0, 255 }, Read("0200ff", static (ref ProtoReader r) => r.ReadBytes()).ToArray());
    }

    [Theory]
    [InlineData("80", (int)ProtoFormatError.Truncated)]
    [InlineData("ffff", (int)ProtoFormatError.Truncated)]
    [InlineData("ffffffffffffffffff02", (int)ProtoFormatError.MalformedVarint)]
    [InlineData("ffffffffffffffffff7f", (int)ProtoFormatError.MalformedVarint)]
    [InlineData("ffffffffffffffffffff01", (int)ProtoFormatError.MalformedVarint)]
    public void Varint_Malformed_IsRejected(string hex, int error)
    {
        AssertRejected(hex, (ProtoFormatError)error, static (ref ProtoReader r) => r.ReadVarint64());
    }

    [Theory]
    [InlineData("00", (int)ProtoFormatError.InvalidTag)]
    [InlineData("07", (int)ProtoFormatError.InvalidTag)]
    [InlineData("0e", (int)ProtoFormatError.InvalidWireType)]
    [InlineData("0f", (int)ProtoFormatError.InvalidWireType)]
    [InlineData("808080808001", (int)ProtoFormatError.InvalidTag)]
    public void Tag_Invalid_IsRejected(string hex, int error)
    {
        AssertRejected(hex, (ProtoFormatError)error, static (ref ProtoReader r) => r.ReadTag());
    }

    [Fact]
    public void Tag_AtTheEnd_IsZero()
    {
        var reader = new ProtoReader([]);
        Assert.Equal(0u, reader.ReadTag());
    }

    [Theory]
    [InlineData("785634")]
    [InlineData("00")]
    public void Fixed32_Truncated_IsRejected(string hex)
    {
        AssertRejected(hex, ProtoFormatError.Truncated, static (ref ProtoReader r) => r.ReadFixed32());
    }

    [Theory]
    [InlineData("0500")]
    [InlineData("01")]
    [InlineData("ffffffff07")]
    public void Length_LongerThanTheInput_IsRejected(string hex)
    {
        AssertRejected(hex, ProtoFormatError.LengthOutOfRange, static (ref ProtoReader r) => r.ReadString());
        AssertRejected(hex, ProtoFormatError.LengthOutOfRange, static (ref ProtoReader r) => r.ReadBytes());
    }

    [Fact]
    public void Length_AboveInt32_IsRejected()
    {
        AssertRejected("8080808010", ProtoFormatError.LengthOutOfRange, static (ref ProtoReader r) => r.ReadLength());
        AssertRejected("ffffffffffffffffff01", ProtoFormatError.LengthOutOfRange, static (ref ProtoReader r) => r.ReadLength());
    }

    [Theory]
    [InlineData("01ff")]
    [InlineData("02c328")]
    [InlineData("03eda080")]
    public void String_InvalidUtf8_IsRejected(string hex)
    {
        AssertRejected(hex, ProtoFormatError.InvalidUtf8, static (ref ProtoReader r) => r.ReadString());
    }

    [Fact]
    public void NestedMessage_LongerThanItsParent_IsRejected()
    {
        // SignalRequest.offer (field 1) of length 3 holding SessionDescription.sdp (field 2) claiming 5 bytes.
        AssertRejected("0a0312056162", ProtoFormatError.LengthOutOfRange, static (ref ProtoReader r) => SignalRequest.ReadFrom(ref r));
    }

    [Fact]
    public void Message_TruncatedAnywhere_IsRejectedWithoutReadingPastTheInput()
    {
        byte[] full = SampleMessages.LargeJoinResponse().ToByteArray();
        for (int length = 1; length < full.Length; length++)
        {
            byte[] truncated = full[..length];
            try
            {
                JoinResponse.Parse(truncated);
            }
            catch (ProtoFormatException exception)
            {
                Assert.True(exception.Position <= length);
                continue;
            }

            // A cut on a field boundary is a valid shorter message; it must re-encode to the cut bytes.
            Assert.Equal(truncated, JoinResponse.Parse(truncated).ToByteArray());
        }
    }

    [Fact]
    public void Message_RandomInput_EitherParsesOrThrowsProtoFormatException()
    {
        var random = new Random(1234);
        byte[] seed = SampleMessages.LargeJoinResponse().ToByteArray();
        for (int i = 0; i < 2000; i++)
        {
            byte[] input = (byte[])seed.Clone();
            int flips = 1 + random.Next(8);
            for (int f = 0; f < flips; f++)
            {
                input[random.Next(input.Length)] = (byte)random.Next(256);
            }

            try
            {
                SignalResponse.Parse(input);
                JoinResponse.Parse(input);
            }
            catch (ProtoFormatException)
            {
            }
        }
    }

    [Fact]
    public void UnknownFields_OfEveryWireType_AreSkippedAndCounted()
    {
        var data = new ArrayBufferWriter<byte>();
        var writer = new ProtoWriter(data);
        writer.WriteTag(50, ProtoWireType.Varint);
        writer.WriteInt32(-1);
        writer.WriteTag(1, ProtoWireType.Varint);
        writer.WriteInt64(1234);
        writer.WriteTag(51, ProtoWireType.Fixed64);
        writer.WriteFixed64(7);
        writer.WriteTag(52, ProtoWireType.LengthDelimited);
        writer.WriteBytes([1, 2, 3]);
        writer.WriteTag(53, ProtoWireType.StartGroup);
        writer.WriteTag(1, ProtoWireType.Varint);
        writer.WriteInt32(5);
        writer.WriteTag(2, ProtoWireType.StartGroup);
        writer.WriteTag(2, ProtoWireType.EndGroup);
        writer.WriteTag(53, ProtoWireType.EndGroup);
        writer.WriteTag(54, ProtoWireType.Fixed32);
        writer.WriteFixed32(9);
        writer.WriteTag(2, ProtoWireType.Varint);
        writer.WriteInt64(42);
        writer.Flush();

        var reader = new ProtoReader(data.WrittenSpan);
        Ping ping = Ping.ReadFrom(ref reader);

        Assert.Equal(1234, ping.Timestamp);
        Assert.Equal(42, ping.Rtt);
        Assert.Equal(5, ping.UnknownFieldCount);
        Assert.Equal(5, reader.SkippedFieldCount);
        Assert.True(reader.IsAtLimit);

        // Unknown fields are not kept: re-encoding writes only the known ones.
        Assert.Equal(new Ping { Timestamp = 1234, Rtt = 42 }.ToByteArray(), ping.ToByteArray());
    }

    [Fact]
    public void UnknownFields_InNestedMessages_AreCountedWhereTheyAppear()
    {
        // JoinRequest { client_info { 99: 1 }, 99: 2 }
        JoinRequest request = Parse<JoinRequest>("0a039806019806 02".Replace(" ", ""), out int skipped);

        Assert.Equal(1, request.UnknownFieldCount);
        Assert.Equal(1, request.ClientInfo!.UnknownFieldCount);
        Assert.Equal(2, skipped);
    }

    [Fact]
    public void KnownField_WithAnotherWireType_IsSkippedAsUnknown()
    {
        // Ping.timestamp (1) as length-delimited instead of varint, then Ping.rtt (2) = 3.
        Ping ping = Parse<Ping>("0a020102 1003".Replace(" ", ""), out int skipped);

        Assert.Equal(0, ping.Timestamp);
        Assert.Equal(3, ping.Rtt);
        Assert.Equal(1, skipped);
    }

    [Theory]
    [InlineData("1c", (int)ProtoFormatError.UnexpectedEndGroup)]
    [InlineData("1b", (int)ProtoFormatError.Truncated)]
    [InlineData("1b0801", (int)ProtoFormatError.Truncated)]
    [InlineData("1b24", (int)ProtoFormatError.MismatchedEndGroup)]
    [InlineData("1b2b1c", (int)ProtoFormatError.MismatchedEndGroup)]
    public void Groups_Malformed_AreRejected(string hex, int error)
    {
        AssertRejected(hex, (ProtoFormatError)error, static (ref ProtoReader r) => Ping.ReadFrom(ref r));
    }

    [Fact]
    public void Groups_NestedDeeperThanTheLimit_AreRejected()
    {
        string open = string.Concat(Enumerable.Repeat("1b", 65));
        string close = string.Concat(Enumerable.Repeat("1c", 65));
        AssertRejected(open + close, ProtoFormatError.RecursionLimitExceeded, static (ref ProtoReader r) => Ping.ReadFrom(ref r));

        string open64 = string.Concat(Enumerable.Repeat("1b", 64));
        string close64 = string.Concat(Enumerable.Repeat("1c", 64));
        Assert.Equal(1, Parse<Ping>(open64 + close64, out _).UnknownFieldCount);
    }

    [Fact]
    public void Messages_NestedUpToTheLimit_Parse_AndDeeperAreRejected()
    {
        Assert.Equal(64, NestedNode.Parse(NestedNode.Encode(64)).Depth);
        AssertRejected(Convert.ToHexStringLower(NestedNode.Encode(65)), ProtoFormatError.RecursionLimitExceeded, static (ref ProtoReader r) => NestedNode.ReadFrom(ref r));

        byte[] ten = NestedNode.Encode(10);
        var strict = new ProtoReader(ten, maxDepth: 9);
        try
        {
            NestedNode.ReadFrom(ref strict);
            Assert.Fail("Expected the depth limit of 9 to reject ten levels.");
        }
        catch (ProtoFormatException exception)
        {
            Assert.Equal(ProtoFormatError.RecursionLimitExceeded, exception.Error);
        }

        var exact = new ProtoReader(ten, maxDepth: 10);
        Assert.Equal(10, NestedNode.ReadFrom(ref exact).Depth);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProtoReader(ten, maxDepth: 0));
    }

    [Fact]
    public void PackedField_WithAPartialElement_IsRejected()
    {
        // AddTrackRequest.audio_features (17) packed with a length that ends inside a varint.
        AssertRejected("8a0102 0180".Replace(" ", ""), ProtoFormatError.Truncated, static (ref ProtoReader r) => AddTrackRequest.ReadFrom(ref r));
    }

    private static T Parse<T>(string hex, out int skipped)
        where T : IProtoMessage<T>
    {
        var reader = new ProtoReader(Convert.FromHexString(hex));
        T message = T.ReadFrom(ref reader);
        skipped = reader.SkippedFieldCount;
        return message;
    }

    private static T Read<T>(string hex, ReadFunc<T> read)
    {
        var reader = new ProtoReader(Convert.FromHexString(hex));
        T value = read(ref reader);
        Assert.True(reader.IsAtLimit);
        return value;
    }

    private static void AssertRejected<T>(string hex, ProtoFormatError error, ReadFunc<T> read)
    {
        byte[] data = Convert.FromHexString(hex);
        var reader = new ProtoReader(data);
        try
        {
            read(ref reader);
        }
        catch (ProtoFormatException exception)
        {
            Assert.Equal(error, exception.Error);
            Assert.InRange(exception.Position, 0, data.Length);
            return;
        }

        Assert.Fail($"Expected {error} for {hex}.");
    }

    private delegate T ReadFunc<T>(ref ProtoReader reader);

    // A self-recursive message (field 1 = child) for depth tests; LiveKit has no recursive message.
    private sealed class NestedNode : IProtoMessage<NestedNode>
    {
        public NestedNode? Child { get; set; }

        public int Depth => Child is null ? 0 : 1 + Child.Depth;

        public static byte[] Encode(int depth)
        {
            var root = new NestedNode();
            NestedNode current = root;
            for (int i = 0; i < depth; i++)
            {
                current.Child = new NestedNode();
                current = current.Child;
            }

            return root.ToByteArray();
        }

        public static NestedNode Parse(ReadOnlySpan<byte> data)
        {
            var reader = new ProtoReader(data);
            return ReadFrom(ref reader);
        }

        public static NestedNode ReadFrom(ref ProtoReader reader)
        {
            var node = new NestedNode();
            node.MergeFrom(ref reader);
            return node;
        }

        public int CalculateSize() => Child is null ? 0 : 1 + ProtoWriter.ComputeMessageSize(Child);

        public void MergeFrom(ref ProtoReader reader)
        {
            uint tag;
            while ((tag = reader.ReadTag()) != 0)
            {
                if (tag == 10)
                {
                    reader.ReadMessage(Child ??= new NestedNode());
                }
                else
                {
                    reader.SkipField(tag);
                }
            }
        }

        public void WriteTo(ref ProtoWriter writer)
        {
            if (Child is not null)
            {
                writer.WriteTag(1, ProtoWireType.LengthDelimited);
                writer.WriteMessage(Child);
            }
        }
    }
}
