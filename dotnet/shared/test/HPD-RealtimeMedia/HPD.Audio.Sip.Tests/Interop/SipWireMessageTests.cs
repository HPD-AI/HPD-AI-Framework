#nullable enable

using System.Net;
using System.Text;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>Parsing edge cases of the interop harness's SIP messages, from RFC 3261 and RFC 4475 torture-test shapes.</summary>
public sealed class SipWireMessageTests
{
    private static SipWireMessage Parse(string text)
    {
        Assert.True(SipWireMessage.TryParse(Encoding.UTF8.GetBytes(text), out SipWireMessage? message, out string? error), error);
        return message!;
    }

    [Fact]
    public void Response_FullForm_WithBody()
    {
        string sdp = "v=0\r\no=- 1 1 IN IP4 10.0.0.1\r\ns=-\r\nc=IN IP4 10.0.0.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n";
        SipWireMessage message = Parse(
            "SIP/2.0 200 OK\r\n" +
            "Via: SIP/2.0/UDP 192.0.2.1:5070;branch=z9hG4bKabc;rport=5070;received=198.51.100.7\r\n" +
            "From: <sip:hpd@192.0.2.1>;tag=a1\r\n" +
            "To: <sip:echo@203.0.113.5>;tag=b2\r\n" +
            "Call-ID: c1@hpd\r\n" +
            "CSeq: 42 INVITE\r\n" +
            "Contact: <sip:echo@172.18.0.2:5060>\r\n" +
            "Content-Type: application/sdp\r\n" +
            $"Content-Length: {sdp.Length}\r\n\r\n" + sdp);

        Assert.False(message.IsRequest);
        Assert.Equal(200, message.StatusCode);
        Assert.Equal("OK", message.ReasonPhrase);
        Assert.Equal(42u, message.CSeqNumber);
        Assert.Equal("INVITE", message.CSeqMethod);
        Assert.Equal("a1", message.FromTag);
        Assert.Equal("b2", message.ToTag);
        Assert.True(message.HasSdp);
        Assert.Equal(sdp, message.Body);
        SipVia via = message.TopVia!;
        Assert.Equal("z9hG4bKabc", via.Branch);
        Assert.Equal(5070, via.Rport);
        Assert.Equal("198.51.100.7", via.Received);
    }

    [Fact]
    public void CompactHeaders_AreExpanded()
    {
        SipWireMessage message = Parse(
            "SIP/2.0 180 Ringing\r\n" +
            "v: SIP/2.0/UDP 192.0.2.1:5070;branch=z9hG4bK1\r\n" +
            "f: <sip:a@x>;tag=1\r\n" +
            "t: <sip:b@y>;tag=2\r\n" +
            "i: compact@hpd\r\n" +
            "CSeq: 1 INVITE\r\n" +
            "m: <sip:b@10.0.0.2>\r\n" +
            "l: 0\r\n\r\n");

        Assert.Equal("compact@hpd", message.CallId);
        Assert.Equal("<sip:b@10.0.0.2>", message.Get("Contact"));
        Assert.Equal("1", message.FromTag);
        Assert.Equal("2", message.ToTag);
        Assert.Equal("0", message.Get("l"));
        Assert.Equal(string.Empty, message.Body);
    }

    [Fact]
    public void FoldedHeaders_AreJoined()
    {
        SipWireMessage message = Parse(
            "SIP/2.0 200 OK\r\n" +
            "Via: SIP/2.0/UDP 192.0.2.1:5070\r\n" +
            "  ;branch=z9hG4bKfold\r\n" +
            "From: <sip:a@x>\r\n" +
            "\t;tag=1\r\n" +
            "To: <sip:b@y>;tag=2\r\n" +
            "Call-ID: fold\r\n" +
            "CSeq: 7\r\n" +
            "   INVITE\r\n" +
            "Content-Length: 0\r\n\r\n");

        Assert.Equal("z9hG4bKfold", message.TopVia!.Branch);
        Assert.Equal("1", message.FromTag);
        Assert.Equal(7u, message.CSeqNumber);
        Assert.Equal("INVITE", message.CSeqMethod);
    }

