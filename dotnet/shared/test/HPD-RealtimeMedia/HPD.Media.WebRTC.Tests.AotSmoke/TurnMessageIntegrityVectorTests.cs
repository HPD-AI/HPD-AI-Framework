#nullable enable

using System.Buffers.Binary;
using System.Security.Cryptography;
using HPD.Media.Stun;
using Xunit;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// TURN long-term-credential MESSAGE-INTEGRITY against RFC 5769 section 2.4, an external
/// known answer. The writer and verifier once shared a mistake (hashing the zeroed integrity
/// attribute too), so they agreed with each other and with the fake server but not with coturn.
/// </summary>
public sealed class TurnMessageIntegrityVectorTests
{
    // RFC 5769 section 2.4: USERNAME "マトリックス", NONCE, REALM "example.org", MESSAGE-INTEGRITY.
    private static readonly byte[] Rfc5769LongTermRequest = Convert.FromHexString(
        "000100602112a44278ad3433c6ad72c029da412e" +
        "00060012e3839ee38388e383aae38383e382afe382b90000" +
        "0015001c662f2f3439396b39353464364f4c33346f4c39465354767936347341" +
        "0014000b6578616d706c652e6f726700" +
        "00080014f67024656dd64a3e02b8e0712e85c9a28ca89666");

    // The password "The­MªtrⅨ" after SASLprep, as the RFC gives it.
    private static readonly byte[] Rfc5769Key =
        StunMessage.CreateLongTermCredentialKey("マトリックス", "example.org", "TheMatrIX");

    [Fact]
    public void ChannelData_WithoutPaddingOverUdp_Parses()
    {
        // RFC 8656 section 12.5: coturn sends a 9-byte payload as a 13-byte datagram, unpadded.
        byte[] datagram = [0x40, 0x00, 0x00, 0x09, .. "from-peer"u8];
        Assert.Equal(TurnChannelDataStatus.Success, TurnChannelDataMessage.TryParse(datagram, out TurnChannelDataView view));
        Assert.Equal(0x4000, view.ChannelNumber);
        Assert.Equal("from-peer"u8.ToArray(), view.Payload.ToArray());

        // A payload shorter than its length field is still refused.
        Assert.Equal(TurnChannelDataStatus.InvalidPacket, TurnChannelDataMessage.TryParse(datagram.AsSpan(0, 12), out _));
    }

    [Fact]
    public void Verify_AcceptsTheRfc5769LongTermRequest()
    {
        Assert.True(TurnAllocationMessage.TryVerifyMessageIntegrity(Rfc5769LongTermRequest, Rfc5769Key));
    }

    [Fact]
    public void Verify_AcceptsTheRfc5769RequestWithThePasswordBeforeSaslPrep()
    {
        // The RFC gives the password before SASLprep; the key derivation must prepare it.
        byte[] key = StunMessage.CreateLongTermCredentialKey(
            "\u30DE\u30C8\u30EA\u30C3\u30AF\u30B9",
            "example.org",
            "The\u00ADM\u00AAtr\u2168");
        Assert.True(TurnAllocationMessage.TryVerifyMessageIntegrity(Rfc5769LongTermRequest, key));
    }

    [Fact]
    public void Verify_RejectsTheRfc5769RequestWithAnyChangedByte()
    {
        byte[] tampered = (byte[])Rfc5769LongTermRequest.Clone();
        tampered[30] ^= 0x01;
        Assert.False(TurnAllocationMessage.TryVerifyMessageIntegrity(tampered, Rfc5769Key));
    }

    [Fact]
    public void Write_ComputesTheHmacOverTheBytesBeforeMessageIntegrity()
    {
        byte[] transactionId = Rfc5769LongTermRequest.AsSpan(8, 12).ToArray();
        byte[] request = new byte[576];
        Assert.Equal(TurnAllocationStatus.Success, TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
            request,
            transactionId,
            "マトリックス",
            "example.org",
            "f//499k954d6OL34oL9FSTvy64sA",
            Rfc5769Key,
            out int length));

        // MESSAGE-INTEGRITY is last: the header length counts it, the HMAC input stops before it.
        int integrityOffset = length - 24;
        Assert.Equal(0x0008, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(integrityOffset)));
        Assert.Equal(length - 20, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(2)));
        byte[] expected = HMACSHA1.HashData(Rfc5769Key, request.AsSpan(0, integrityOffset));
        Assert.Equal(expected, request.AsSpan(integrityOffset + 4, 20).ToArray());
        Assert.True(TurnAllocationMessage.TryVerifyMessageIntegrity(request.AsSpan(0, length), Rfc5769Key));
    }
}
