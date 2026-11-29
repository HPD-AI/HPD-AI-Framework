#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Media.Stun;

namespace HPD.Media.Stun.Tests.Vectors;

public sealed class StunMessageCodecTests
{
    [Theory]
    [InlineData(StunMessageClass.Request, 0x0001)]
    [InlineData(StunMessageClass.Indication, 0x0011)]
    [InlineData(StunMessageClass.SuccessResponse, 0x0101)]
    [InlineData(StunMessageClass.ErrorResponse, 0x0111)]
    public void GetMessageType_InterleavesClassBits(StunMessageClass messageClass, int expected)
    {
        // RFC 5389 section 6: Binding request 0x0001, indication 0x0011, success 0x0101, error 0x0111.
        Assert.Equal(expected, StunMessage.GetMessageType(StunMessage.BindingMethod, messageClass));
    }

    [Theory]
    [InlineData((ushort)0x003)]
    [InlineData((ushort)0x009)]
    [InlineData((ushort)0xFFF)]
    public void GetMessageType_RoundTripsThroughTheHeader(ushort method)
    {
        foreach (StunMessageClass messageClass in Enum.GetValues<StunMessageClass>())
        {
            byte[] packet = new byte[StunMessage.HeaderLength];
            var writer = new StunMessageWriter(packet);
            Assert.True(writer.TryWriteHeader(StunMessage.GetMessageType(method, messageClass), StunTransactionId.CreateRandom()));
            Assert.True(StunMessage.TryReadHeader(packet, out StunMessageHeader header));
            Assert.Equal(method, header.Method);
            Assert.Equal(messageClass, header.Class);
        }
    }

    [Fact]
    public void IsStunMessage_RejectsBadFraming()
    {
        byte[] valid = new byte[StunMessage.HeaderLength + 8];
        var writer = new StunMessageWriter(valid);
        Assert.True(writer.TryWriteHeader(0x0001, StunTransactionId.CreateRandom()));
        Assert.True(writer.TryWriteUInt32Attribute(0x8022, 1));
        Assert.True(StunMessage.IsStunMessage(valid));

        byte[] topBits = (byte[])valid.Clone();
        topBits[0] |= 0x80;
        Assert.False(StunMessage.IsStunMessage(topBits));

        byte[] cookie = (byte[])valid.Clone();
        cookie[5] ^= 0xFF;
        Assert.False(StunMessage.IsStunMessage(cookie));

        Assert.False(StunMessage.IsStunMessage(valid.AsSpan(0, valid.Length - 4)));
        Assert.False(StunMessage.IsStunMessage(valid.AsSpan(0, StunMessage.HeaderLength - 1)));

        byte[] unaligned = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(unaligned.AsSpan(2), 7);
        Assert.False(StunMessage.IsStunMessage(unaligned.AsSpan(0, StunMessage.HeaderLength + 7)));
    }

    [Fact]
    public void TryReadAttribute_RefusesAnAttributeLongerThanTheMessage()
    {
        ReadOnlySpan<byte> attributes = [0x80, 0x22, 0x00, 0x05, 0x61, 0x62, 0x63, 0x64];
        Assert.False(StunMessage.TryReadAttribute(ref attributes, out _, out _));
        Assert.False(StunMessage.HasWellFormedAttributes([0x80, 0x22, 0x00, 0x05, 0x61, 0x62, 0x63, 0x64]));
        Assert.True(StunMessage.HasWellFormedAttributes([0x80, 0x22, 0x00, 0x05, 0x61, 0x62, 0x63, 0x64, 0x65, 0, 0, 0]));
    }

