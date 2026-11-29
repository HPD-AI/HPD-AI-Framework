using System.Text;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipMultipartTests
{
    // A SIP-I INVITE body as carriers send it (RFC 3204 ISUP part, RFC 5621 shape): SDP first, ISUP with handling=optional.
    private static readonly byte[] SipIBody = BuildSipIBody();

    [Fact]
    public void ExtractsSdpFromSipIBody()
    {
        var body = new SipBody("multipart/mixed;boundary=unique-boundary-1", SipIBody);
        Assert.True(SipMultipart.TryParse(body, out SipMultipart? multipart));
        Assert.Equal(2, multipart.Parts.Count);
        Assert.Equal("application/sdp", multipart.Parts[0].ContentType);
        Assert.Equal("application/ISUP;version=itu-t92+", multipart.Parts[1].ContentType);
        Assert.Equal("signal;handling=optional", multipart.Parts[1].ContentDisposition);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x49, 0x00, 0x00, 0x03, 0x02, 0x00, 0x07, 0x04, 0x10, 0x00, 0x33, 0x63, 0x21, 0x43, 0x00, 0x00, 0x03 }, multipart.Parts[1].Content.ToArray());

        Assert.True(SipMultipart.TryGetSessionDescription(body, out SipBody? sdp));
        Assert.StartsWith("v=0\r\n", sdp.GetText(), StringComparison.Ordinal);
        Assert.EndsWith("a=sendrecv", sdp.GetText(), StringComparison.Ordinal);
        Assert.Equal(sdp.Content.ToArray(), multipart.Find("application", "SDP")!.Content.ToArray());
        Assert.Null(multipart.Find("text", "html"));
    }

    [Fact]
    public void SdpBodyIsItsOwnSessionDescription()
    {
        SipBody body = SipBody.Sdp("v=0\r\n");
        Assert.True(SipMultipart.TryGetSessionDescription(body, out SipBody? sdp));
        Assert.Same(body, sdp);
        Assert.False(SipMultipart.TryParse(body, out _));
    }

    [Fact]
    public void QuotedBoundaryPreambleEpilogueAndBareLineFeeds()
    {
        byte[] content = Encoding.ASCII.GetBytes("preamble text\n--b 1\nContent-Type: text/plain\n\none\n--b 1\n\ntwo (default type)\n--b 1--\nepilogue");
        var body = new SipBody("multipart/mixed; boundary=\"b 1\"", content);
        Assert.True(SipMultipart.TryParse(body, out SipMultipart? multipart));
        Assert.Equal(["one", "two (default type)"], multipart.Parts.Select(p => p.GetText()));
        Assert.Equal(["text/plain", "text/plain"], multipart.Parts.Select(p => p.ContentType));
    }

    [Fact]
    public void FindsSdpInsideANestedMultipart()
    {
        string inner = "--inner\r\nContent-Type: text/plain\r\n\r\nalt\r\n--inner\r\nContent-Type: application/sdp\r\n\r\nv=0\r\n--inner--";
        string outer = "--outer\r\nContent-Type: multipart/alternative;boundary=inner\r\n\r\n" + inner + "\r\n--outer\r\nContent-Type: application/octet-stream\r\n\r\nX\r\n--outer--\r\n";
        var body = new SipBody("multipart/mixed;boundary=outer", Encoding.ASCII.GetBytes(outer));
        Assert.True(SipMultipart.TryGetSessionDescription(body, out SipBody? sdp));
        Assert.Equal("v=0", sdp.GetText());
    }

    [Theory]
    [InlineData("multipart/mixed", "--a\r\n\r\nx\r\n--a--")]
    [InlineData("multipart/mixed;boundary=a", "no delimiter here")]
    [InlineData("multipart/mixed;boundary=a", "--a\r\n\r\nunterminated part")]
    [InlineData("multipart/mixed;boundary=a", "--a--")]
    [InlineData("text/plain;boundary=a", "--a\r\n\r\nx\r\n--a--")]
    [InlineData("multipart/mixed;boundary=a", "--ax\r\n\r\nx\r\n--a--")]
    public void RejectsMalformedMultipart(string contentType, string content)
    {
        Assert.False(SipMultipart.TryParse(new SipBody(contentType, Encoding.ASCII.GetBytes(content)), out _));
    }

    [Fact]
    public void EnforcesThePartLimit()
    {
        string content = string.Concat(Enumerable.Range(0, 17).Select(i => $"--a\r\n\r\n{i}\r\n")) + "--a--";
        var body = new SipBody("multipart/mixed;boundary=a", Encoding.ASCII.GetBytes(content));
        Assert.False(SipMultipart.TryParse(body, out _));
        Assert.True(SipMultipart.TryParse(body, out SipMultipart? multipart, maxParts: 17));
        Assert.Equal(17, multipart.Parts.Count);
    }

    [Fact]
    public void ReceivedSipIInviteYieldsItsSdp()
    {
        byte[] head = Crlf($"INVITE sip:+15551234567@gw.example.com SIP/2.0\nVia: SIP/2.0/UDP 203.0.113.1;branch=z9hG4bKsipi\nMax-Forwards: 70\nFrom: <sip:+15550001111@carrier.example>;tag=c1\nTo: <sip:+15551234567@gw.example.com>\nCall-ID: sipi-1\nCSeq: 1 INVITE\nMIME-Version: 1.0\nContent-Type: multipart/mixed;boundary=unique-boundary-1\nContent-Length: {SipIBody.Length}\n\n");
        SipRequest request = ParseRequest([.. head, .. SipIBody]);
        Assert.True(SipMultipart.TryGetSessionDescription(request.GetBody()!, out SipBody? sdp));
        Assert.Contains("m=audio 6000 RTP/AVP 8", sdp.GetText(), StringComparison.Ordinal);
    }

    private static byte[] BuildSipIBody()
    {
        byte[] isup = [0x01, 0x00, 0x49, 0x00, 0x00, 0x03, 0x02, 0x00, 0x07, 0x04, 0x10, 0x00, 0x33, 0x63, 0x21, 0x43, 0x00, 0x00, 0x03];
        byte[] start = Encoding.ASCII.GetBytes(
            "--unique-boundary-1\r\n" +
            "Content-Type: application/sdp\r\n" +
            "\r\n" +
            "v=0\r\no=- 1 1 IN IP4 203.0.113.1\r\ns=-\r\nc=IN IP4 203.0.113.1\r\nt=0 0\r\nm=audio 6000 RTP/AVP 8\r\na=sendrecv\r\n" +
            "--unique-boundary-1\r\n" +
            "Content-Type: application/ISUP;version=itu-t92+\r\n" +
            "Content-Disposition: signal;handling=optional\r\n" +
            "Content-Transfer-Encoding: binary\r\n" +
            "\r\n");
        byte[] end = Encoding.ASCII.GetBytes("\r\n--unique-boundary-1--\r\n");
        return [.. start, .. isup, .. end];
    }
}
