using System.Text;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipMessageWriterTests
{
    [Fact]
    public void WritesFullNamesInTheDesignOrderWithOneLinePerRoutingValue()
    {
        SipRequest request = ParseRequest(Crlf(
            "INVITE sip:bob@example.com SIP/2.0\n" +
            "X-First: 1\n" +
            "k: timer\n" +
            "m: <sip:a@192.0.2.1>, <sip:b@192.0.2.2>\n" +
            "c: application/sdp\n" +
            "l: 3\n" +
            "i: call-1\n" +
            "t: <sip:bob@example.com>\n" +
            "f: <sip:alice@example.com>;tag=1\n" +
            "CSeq: 1 INVITE\n" +
            "Record-Route: <sip:p1.example.com;lr>, <sip:p2.example.com;lr>\n" +
            "Route: <sip:r1.example.com;lr>,<sip:r2.example.com;lr>\n" +
            "Max-Forwards: 70\n" +
            "v: SIP/2.0/UDP a.example.com;branch=z9hG4bK1, SIP/2.0/TCP b.example.com;branch=z9hG4bK2\n" +
            "Supported: 100rel\n" +
            "o: refer\n" +
            "\n" +
            "abc"));

        string text = Encoding.UTF8.GetString(SipMessageWriter.ToArray(request));
        Assert.Equal(
            "INVITE sip:bob@example.com SIP/2.0\r\n" +
            "Via: SIP/2.0/UDP a.example.com;branch=z9hG4bK1\r\n" +
            "Via: SIP/2.0/TCP b.example.com;branch=z9hG4bK2\r\n" +
            "Route: <sip:r1.example.com;lr>\r\n" +
            "Route: <sip:r2.example.com;lr>\r\n" +
            "Max-Forwards: 70\r\n" +
            "From: <sip:alice@example.com>;tag=1\r\n" +
            "To: <sip:bob@example.com>\r\n" +
            "Call-ID: call-1\r\n" +
            "CSeq: 1 INVITE\r\n" +
            "Contact: <sip:a@192.0.2.1>\r\n" +
            "Contact: <sip:b@192.0.2.2>\r\n" +
            "X-First: 1\r\n" +
            "Supported: timer, 100rel\r\n" +
            "Record-Route: <sip:p1.example.com;lr>\r\n" +
            "Record-Route: <sip:p2.example.com;lr>\r\n" +
            "Event: refer\r\n" +
            "Content-Type: application/sdp\r\n" +
            "Content-Length: 3\r\n" +
            "\r\n" +
            "abc",
            text);
    }

    [Fact]
    public void ContentLengthIsAlwaysComputed()
    {
        SipRequest request = SipRequest.Create(SipMethod.Message, SipUri.Parse("sip:bob@example.com"), SipNameAddress.Parse("<sip:alice@example.com>;tag=x"), SipNameAddress.Parse("<sip:bob@example.com>"), "msg-1", new SipCSeq(1, SipMethod.Message));
        request.Headers.Add("Via", "SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKm1");
        request.Headers.Add("Content-Length", "999");
        Assert.Contains("Content-Length: 0\r\n\r\n", request.ToString(), StringComparison.Ordinal);
        request.SetBody(new SipBody("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("hé")));
        string text = request.ToString();
        Assert.Contains("Content-Length: 3\r\n\r\nhé", text, StringComparison.Ordinal);
        Assert.DoesNotContain("999", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain;charset=utf-8\r\n", text, StringComparison.Ordinal);
        request.SetBody(null);
        Assert.False(request.Headers.Contains("Content-Type"));
        Assert.Null(request.GetBody());
    }

    [Fact]
    public void BuiltRequestsRoundTrip()
    {
        SipRequest request = SipRequest.Create(
            SipMethod.Invite,
            SipUri.Create(SipUriScheme.Sip, "+15551234567", "pbx.example.com", 5060),
            new SipNameAddress(SipUri.Parse("sip:alice@example.com"), "Alice \"A\"", new SipParameters([new SipParameter("tag", "t1")])),
            new SipNameAddress(SipUri.Parse("sip:+15551234567@pbx.example.com")),
            "call-42@example.com",
            new SipCSeq(42, SipMethod.Invite));
        request.Headers.Insert(0, "Via", new SipVia("UDP", "192.0.2.10", 5060, new SipParameters([new SipParameter("branch", "z9hG4bKb1"), new SipParameter("rport", null)])).ToString());
        request.Headers.Add("Contact", "<sip:alice@192.0.2.10:5060>");
        request.Headers.Set(SipHeaderFields.SessionExpires, new SipSessionExpires(1800, SipSessionRefresher.Uac));
        request.SetBody(SipBody.Sdp("v=0\r\n"));

        SipRequest reparsed = ParseRequest(SipMessageWriter.ToArray(request));
        Assert.Equal(SipMethod.Invite, reparsed.Method);
        Assert.Equal(70, reparsed.MaxForwards);
        Assert.Equal("Alice \"A\"", reparsed.From.DisplayName);
        Assert.Equal("t1", reparsed.From.Tag);
        Assert.Equal(new SipCSeq(42, SipMethod.Invite), reparsed.CSeq);
        Assert.True(reparsed.TopVia!.HasRport);
        Assert.Equal("v=0\r\n", reparsed.GetBody()!.GetText());
        Assert.True(reparsed.Headers.TryGet(SipHeaderFields.SessionExpires, out SipSessionExpires? se));
        Assert.Equal(SipSessionRefresher.Uac, se.Refresher);
        Assert.Throws<ArgumentException>(() => SipRequest.Create(SipMethod.Bye, request.RequestUri, request.From, request.To, "x", new SipCSeq(1, SipMethod.Invite)));
    }

    [Fact]
    public void ResponsesCopyTheRequestHeaders()
    {
        SipRequest wsinv = ParseRequest(Rfc4475("wsinv"));
        SipResponse copied = SipResponse.Create(wsinv, 180);
        Assert.Equal("Ringing", copied.ReasonPhrase);
        Assert.Equal(wsinv.Via.Select(v => v.ToString()), copied.Via.Select(v => v.ToString()));
        Assert.Equal(wsinv.From.Tag, copied.From.Tag);
        Assert.Equal("1918181833n", copied.To.Tag);
        Assert.Equal(wsinv.CallId, copied.CallId);
        Assert.Equal(wsinv.CSeq, copied.CSeq);
        Assert.False(copied.Headers.Contains("Contact"));
        Assert.False(copied.Headers.Contains("Route"));
        Assert.Equal(3, ParseResponse(SipMessageWriter.ToArray(copied)).Via.Count);

        SipRequest request = ParseRequest(TypicalInvite);
        SipResponse response = SipResponse.Create(request, 180);
        Assert.Null(response.To.Tag);
        response.Headers.Set("To", response.To.WithTag("ua1").ToString());
        SipResponse reparsed = ParseResponse(SipMessageWriter.ToArray(response));
        Assert.Equal("ua1", reparsed.To.Tag);
        response.ReasonPhrase = "Ringing Loudly";
        Assert.StartsWith("SIP/2.0 180 Ringing Loudly\r\n", response.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Via", "SIP/2.0/UDP 0.0.0.0:5060;branch=z9hG4bK1")]
    [InlineData("Via", "SIP/2.0/UDP [::];branch=z9hG4bK1")]
    [InlineData("Via", "SIP/2.0/UDP ok.example.com;branch=z9hG4bK0, SIP/2.0/TCP [::ffff:0.0.0.0]:5060;branch=z9hG4bK1")]
    [InlineData("Contact", "<sip:alice@0.0.0.0:5060>")]
    [InlineData("Contact", "sip:alice@[::]")]
    [InlineData("Record-Route", "<sip:[0:0:0:0:0:0:0:0];lr>")]
    public void RefusesToSendUnspecifiedAddresses(string header, string value)
    {
        SipResponse response = ParseResponse(Crlf("SIP/2.0 200 OK\nVia: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKx\nFrom: <sip:a@b>;tag=1\nTo: <sip:a@b>;tag=2\nCall-ID: c\nCSeq: 1 INVITE\n\n")).Clone();
        if (header == "Via")
        {
            response.Headers.Set("Via", value);
        }
        else
        {
            response.Headers.Add(header, value);
        }

        Assert.Throws<InvalidOperationException>(() => SipMessageWriter.Write(response, new System.Buffers.ArrayBufferWriter<byte>()));
        Assert.Contains(value.Split(',')[^1].Trim(), response.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Via", "SIP/2.0/UDP [::1]:5060;branch=z9hG4bK1")]
    [InlineData("Via", "SIP/2.0/UDP 127.0.0.1;branch=z9hG4bK1;received=0.0.0.0")]
    [InlineData("Contact", "*")]
    [InlineData("Contact", "<sip:alice@[::ffff:192.0.2.1]>")]
    [InlineData("Contact", "<tel:+15551234567>")]
    public void LoopbackAndOtherAddressesAreAllowed(string header, string value)
    {
        var response = new SipResponse(200);
        response.Headers.Add(header, value);
        SipMessageWriter.Write(response, new System.Buffers.ArrayBufferWriter<byte>());
    }

    [Fact]
    public void WritesIntoAnExistingBufferWriter()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(16);
        SipMessage message = ParseOk(TypicalInvite);
        SipMessageWriter.Write(message, buffer);
        Assert.Equal(SipMessageWriter.ToArray(message), buffer.WrittenSpan.ToArray());
    }
}