    [Fact]
    public void MultipleVia_InOneHeaderAndAcrossHeaders_KeepOrder()
    {
        SipWireMessage message = Parse(
            "SIP/2.0 200 OK\r\n" +
            "Via: SIP/2.0/UDP first.example:5060;branch=z9hG4bK1, SIP/2.0/UDP second.example;branch=z9hG4bK2\r\n" +
            "v: SIP / 2.0 / UDP [2001:db8::9]:5062 ; branch = z9hG4bK3 ; rport\r\n" +
            "From: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: v\r\nCSeq: 1 BYE\r\nContent-Length: 0\r\n\r\n");

        IReadOnlyList<string> vias = message.GetAll("Via");
        Assert.Equal(3, vias.Count);
        Assert.Equal("first.example", message.TopVia!.Host);
        Assert.Equal(5060, message.TopVia.Port);
        Assert.True(SipVia.TryParse(vias[1], out SipVia? second));
        Assert.Null(second!.Port);
        Assert.Equal("z9hG4bK2", second.Branch);
        Assert.True(SipVia.TryParse(vias[2], out SipVia? third));
        Assert.Equal("2001:db8::9", third!.Host);
        Assert.Equal(5062, third.Port);
        Assert.Equal("z9hG4bK3", third.Branch);
        Assert.True(third.HasRport);
        Assert.Null(third.Rport);
    }

    [Fact]
    public void EmptyReasonPhrase_AndReasonWithSpaces()
    {
        const string Rest = "Via: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: r\r\nCSeq: 1 INVITE\r\n\r\n";
        Assert.Equal(string.Empty, Parse("SIP/2.0 183 \r\n" + Rest).ReasonPhrase);
        Assert.Equal(string.Empty, Parse("SIP/2.0 183\r\n" + Rest).ReasonPhrase);
        Assert.Equal("Call/Transaction Does Not Exist", Parse("SIP/2.0 481 Call/Transaction Does Not Exist\r\n" + Rest).ReasonPhrase);
    }

    [Fact]
    public void BareLineFeeds_LeadingCrlf_AndCaseInsensitiveNames()
    {
        SipWireMessage message = Parse(
            "\r\n\r\nSIP/2.0 100 Trying\n" +
            "VIA: SIP/2.0/UDP h;branch=z9hG4bK1\n" +
            "from: <sip:a@x>;tag=1\n" +
            "TO: <sip:b@y>\n" +
            "call-id: lf\n" +
            "cseq: 1 INVITE\n" +
            "CONTENT-LENGTH: 0\n\n");

        Assert.Equal(100, message.StatusCode);
        Assert.Equal("lf", message.CallId);
        Assert.Null(message.ToTag);
    }

    [Fact]
    public void ContentLength_ShorterThanDatagram_TruncatesBody()
    {
        SipWireMessage message = Parse(
            "SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: cl\r\nCSeq: 1 INVITE\r\n" +
            "Content-Length: 4\r\n\r\nv=0\r\ntrailing garbage");

        Assert.Equal("v=0\r", message.Body);
    }

    [Theory]
    [InlineData("SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: x\r\nCSeq: 1 INVITE\r\nContent-Length: 50\r\n\r\nv=0\r\n")]
    [InlineData("SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCSeq: 1 INVITE\r\n\r\n")]
    [InlineData("SIP/2.0 2000 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: x\r\nCSeq: 1 INVITE\r\n\r\n")]
    [InlineData("SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>\r\nCall-ID: x\r\nCSeq: INVITE\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n")]
    [InlineData("\r\n\r\n")]
    [InlineData("SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1")]
    public void Malformed_IsRejected(string text)
    {
        Assert.False(SipWireMessage.TryParse(Encoding.UTF8.GetBytes(text), out _, out _));
    }

    [Fact]
    public void NameAddress_QuotedDisplayWithCommaAndAngle_AndAddrSpecParameters()
    {
        SipNameAddress quoted = SipNameAddress.Parse("\"Doe, \\\"J\\\" <x>\" <sip:j@example.com;transport=udp>;tag=9a;expires=60");
        Assert.Equal("Doe, \"J\" <x>", quoted.DisplayName);
        Assert.Equal("sip:j@example.com;transport=udp", quoted.Uri);
        Assert.Equal("9a", quoted.Tag);
        Assert.Equal("60", quoted.Parameter("expires"));

        // addr-spec form: parameters after the URI belong to the header (RFC 3261 section 20.10).
        SipNameAddress bare = SipNameAddress.Parse("sip:b@10.0.0.1:5060 ; tag = 77");
        Assert.Equal("sip:b@10.0.0.1:5060", bare.Uri);
        Assert.Equal("77", bare.Tag);
    }

