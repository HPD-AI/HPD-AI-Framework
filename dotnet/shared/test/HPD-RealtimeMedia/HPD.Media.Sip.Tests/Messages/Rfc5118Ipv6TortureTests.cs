using System.Text;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

/// <summary>The RFC 5118 IPv6 messages, byte-exact from the RFC archive (LF line ends), with our expectations.</summary>
public sealed class Rfc5118Ipv6TortureTests
{
    [Fact]
    public void TheArchiveHasTwelveMessages() => Assert.Equal(12, Rfc5118Names.Count);

    [Fact]
    public void Ipv6Good()
    {
        SipRequest request = ParseRequest(Rfc5118("ipv6-good"));
        Assert.Equal(SipHostKind.IPv6, request.RequestUri.HostKind);
        Assert.Equal("2001:db8::10", request.RequestUri.Host);
        Assert.Null(request.RequestUri.Port);
        Assert.Equal(SipHostKind.IPv6, request.TopVia!.HostKind);
        Assert.Equal("2001:db8::9:1", request.TopVia.Host);
        Assert.Equal("2001:db8::1", request.Contact[0].Address!.Uri.Host);
        Assert.Equal("sip:[2001:db8::10]", request.RequestUri.ToString());
    }

    [Fact]
    public void Ipv6BadIsRejectedWith400()
    {
        // 4.2: an IPv6 address without brackets in the Request-URI.
        SipParseError error = ParseError(Rfc5118("ipv6-bad"));
        Assert.Equal(SipParseErrorKind.InvalidRequestUri, error.Kind);
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void PortAmbiguousParsesAsOneAddress()
    {
        // 4.3: well formed; the "port" is the last group of the address.
        SipRequest request = ParseRequest(Rfc5118("port-ambiguous"));
        Assert.Equal("2001:db8::10:5070", request.RequestUri.Host);
        Assert.Null(request.RequestUri.Port);
    }

    [Fact]
    public void PortUnambiguous()
    {
        SipRequest request = ParseRequest(Rfc5118("port-unambiguous"));
        Assert.Equal("2001:db8::10", request.RequestUri.Host);
        Assert.Equal(5070, request.RequestUri.Port);
    }

    [Theory]
    [InlineData("via-received-param-with-delim")]
    [InlineData("via-received-param-no-delim")]
    public void ViaReceivedAcceptedWithAndWithoutBrackets(string file)
    {
        // 4.5: received is accepted with or without brackets and exposed without them.
        SipRequest request = ParseRequest(Rfc5118(file));
        Assert.Equal("2001:db8::9:255", request.TopVia!.Received);
        Assert.True(request.TopVia.HasRfc3261Branch);
    }

    [Theory]
    [InlineData("ipv6-in-sdp", 268)]
    [InlineData("mult-ip-in-sdp", 181)]
    public void SdpMessagesWhoseArchiveContentLengthExceedsTheBody(string file, int declared)
    {
        // The archive's Content-Length is larger than the body it carries, so over UDP these are RFC 4475 3.1.2.2 cases
        // (400). With the Content-Length corrected they parse, and the IPv6 references are what 4.6 and 4.8 test.
        byte[] bytes = Rfc5118(file);
        SipParseError error = ParseError(bytes);
        Assert.Equal(SipParseErrorKind.BodyTruncated, error.Kind);

        string text = Encoding.ASCII.GetString(bytes);
        int bodyStart = text.IndexOf("\n\n", StringComparison.Ordinal) + 2;
        string corrected = text.Replace($"Content-Length: {declared}", $"Content-Length: {bytes.Length - bodyStart}", StringComparison.Ordinal);
        SipRequest request = ParseRequest(Encoding.ASCII.GetBytes(corrected));
        Assert.Equal(SipHostKind.IPv6, request.RequestUri.HostKind);
        Assert.Equal("2001:db8::10", request.RequestUri.Host);
        Assert.Equal(SipHostKind.IPv6, request.To.Uri.HostKind);
        Assert.Equal(SipHostKind.IPv6, request.TopVia!.HostKind);
        Assert.Contains("IN IP6", Encoding.ASCII.GetString(request.Body.Span), StringComparison.Ordinal);
    }

    [Fact]
    public void MultipleAddressesInVia()
    {
        SipRequest request = ParseRequest(Rfc5118("mult-ip-in-header"));
        IReadOnlyList<SipVia> via = request.Via;
        Assert.Equal(3, via.Count);
        Assert.Equal(("2001:db8::9:1", 6050, SipHostKind.IPv6), (via[0].Host, via[0].Port, via[0].HostKind));
        Assert.Equal(("192.0.2.1", SipHostKind.IPv4), (via[1].Host, via[1].HostKind));
        Assert.Equal(("2001:db8::9:255", "192.0.2.200"), (via[2].Host, via[2].Received));
    }

    [Fact]
    public void Ipv4MappedIpv6()
    {
        byte[] bytes = Rfc5118("ipv4-mapped-ipv6");
        SipRequest request = ParseRequest(bytes);
        Assert.Equal(("::ffff:192.0.2.10", 19823), (request.Via[0].Host, request.Via[0].Port));
        Assert.Equal("::ffff:192.0.2.2", request.Via[1].Host);
        Assert.Equal("T. desk phone", request.Contact[0].Address!.DisplayName);
        Assert.Equal("::ffff:192.0.2.2", request.Contact[0].Address!.Uri.Host);
        Assert.Equal(236, request.Body.Length);
    }

    [Fact]
    public void ThreeColonReferenceIsToleratedAndEqualsTheCorrectForm()
    {
        // 4.10: the RFC 3261 ABNF bug; tolerated, and the address equals the two-colon form.
        SipRequest buggy = ParseRequest(Rfc5118("ipv6-bug-abnf-3-colons"));
        SipRequest correct = ParseRequest(Rfc5118("ipv6-correct-abnf-2-colons"));
        Assert.Equal(SipHostKind.IPv6, buggy.RequestUri.HostKind);
        Assert.Equal("2001:db8:::192.0.2.1", buggy.RequestUri.Host);
        Assert.Equal("2001:db8::192.0.2.1", correct.RequestUri.Host);
        Assert.Equal(correct.RequestUri, buggy.RequestUri);
        Assert.Equal(correct.RequestUri.GetHashCode(), buggy.RequestUri.GetHashCode());
        Assert.Equal(correct.To.Uri, buggy.To.Uri);
    }

    [Theory]
    [InlineData("ipv6-good")]
    [InlineData("port-ambiguous")]
    [InlineData("port-unambiguous")]
    [InlineData("via-received-param-with-delim")]
    [InlineData("via-received-param-no-delim")]
    [InlineData("mult-ip-in-header")]
    [InlineData("ipv4-mapped-ipv6")]
    [InlineData("ipv6-bug-abnf-3-colons")]
    [InlineData("ipv6-correct-abnf-2-colons")]
    public void RoundTripsThroughTheWriter(string file)
    {
        SipMessage original = ParseOk(Rfc5118(file));
        byte[] written = SipMessageWriter.ToArray(original);
        SipParseResult reparsed = Stream(written);
        Assert.True(reparsed.Status == SipParseStatus.Success, reparsed.Error?.ToString());
        Rfc4475TortureTests.AssertSameTypedValues(original, reparsed.Message!);
    }
}