    [Theory]
    [InlineData(401, "Unauthorized")]
    [InlineData(438, "Stale Nonce")]
    [InlineData(300, "")]
    [InlineData(699, "x")]
    public void ErrorCode_RoundTrips(int errorCode, string reason)
    {
        byte[] packet = new byte[64];
        var writer = new StunMessageWriter(packet);
        Assert.True(writer.TryWriteHeader(0x0111, StunTransactionId.CreateRandom()));
        Assert.True(writer.TryWriteErrorCodeAttribute(errorCode, reason));

        ReadOnlySpan<byte> attributes = packet.AsSpan(StunMessage.HeaderLength, writer.Length - StunMessage.HeaderLength);
        Assert.True(StunMessage.TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value));
        Assert.Equal(StunAttributeType.ErrorCode, type);
        Assert.True(StunMessage.TryReadErrorCode(value, out int parsed, out ReadOnlySpan<byte> phrase));
        Assert.Equal(errorCode, parsed);
        Assert.Equal(reason, System.Text.Encoding.UTF8.GetString(phrase));
    }

    [Fact]
    public void ErrorCode_RefusesOutOfRangeValues()
    {
        byte[] packet = new byte[64];
        var writer = new StunMessageWriter(packet);
        Assert.True(writer.TryWriteHeader(0x0111, StunTransactionId.CreateRandom()));
        Assert.False(writer.TryWriteErrorCodeAttribute(299, string.Empty));
        Assert.False(writer.TryWriteErrorCodeAttribute(700, string.Empty));
        Assert.False(writer.TryWriteErrorCodeAttribute(400, new string('a', StunMessage.MaxErrorReasonBytes + 1)));

        Assert.False(StunMessage.TryReadErrorCode([0, 0, 2, 0], out _, out _));
        Assert.False(StunMessage.TryReadErrorCode([0, 0, 4, 100], out _, out _));
        Assert.False(StunMessage.TryReadErrorCode([0, 0, 4], out _, out _));

        // RFC 5389 section 15.6: receivers ignore the reserved bits.
        Assert.True(StunMessage.TryReadErrorCode([0xFF, 0xFF, 0xF8 | 4, 1], out int code, out _));
        Assert.Equal(401, code);
    }

    [Theory]
    [InlineData("203.0.113.9", 3478, false)]
    [InlineData("203.0.113.9", 3478, true)]
    [InlineData("2001:db8::1", 65535, false)]
    [InlineData("2001:db8::1", 1, true)]
    public void Address_RoundTrips(string address, int port, bool xor)
    {
        var endPoint = new IPEndPoint(IPAddress.Parse(address), port);
        byte[] transactionId = new byte[StunMessage.TransactionIdLength];
        StunBindingMessage.CreateTransactionId(transactionId);
        byte[] value = new byte[20];

        Assert.True(StunMessage.TryWriteAddress(value, transactionId, endPoint, xor, out int written));
        Assert.Equal(StunMessage.GetAddressValueLength(endPoint), written);
        Assert.True(StunMessage.TryReadAddress(value.AsSpan(0, written), transactionId, xor, out IPEndPoint? parsed));
        Assert.Equal(endPoint, parsed);

        // The reserved first byte is ignored on reception.
        value[0] = 0xFF;
        Assert.True(StunMessage.TryReadAddress(value.AsSpan(0, written), transactionId, xor, out parsed));
        Assert.Equal(endPoint, parsed);
    }

    [Fact]
    public void Address_RefusesUnknownFamiliesAndWrongLengths()
    {
        byte[] transactionId = new byte[StunMessage.TransactionIdLength];
        Assert.False(StunMessage.TryReadAddress([0, 3, 0, 1, 1, 2, 3, 4], transactionId, xor: false, out _));
        Assert.False(StunMessage.TryReadAddress([0, 1, 0, 1, 1, 2, 3, 4, 5], transactionId, xor: false, out _));
        Assert.False(StunMessage.TryReadAddress([0, 2, 0, 1, 1, 2, 3, 4], transactionId, xor: false, out _));
        Assert.False(StunMessage.TryReadAddress(new byte[20] { 0, 2, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 }, [], xor: true, out _));
    }

    [Fact]
    public void Writer_StopsWhenTheBufferIsFull()
    {
        byte[] packet = new byte[StunMessage.HeaderLength + 4];
        var writer = new StunMessageWriter(packet);
        Assert.True(writer.TryWriteHeader(0x0001, StunTransactionId.CreateRandom()));
        Assert.False(writer.TryWriteUInt32Attribute(0x8022, 1));
        Assert.True(writer.TryWriteEmptyAttribute(0x8022));
        Assert.False(writer.TryWriteFingerprint());
        Assert.Equal(StunMessage.HeaderLength + 4, writer.Length);
        Assert.True(StunMessage.IsStunMessage(packet));
    }

    [Fact]
    public void Writer_ResumesAnExistingMessage()
    {
        byte[] packet = new byte[64];
        var first = new StunMessageWriter(packet);
        Assert.True(first.TryWriteHeader(0x0001, StunTransactionId.CreateRandom()));
        Assert.True(first.TryWriteUInt32Attribute(0x8022, 7));

        var resumed = new StunMessageWriter(packet, first.Length);
        Assert.True(resumed.TryWriteFingerprint());
        Assert.True(StunMessage.IsStunMessage(packet.AsSpan(0, resumed.Length)));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new StunMessageWriter(packet, 22); });
    }
}
