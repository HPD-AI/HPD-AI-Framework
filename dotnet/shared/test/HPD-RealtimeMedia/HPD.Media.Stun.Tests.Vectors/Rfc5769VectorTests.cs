#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Stun;

namespace HPD.Media.Stun.Tests.Vectors;

/// <summary>
/// The STUN codec against the RFC 5769 test vectors, byte for byte as the RFC prints them
/// (https://www.rfc-editor.org/rfc/rfc5769.txt, sections 2.1 to 2.4).
/// </summary>
public sealed class Rfc5769VectorTests
{
    private const string ShortTermPassword = "VOkJxbRl1RmTxUk/WvJxBt";

    // Section 2.1: Binding request, SOFTWARE "STUN test client", PRIORITY, ICE-CONTROLLED, USERNAME "evtj:h6vY"
    // (padded with spaces), MESSAGE-INTEGRITY, FINGERPRINT.
    private static readonly byte[] SampleRequest = Convert.FromHexString(
        "000100582112a442b7e7a701bc34d686fa87dfae" +
        "802200105354554e207465737420636c69656e74" +
        "002400046e0001ff" +
        "80290008932ff9b151263b36" +
        "000600096576746a3a68367659202020" +
        "000800149aeaa70cbfd8cb56781ef2b5b2d3f249c1b571a2" +
        "80280004e57a3bcf");

    // Section 2.2: Binding success response, SOFTWARE "test vector", XOR-MAPPED-ADDRESS 192.0.2.1:32853.
    private static readonly byte[] SampleIpv4Response = Convert.FromHexString(
        "0101003c2112a442b7e7a701bc34d686fa87dfae" +
        "8022000b7465737420766563746f7220" +
        "002000080001a147e112a643" +
        "000800142b91f599fd9e90c38c7489f92af9ba53f06be7d7" +
        "80280004c07d4c96");

    // Section 2.3: as 2.2 with XOR-MAPPED-ADDRESS [2001:db8:1234:5678:11:2233:4455:6677]:32853.
    private static readonly byte[] SampleIpv6Response = Convert.FromHexString(
        "010100482112a442b7e7a701bc34d686fa87dfae" +
        "8022000b7465737420766563746f7220" +
        "002000140002a1470113a9faa5d3f179bc25f4b5bed2b9d9" +
        "00080014a382954e4be67bf11784c97c8292c275bfe3ed41" +
        "80280004c8fb0b4c");

    // Section 2.4: Binding request with long-term credentials: USERNAME, NONCE, REALM, MESSAGE-INTEGRITY.
    private static readonly byte[] SampleLongTermRequest = Convert.FromHexString(
        "000100602112a44278ad3433c6ad72c029da412e" +
        "00060012e3839ee38388e383aae38383e382afe382b90000" +
        "0015001c662f2f3439396b39353464364f4c33346f4c39465354767936347341" +
        "0014000b6578616d706c652e6f726700" +
        "00080014f67024656dd64a3e02b8e0712e85c9a28ca89666");

    private const string LongTermUsername = "マトリックス";
    private const string LongTermPasswordBeforeSaslPrep = "The­MªtrⅨ";
    private const string LongTermNonce = "f//499k954d6OL34oL9FSTvy64sA";
    private const string LongTermRealm = "example.org";

    private static readonly IPEndPoint MappedIpv4 = new(IPAddress.Parse("192.0.2.1"), 32853);
    private static readonly IPEndPoint MappedIpv6 = new(IPAddress.Parse("2001:db8:1234:5678:11:2233:4455:6677"), 32853);

    private static byte[] ShortTermKey => Encoding.UTF8.GetBytes(ShortTermPassword);

    [Fact]
    public void SampleRequest_HeaderAndAttributesParse()
    {
        Assert.True(StunMessage.TryReadHeader(SampleRequest, out StunMessageHeader header));
        Assert.Equal(StunMessageClass.Request, header.Class);
        Assert.Equal(StunMessage.BindingMethod, header.Method);
        Assert.Equal(0x0001, header.MessageType);
        Assert.Equal(0x58, header.MessageLength);
        Assert.Equal(StunTransactionId.Read(Convert.FromHexString("b7e7a701bc34d686fa87dfae")), header.TransactionId);

        Dictionary<ushort, byte[]> attributes = ReadAttributes(SampleRequest);
        Assert.Equal("STUN test client", Encoding.UTF8.GetString(attributes[StunAttributeType.Software]));
        Assert.Equal("evtj:h6vY", Encoding.UTF8.GetString(attributes[StunAttributeType.Username]));
        Assert.Equal(0x6e0001ffu, BinaryPrimitives.ReadUInt32BigEndian(attributes[0x0024]));
        Assert.Equal(0x932ff9b151263b36ul, BinaryPrimitives.ReadUInt64BigEndian(attributes[0x8029]));
    }

