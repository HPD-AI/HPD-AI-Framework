using System.Text;

namespace HPD.Media.Sip.Tests.Messages;

/// <summary>Loads the vendored torture messages and builds test messages.</summary>
internal static class SipMessageTestSupport
{
    public static string DataDirectory => Path.Combine(AppContext.BaseDirectory, "Messages", "TestData");

    public static byte[] Rfc4475(string name) => File.ReadAllBytes(Path.Combine(DataDirectory, "Rfc4475", name + ".dat"));

    public static byte[] Rfc5118(string name) => File.ReadAllBytes(Path.Combine(DataDirectory, "Rfc5118", name + ".dat"));

    public static IReadOnlyList<string> Rfc4475Names =>
        Directory.GetFiles(Path.Combine(DataDirectory, "Rfc4475"), "*.dat").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray()!;

    public static IReadOnlyList<string> Rfc5118Names =>
        Directory.GetFiles(Path.Combine(DataDirectory, "Rfc5118"), "*.dat").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray()!;

    public static SipParseResult Datagram(byte[] bytes, SipParserLimits? limits = null) =>
        SipMessageParser.Parse(bytes, SipParseMode.Datagram, limits);

    public static SipParseResult Stream(byte[] bytes, SipParserLimits? limits = null) =>
        SipMessageParser.Parse(bytes, SipParseMode.Stream, limits);

    public static SipMessage ParseOk(byte[] bytes)
    {
        SipParseResult result = Datagram(bytes);
        Assert.True(result.Status == SipParseStatus.Success, result.Error?.ToString());
        return result.Message!;
    }

    public static SipRequest ParseRequest(byte[] bytes) => Assert.IsType<SipRequest>(ParseOk(bytes));

    public static SipResponse ParseResponse(byte[] bytes) => Assert.IsType<SipResponse>(ParseOk(bytes));

    public static SipParseError ParseError(byte[] bytes)
    {
        SipParseResult result = Datagram(bytes);
        Assert.Equal(SipParseStatus.Error, result.Status);
        return result.Error!;
    }

    /// <summary>Builds message bytes from text written with '\n' line ends (converted to CRLF).</summary>
    public static byte[] Crlf(string text) => Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));

    /// <summary>A typical INVITE of about 900 bytes as a carrier trunk sends it.</summary>
    public static byte[] TypicalInvite
    {
        get
        {
            byte[] sdp = Crlf(
                """
                v=0
                o=- 3869374553 3869374553 IN IP4 203.0.113.10
                s=-
                c=IN IP4 203.0.113.10
                t=0 0
                m=audio 16384 RTP/AVP 0 8 9 101
                a=rtpmap:0 PCMU/8000
                a=rtpmap:8 PCMA/8000
                a=rtpmap:9 G722/8000
                a=rtpmap:101 telephone-event/8000
                a=fmtp:101 0-16
                a=ptime:20
                a=sendrecv

                """);
            byte[] head = Crlf(
                $"""
                INVITE sip:+15551234567@pbx.example.com:5060;transport=udp SIP/2.0
                Via: SIP/2.0/UDP 203.0.113.10:5060;branch=z9hG4bK-524287-1---3b1d1f8a0c2e4f6a;rport
                Max-Forwards: 70
                Contact: <sip:+15557654321@203.0.113.10:5060;transport=udp>
                To: <sip:+15551234567@pbx.example.com>
                From: "Caller Name" <sip:+15557654321@carrier.example.net>;tag=a73kszlfl
                Call-ID: 9b1a8c0e2d4f6a8b0c2e4f6a8b0c2e4f@203.0.113.10
                CSeq: 1 INVITE
                Allow: INVITE, ACK, CANCEL, BYE, OPTIONS, PRACK, UPDATE, REFER, NOTIFY, INFO
                Supported: 100rel, timer, replaces
                Session-Expires: 1800;refresher=uac
                Min-SE: 90
                P-Asserted-Identity: <sip:+15557654321@carrier.example.net>
                User-Agent: Carrier-SBC/4.2
                Content-Type: application/sdp
                Content-Length: {sdp.Length}


                """);
            return [.. head, .. sdp];
        }
    }
}

/// <summary>A fact that runs only in Release builds: allocation gates (design 13.1) measure production code generation.</summary>
internal sealed class MessagesReleaseFactAttribute : FactAttribute
{
    public MessagesReleaseFactAttribute()
    {
#if DEBUG
        Skip = "Allocation gates run in Release builds; run dotnet test -c Release.";
#endif
    }
}
