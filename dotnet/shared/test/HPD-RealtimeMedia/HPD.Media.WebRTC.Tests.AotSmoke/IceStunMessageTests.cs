#nullable enable

using System.Net;
using HPD.Media.Stun;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// Known-answer tests from RFC 5769 ("Test Vectors for STUN") plus round trips of what this
/// implementation writes.
/// </summary>
public sealed class IceStunMessageTests
{
    private const string Rfc5769Password = "VOkJxbRl1RmTxUk/WvJxBt";

    // RFC 5769 section 2.1: request with SOFTWARE, PRIORITY, ICE-CONTROLLED, USERNAME (space-padded),
    // MESSAGE-INTEGRITY, FINGERPRINT.
    private static readonly byte[] Rfc5769Request = Convert.FromHexString(
        "000100582112a442b7e7a701bc34d686fa87dfae" +
        "802200105354554e207465737420636c69656e74" +
        "002400046e0001ff" +
        "80290008932ff9b151263b36" +
        "000600096576746a3a68367659202020" +
        "000800149aeaa70cbfd8cb56781ef2b5b2d3f249c1b571a2" +
        "80280004e57a3bcf");

    // RFC 5769 section 2.2: IPv4 success response, mapped address 192.0.2.1:32853.
    private static readonly byte[] Rfc5769Ipv4Response = Convert.FromHexString(
        "0101003c2112a442b7e7a701bc34d686fa87dfae" +
        "8022000b7465737420766563746f7220" +
        "002000080001a147e112a643" +
        "000800142b91f599fd9e90c38c7489f92af9ba53f06be7d7" +
        "80280004c07d4c96");

    // RFC 5769 section 2.3: IPv6 success response, mapped address 2001:db8:1234:5678:11:2233:4455:6677 port 32853.
    private static readonly byte[] Rfc5769Ipv6Response = Convert.FromHexString(
        "010100482112a442b7e7a701bc34d686fa87dfae" +
        "8022000b7465737420766563746f7220" +
        "002000140002a1470113a9faa5d3f179bc25f4b5bed2b9d9" +
        "00080014a382954e4be67bf11784c97c8292c275bfe3ed41" +
        "80280004c8fb0b4c");

    [Fact]
    public void TryParse_ReadsRfc5769RequestAndVerifiesIntegrity()
    {
        Assert.True(IceStunMessage.TryParse(Rfc5769Request, out IceStunMessageView message));

        Assert.Equal(StunMessageClass.Request, message.Class);
        Assert.Equal(StunMessage.BindingMethod, message.Method);
        Assert.Equal("evtj:h6vY", message.Username);
        Assert.Equal(0x6e0001ffu, message.Priority);
        Assert.Equal(0x932ff9b151263b36UL, message.IceControlled);
        Assert.Null(message.IceControlling);
        Assert.False(message.UseCandidate);
        Assert.True(message.HasFingerprint);
        Assert.True(IceStunMessage.VerifyIntegrity(Rfc5769Request, message, IceStunMessage.CreateShortTermKey(Rfc5769Password)));
        Assert.False(IceStunMessage.VerifyIntegrity(Rfc5769Request, message, IceStunMessage.CreateShortTermKey("wrong")));
    }