    [Fact]
    public void RecordRoute_ListsSplitAndLooseRoutingDetected()
    {
        SipWireMessage message = Parse(
            "SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\r\nFrom: <sip:a@x>;tag=1\r\nTo: <sip:b@y>;tag=2\r\nCall-ID: rr\r\nCSeq: 1 INVITE\r\n" +
            "Record-Route: <sip:p1.example;lr>, \"Proxy, Two\" <sip:p2.example;lr;ftag=x>\r\n" +
            "Record-Route: <sip:p3.example>\r\n\r\n");

        IReadOnlyList<string> routes = message.GetAll("Record-Route");
        Assert.Equal(3, routes.Count);
        Assert.True(SipNameAddress.Parse(routes[0]).IsLooseRoute);
        Assert.True(SipNameAddress.Parse(routes[1]).IsLooseRoute);
        Assert.False(SipNameAddress.Parse(routes[2]).IsLooseRoute);
        Assert.Equal("sip:p2.example;lr;ftag=x", SipNameAddress.Parse(routes[1]).Uri);
    }

    [Fact]
    public void Request_RoundTripsWithContentLengthInBytes()
    {
        SipWireMessage request = SipWireMessage.Request("INVITE", "sip:echo@127.0.0.1:5060");
        request.Add("Via", "SIP/2.0/UDP 127.0.0.1:5070;branch=" + SipWireMessage.NewBranch() + ";rport");
        request.Add("From", "<sip:hpd@127.0.0.1>;tag=1");
        request.Add("To", "<sip:echo@127.0.0.1:5060>");
        request.Add("Call-ID", "rt@hpd");
        request.Add("CSeq", "1 INVITE");
        request.WithSdp("s=é\r\n");

        string text = request.ToString();
        Assert.Contains("Content-Length: 6\r\n", text, StringComparison.Ordinal);
        SipWireMessage parsed = Parse(text);
        Assert.Equal("INVITE", parsed.Method);
        Assert.Equal("sip:echo@127.0.0.1:5060", parsed.RequestUri);
        Assert.Equal("s=é\r\n", parsed.Body);
        Assert.StartsWith("z9hG4bK", parsed.TopVia!.Branch, StringComparison.Ordinal);
    }

    [Fact]
    public void ResponseBuilder_StampsReceivedAndRportOnTopViaOnly()
    {
        SipWireMessage request = Parse(
            "INVITE sip:hpd@192.0.2.1:5070 SIP/2.0\r\n" +
            "Via: SIP/2.0/UDP 172.18.0.2:5060;rport;branch=z9hG4bKpbx\r\n" +
            "Via: SIP/2.0/UDP 10.9.9.9;branch=z9hG4bKinner\r\n" +
            "From: <sip:asterisk@172.18.0.2>;tag=p1\r\nTo: <sip:hpd@192.0.2.1:5070>\r\nCall-ID: st\r\nCSeq: 102 INVITE\r\n" +
            "Record-Route: <sip:proxy.example;lr>\r\nContent-Length: 0\r\n\r\n");

        SipWireMessage response = ScriptedSipPeer.BuildResponse(request, new IPEndPoint(IPAddress.Parse("192.168.65.1"), 41234), 180, "Ringing", "local");

        IReadOnlyList<string> vias = response.GetAll("Via");
        Assert.Equal(2, vias.Count);
        Assert.True(SipVia.TryParse(vias[0], out SipVia? top));
        Assert.Equal(41234, top!.Rport);
        Assert.Equal("192.168.65.1", top.Received);
        Assert.Equal("SIP/2.0/UDP 10.9.9.9;branch=z9hG4bKinner", vias[1]);
        Assert.Equal("local", response.ToTag);
        Assert.Equal("p1", response.FromTag);
        Assert.Equal("102 INVITE", response.Get("CSeq"));
    }
}