    [Theory]
    [MemberData(nameof(ShortTermVectors))]
    public void ShortTermVectors_MessageIntegrityVerifies(string name, byte[] packet)
    {
        Assert.True(StunMessage.TryFindMessageIntegrity(packet, out int integrityOffset), name);
        Assert.Equal(packet.Length - StunMessage.FingerprintAttributeLength - StunMessage.MessageIntegrityAttributeLength, integrityOffset);
        Assert.True(StunMessage.VerifyMessageIntegrity(packet, integrityOffset, ShortTermKey), name);
        Assert.False(StunMessage.VerifyMessageIntegrity(packet, integrityOffset, Encoding.UTF8.GetBytes("wrong")), name);
    }

    [Theory]
    [MemberData(nameof(ShortTermVectors))]
    public void ShortTermVectors_FingerprintMatches(string name, byte[] packet)
    {
        int fingerprintOffset = packet.Length - StunMessage.FingerprintAttributeLength;
        Assert.Equal(StunAttributeType.Fingerprint, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(fingerprintOffset)));
        uint expected = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(fingerprintOffset + 4));
        uint computed = StunMessage.ComputeFingerprint(packet.AsSpan(0, fingerprintOffset));
        Assert.True(expected == computed, $"{name}: expected FINGERPRINT 0x{expected:X8}, computed 0x{computed:X8}.");
    }

    [Theory]
    [MemberData(nameof(ShortTermVectors))]
    public void ShortTermVectors_AnyChangedByteBreaksIntegrity(string name, byte[] packet)
    {
        Assert.True(StunMessage.TryFindMessageIntegrity(packet, out int integrityOffset), name);
        for (int i = 0; i < integrityOffset; i++)
        {
            if (i is >= 2 and < 4)
            {
                // The length field is replaced for the HMAC computation.
                continue;
            }

            byte[] tampered = (byte[])packet.Clone();
            tampered[i] ^= 0x01;
            Assert.False(StunMessage.VerifyMessageIntegrity(tampered, integrityOffset, ShortTermKey), $"{name} byte {i}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SampleResponses_XorMappedAddressDecodes(bool ipv6)
    {
        byte[] packet = ipv6 ? SampleIpv6Response : SampleIpv4Response;
        Assert.True(StunMessage.TryReadHeader(packet, out StunMessageHeader header));
        Assert.Equal(StunMessageClass.SuccessResponse, header.Class);
        Assert.Equal(StunMessage.BindingMethod, header.Method);

        Dictionary<ushort, byte[]> attributes = ReadAttributes(packet);
        Assert.Equal("test vector", Encoding.UTF8.GetString(attributes[StunAttributeType.Software]));
        Assert.True(StunMessage.TryReadAddress(
            attributes[StunAttributeType.XorMappedAddress],
            packet.AsSpan(8, StunMessage.TransactionIdLength),
            xor: true,
            out IPEndPoint? mapped));
        Assert.Equal(ipv6 ? MappedIpv6 : MappedIpv4, mapped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SampleResponses_BindingMessageReadsTheMappedAddress(bool ipv6)
    {
        byte[] packet = ipv6 ? SampleIpv6Response : SampleIpv4Response;
        Assert.True(StunBindingMessage.TryParseBindingSuccessResponse(
            packet,
            packet.AsSpan(8, StunMessage.TransactionIdLength),
            out IPEndPoint mapped));
        Assert.Equal(ipv6 ? MappedIpv6 : MappedIpv4, mapped);
    }

    [Fact]
    public void Writer_ReproducesTheSampleRequest()
    {
        byte[] buffer = new byte[128];
        var writer = new StunMessageWriter(buffer);
        Assert.True(writer.TryWriteHeader(
            StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request),
            SampleRequest.AsSpan(8, StunMessage.TransactionIdLength)));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Software, "STUN test client"));
        Assert.True(writer.TryWriteUInt32Attribute(0x0024, 0x6e0001ff));
        Assert.True(writer.TryWriteUInt64Attribute(0x8029, 0x932ff9b151263b36));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Username, "evtj:h6vY"));

        // The RFC pads USERNAME with spaces; padding is covered by MESSAGE-INTEGRITY and FINGERPRINT.
        buffer.AsSpan(writer.Length - 3, 3).Fill(0x20);
        Assert.True(writer.TryWriteMessageIntegrity(ShortTermKey));
        Assert.True(writer.TryWriteFingerprint());

        Assert.Equal(Convert.ToHexString(SampleRequest), Convert.ToHexString(buffer, 0, writer.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writer_ReproducesTheSampleResponses(bool ipv6)
    {
        byte[] expected = ipv6 ? SampleIpv6Response : SampleIpv4Response;
        byte[] buffer = new byte[128];
        var writer = new StunMessageWriter(buffer);
        Assert.True(writer.TryWriteHeader(
            StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.SuccessResponse),
            expected.AsSpan(8, StunMessage.TransactionIdLength)));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Software, "test vector"));
        buffer[writer.Length - 1] = 0x20;
        Assert.True(writer.TryWriteAddressAttribute(StunAttributeType.XorMappedAddress, ipv6 ? MappedIpv6 : MappedIpv4, xor: true));
        Assert.True(writer.TryWriteMessageIntegrity(ShortTermKey));
        Assert.True(writer.TryWriteFingerprint());

        Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(buffer, 0, writer.Length));
    }

    [Fact]
    public void LongTermKey_IsMd5OfUsernameRealmAndPreparedPassword()
    {
        byte[] key = StunMessage.CreateLongTermCredentialKey(LongTermUsername, LongTermRealm, LongTermPasswordBeforeSaslPrep);
        byte[] expected = MD5.HashData(Encoding.UTF8.GetBytes(LongTermUsername + ":" + LongTermRealm + ":TheMatrIX"));
        Assert.Equal(expected, key);
    }

    [Fact]
    public void LongTermRequest_MessageIntegrityVerifies()
    {
        byte[] key = StunMessage.CreateLongTermCredentialKey(LongTermUsername, LongTermRealm, LongTermPasswordBeforeSaslPrep);
        Assert.True(StunMessage.TryFindMessageIntegrity(SampleLongTermRequest, out int integrityOffset));
        Assert.Equal(SampleLongTermRequest.Length - StunMessage.MessageIntegrityAttributeLength, integrityOffset);
        Assert.True(StunMessage.VerifyMessageIntegrity(SampleLongTermRequest, integrityOffset, key));
        Assert.False(StunMessage.VerifyMessageIntegrity(
            SampleLongTermRequest,
            integrityOffset,
            StunMessage.CreateLongTermCredentialKey(LongTermUsername, LongTermRealm, "TheMatrIx")));

        Dictionary<ushort, byte[]> attributes = ReadAttributes(SampleLongTermRequest);
        Assert.Equal(LongTermUsername, Encoding.UTF8.GetString(attributes[StunAttributeType.Username]));
        Assert.Equal(LongTermNonce, Encoding.UTF8.GetString(attributes[StunAttributeType.Nonce]));
        Assert.Equal(LongTermRealm, Encoding.UTF8.GetString(attributes[StunAttributeType.Realm]));
    }

    [Fact]
    public void Writer_ReproducesTheLongTermRequest()
    {
        byte[] key = StunMessage.CreateLongTermCredentialKey(LongTermUsername, LongTermRealm, LongTermPasswordBeforeSaslPrep);
        byte[] buffer = new byte[128];
        var writer = new StunMessageWriter(buffer);
        Assert.True(writer.TryWriteHeader(
            StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request),
            SampleLongTermRequest.AsSpan(8, StunMessage.TransactionIdLength)));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Username, LongTermUsername));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Nonce, LongTermNonce));
        Assert.True(writer.TryWriteUtf8Attribute(StunAttributeType.Realm, LongTermRealm));
        Assert.True(writer.TryWriteMessageIntegrity(key));

        Assert.Equal(Convert.ToHexString(SampleLongTermRequest), Convert.ToHexString(buffer, 0, writer.Length));
    }

    [Fact]
    public void ComputeMessageIntegrity_IgnoresAttributesAfterIt()
    {
        // The header of the 2.2 response counts FINGERPRINT; the HMAC input must not.
        Assert.True(StunMessage.TryFindMessageIntegrity(SampleIpv4Response, out int integrityOffset));
        Span<byte> mac = stackalloc byte[StunMessage.MessageIntegrityLength];
        StunMessage.ComputeMessageIntegrity(SampleIpv4Response.AsSpan(0, integrityOffset), ShortTermKey, mac);
        Assert.Equal(
            Convert.ToHexString(SampleIpv4Response.AsSpan(integrityOffset + 4, StunMessage.MessageIntegrityLength)),
            Convert.ToHexString(mac));
    }

    [Fact]
    public void ParseAndVerify_AreAllocationFreeAfterWarmup()
    {
        byte[] key = ShortTermKey;
        for (int i = 0; i < 100; i++)
        {
            _ = ParseAndVerify(SampleRequest, key);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            if (!ParseAndVerify(SampleRequest, key))
            {
                throw new InvalidOperationException("The vector stopped verifying.");
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    public static TheoryData<string, byte[]> ShortTermVectors() => new()
    {
        { "2.1 request", SampleRequest },
        { "2.2 IPv4 response", SampleIpv4Response },
        { "2.3 IPv6 response", SampleIpv6Response }
    };

    private static bool ParseAndVerify(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> key)
    {
        return StunMessage.TryReadHeader(packet, out _) &&
            StunMessage.TryFindMessageIntegrity(packet, out int integrityOffset) &&
            StunMessage.VerifyMessageIntegrity(packet, integrityOffset, key) &&
            BinaryPrimitives.ReadUInt32BigEndian(packet[^4..]) == StunMessage.ComputeFingerprint(packet[..^StunMessage.FingerprintAttributeLength]);
    }

    private static Dictionary<ushort, byte[]> ReadAttributes(byte[] packet)
    {
        var attributes = new Dictionary<ushort, byte[]>();
        ReadOnlySpan<byte> remaining = packet.AsSpan(StunMessage.HeaderLength);
        while (remaining.Length > 0)
        {
            Assert.True(StunMessage.TryReadAttribute(ref remaining, out ushort type, out ReadOnlySpan<byte> value));
            attributes.TryAdd(type, value.ToArray());
        }

        return attributes;
    }
}