    [Fact]
    public void TryParse_ReadsRfc5769Ipv4ResponseAndVerifiesIntegrity()
    {
        Assert.True(IceStunMessage.TryParse(Rfc5769Ipv4Response, out IceStunMessageView message));

        Assert.Equal(StunMessageClass.SuccessResponse, message.Class);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 32853), message.MappedEndPoint);
        Assert.True(message.HasFingerprint);
        Assert.True(IceStunMessage.VerifyIntegrity(Rfc5769Ipv4Response, message, IceStunMessage.CreateShortTermKey(Rfc5769Password)));
    }

    [Fact]
    public void TryParse_ReadsRfc5769Ipv6ResponseAndVerifiesIntegrity()
    {
        Assert.True(IceStunMessage.TryParse(Rfc5769Ipv6Response, out IceStunMessageView message));

        Assert.Equal(
            new IPEndPoint(IPAddress.Parse("2001:db8:1234:5678:11:2233:4455:6677"), 32853),
            message.MappedEndPoint);
        Assert.True(IceStunMessage.VerifyIntegrity(Rfc5769Ipv6Response, message, IceStunMessage.CreateShortTermKey(Rfc5769Password)));
    }

    [Fact]
    public void TryParse_RejectsCorruptedFingerprint()
    {
        byte[] corrupted = Rfc5769Request.ToArray();
        corrupted[^1] ^= 0x01;

        Assert.False(IceStunMessage.TryParse(corrupted, out _));
    }

    [Fact]
    public void VerifyIntegrity_RejectsTamperedAttribute()
    {
        byte[] tampered = Rfc5769Request.ToArray();
        tampered[46] ^= 0x01; // inside the PRIORITY value

        // The fingerprint no longer matches either, so recompute the parse without it.
        Assert.False(IceStunMessage.TryParse(tampered, out _));
        byte[] withoutFingerprint = tampered[..^8];
        withoutFingerprint[3] = (byte)(withoutFingerprint.Length - 20);
        Assert.True(IceStunMessage.TryParse(withoutFingerprint, out IceStunMessageView message));
        Assert.False(message.HasFingerprint);
        Assert.False(IceStunMessage.VerifyIntegrity(withoutFingerprint, message, IceStunMessage.CreateShortTermKey(Rfc5769Password)));
    }

    [Fact]
    public void TryWriteBindingRequest_RoundTripsEveryIceAttribute()
    {
        byte[] key = IceStunMessage.CreateShortTermKey("remotePassword");
        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        byte[] buffer = new byte[IceStunMessage.MaxMessageLength];

        Assert.True(IceStunMessage.TryWriteBindingRequest(
            buffer,
            transactionId,
            new IceBindingRequest
            {
                Username = "remote:local",
                Priority = 1_862_270_975,
                Role = IceRole.Controlling,
                TieBreaker = 0x0102030405060708,
                UseCandidate = true
            },
            key,
            out int length));

        Assert.True(IceStunMessage.TryParse(buffer.AsSpan(0, length), out IceStunMessageView message));
        Assert.Equal(StunMessageClass.Request, message.Class);
        Assert.Equal(transactionId, message.TransactionId);
        Assert.Equal("remote:local", message.Username);
        Assert.Equal(1_862_270_975u, message.Priority);
        Assert.Equal(0x0102030405060708UL, message.IceControlling);
        Assert.Null(message.IceControlled);
        Assert.True(message.UseCandidate);
        Assert.True(message.HasFingerprint);
        Assert.True(IceStunMessage.VerifyIntegrity(buffer.AsSpan(0, length), message, key));
    }

    [Theory]
    [InlineData("203.0.113.9", 40000)]
    [InlineData("2001:db8::7", 50001)]
    public void TryWriteBindingSuccessResponse_RoundTripsMappedAddress(string address, int port)
    {
        byte[] key = IceStunMessage.CreateShortTermKey("localPassword");
        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        var mapped = new IPEndPoint(IPAddress.Parse(address), port);
        byte[] buffer = new byte[IceStunMessage.MaxMessageLength];

        Assert.True(IceStunMessage.TryWriteBindingSuccessResponse(buffer, transactionId, mapped, key, out int length));

        Assert.True(IceStunMessage.TryParse(buffer.AsSpan(0, length), out IceStunMessageView message));
        Assert.Equal(StunMessageClass.SuccessResponse, message.Class);
        Assert.Equal(transactionId, message.TransactionId);
        Assert.Equal(mapped, message.MappedEndPoint);
        Assert.True(IceStunMessage.VerifyIntegrity(buffer.AsSpan(0, length), message, key));
    }

    [Fact]
    public void TryWriteBindingErrorResponse_RoundTripsRoleConflict()
    {
        byte[] key = IceStunMessage.CreateShortTermKey("localPassword");
        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        byte[] buffer = new byte[IceStunMessage.MaxMessageLength];

        Assert.True(IceStunMessage.TryWriteBindingErrorResponse(
            buffer,
            transactionId,
            IceStunMessage.RoleConflictErrorCode,
            "Role Conflict",
            key,
            out int length));

        Assert.True(IceStunMessage.TryParse(buffer.AsSpan(0, length), out IceStunMessageView message));
        Assert.Equal(StunMessageClass.ErrorResponse, message.Class);
        Assert.Equal(487, message.ErrorCode);
        Assert.True(IceStunMessage.VerifyIntegrity(buffer.AsSpan(0, length), message, key));
    }
}
