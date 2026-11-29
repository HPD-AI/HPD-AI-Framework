#nullable enable

using System.Buffers;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// Session-level direction, tolerant parsing, and the typed media attributes SIP needs. Real-world
/// samples come from SIPSorcery's SDP unit tests (test/unit/net/SDP/SDPUnitTests.cs), RFC 3264
/// section 10, and RFC 4317.
/// </summary>
public sealed class SdpSipParsingTests
{
    private static readonly SdpParser Strict = new();
    private static readonly SdpParser Tolerant = new(new SdpParserOptions { Tolerant = true });

    // SIPSorcery SDPUnitTests.cs:44 (ParseSDPUnitTest): Asterisk-style offer.
    private const string AsteriskOffer =
        "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\n" +
        "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
        "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20\r\na=sendrecv";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionRecvOnly_WithMediaSendOnly_KeepsBothDirections(bool tolerant)
    {
        // SIPSorcery SDPUnitTests.cs:323-342 (GetAnnMediaSteamDiffToStreamStatusUnitTest).
        const string Sdp =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\na=recvonly\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20\r\na=sendonly";

        Assert.Equal(SdpStatus.Success, Parser(tolerant).TryParse(Sdp, out SdpSessionDescription description));

        Assert.Equal(SdpMediaDirection.RecvOnly, description.Direction);
        Assert.Equal(SdpMediaDirection.SendOnly, description.MediaSections.Span[0].Direction);
        Assert.DoesNotContain(description.Attributes.ToArray(), static attribute => attribute.Name is "recvonly");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionRecvOnly_WithoutMediaDirection_IsInherited(bool tolerant)
    {
        // SIPSorcery SDPUnitTests.cs:283-302 (GetSessionMediaSteamStatusUnitTest).
        const string Sdp =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\na=recvonly\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20";

        Assert.Equal(SdpStatus.Success, Parser(tolerant).TryParse(Sdp, out SdpSessionDescription description));

        Assert.Equal(SdpMediaDirection.RecvOnly, description.Direction);
        Assert.Equal(SdpMediaDirection.RecvOnly, description.MediaSections.Span[0].Direction);
    }

    [Fact]
    public void NoDirectionAnywhere_LeavesSessionUnsetAndMediaSendRecv()
    {
        // SIPSorcery SDPUnitTests.cs:349-363 (GetAnnMediaSteamNotreamStatusAttributesUnitTest).
        const string Sdp =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20";

        Assert.Equal(SdpStatus.Success, Strict.TryParse(Sdp, out SdpSessionDescription description));

        Assert.Null(description.Direction);
        Assert.Equal(SdpMediaDirection.SendRecv, description.MediaSections.Span[0].Direction);
        Assert.DoesNotContain("a=sendrecv\r\nm=", Write(description));
    }

    [Fact]
    public void SessionInactive_IsInheritedPerSectionAndOverriddenWhereStated()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=inactive
m=audio 49170 RTP/AVP 0
m=audio 49172 RTP/AVP 8
a=sendrecv
m=video 0 RTP/AVP 31
""";

        Assert.Equal(SdpStatus.Success, Strict.TryParse(Sdp, out SdpSessionDescription description));

        ReadOnlySpan<SdpMediaSection> media = description.MediaSections.Span;
        Assert.Equal(SdpMediaDirection.Inactive, description.Direction);
        Assert.Equal(SdpMediaDirection.Inactive, media[0].Direction);
        Assert.Equal(SdpMediaDirection.SendRecv, media[1].Direction);
        Assert.Equal(SdpMediaDirection.Inactive, media[2].Direction);
    }

    [Fact]
    public void SessionDirection_IsWrittenOnlyWhenSetAndRoundTrips()
    {
        const string Sdp =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\na=recvonly\r\n" +
            "m=audio 12228 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\na=sendonly\r\n";
        const string Expected =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\na=recvonly\r\n" +
            "m=audio 12228 RTP/AVP 0\r\na=sendonly\r\na=rtpmap:0 PCMU/8000\r\n";
        Assert.Equal(SdpStatus.Success, Strict.TryParse(Sdp, out SdpSessionDescription description));

        string written = Write(description);

        Assert.Equal(Expected, written);
        Assert.Equal(SdpStatus.Success, Strict.TryParse(written, out SdpSessionDescription reparsed));
        Assert.Equal(SdpMediaDirection.RecvOnly, reparsed.Direction);
        Assert.Equal(SdpMediaDirection.SendOnly, reparsed.MediaSections.Span[0].Direction);

        string withoutSession = Write(description with { Direction = null });
        Assert.DoesNotContain("t=0 0\r\na=recvonly", withoutSession);
        Assert.Contains("a=sendonly", withoutSession);
    }

    [Fact]
    public void Writer_RejectsAnUndefinedSessionDirection()
    {
        var description = new SdpSessionDescription
        {
            Origin = "- 1 1 IN IP4 192.0.2.1",
            SessionName = "-",
            Direction = (SdpMediaDirection)9,
            MediaSections = new[] { new SdpMediaSection { Kind = SdpMediaKind.Audio, Protocol = "RTP/AVP", Port = 4000, PayloadTypes = new byte[] { 0 } } }
        };

        Assert.Equal(SdpStatus.InvalidSyntax, new SdpWriter().TryWrite(description, new ArrayBufferWriter<char>()));
    }

    [Fact]
    public void Tolerant_SkipsLeadingWhitespaceThatStrictRejects()
    {
        // SIPSorcery SDPUnitTests.cs:88 (ParseTelephoneEventSDPUnitTest): every line indented.
        const string Indented =
            " v=0\r\n o=root 3285 3285 IN IP4 10.0.0.4\r\n s=session\r\n c=IN IP4 10.0.0.4\r\n t=0 0\r\n" +
            " m=audio 12228 RTP/AVP 0 101\r\n a=rtpmap:0 PCMU/8000\r\n a=rtpmap:101 telephone-event/8000\r\n" +
            " a=fmtp:101 0-16\r\n a=silenceSupp:off - - - -\r\n a=ptime:20\r\n a=sendrecv";

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(Indented, out _));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Indented, out SdpSessionDescription description));

        Assert.Equal("root 3285 3285 IN IP4 10.0.0.4", description.Origin);
        Assert.Equal("session", description.SessionName);
        Assert.Equal("10.0.0.4", description.Connection!.Value.Address);
        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.Equal([0, 101], audio.PayloadTypes.ToArray());
        Assert.Equal("telephone-event", audio.RtpMaps.Span[1].EncodingName);
        Assert.Equal("0-16", audio.Fmtps.Span[0].Parameters);
    }

    [Fact]
    public void Tolerant_ReadsTheIndentedBriaOffer()
    {
        // SIPSorcery SDPUnitTests.cs:109 (ParseBadFormatBriaSDPUnitTest): some lines indented, static PTs without rtpmap.
        const string Bria = " v=0\r\no=- 5 2 IN IP4 10.1.1.2\r\n s=CounterPath Bria\r\nc=IN IP4 144.137.16.240\r\nt=0 0\r\n m=audio 34640 RTP/AVP 0 8 101\r\na=sendrecv\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\na=alt:1 1 : STu/ZtOu 7hiLQmUp 10.1.1.2 34640\r\n";

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(Bria, out _));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Bria, out SdpSessionDescription description));

        Assert.Equal("CounterPath Bria", description.SessionName);
        Assert.Equal("144.137.16.240", description.Connection!.Value.Address);
        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.Equal(34640, audio.Port);
        Assert.Equal([0, 8, 101], audio.PayloadTypes.ToArray());
        Assert.Equal("1 1 : STu/ZtOu 7hiLQmUp 10.1.1.2 34640", Assert.Single(audio.Attributes.ToArray(), static a => a.Name == "alt").Value);
    }

    [Theory]
    [InlineData("a=rtpmap:18 G729/8000")]
    [InlineData("a=fmtp:18 annexb=no")]
    [InlineData("a=rtcp-fb:18 nack")]
    public void Tolerant_DropsBindingsForUnlistedPayloadTypes(string unlisted)
    {
        string sdp = string.Join(
            "\r\n",
            "v=0",
            "o=- 1 1 IN IP4 192.0.2.1",
            "s=-",
            "c=IN IP4 192.0.2.1",
            "t=0 0",
            "m=audio 4000 RTP/AVP 0 101",
            "a=rtpmap:0 PCMU/8000",
            unlisted,
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-15",
            string.Empty);

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(sdp, out _));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(sdp, out SdpSessionDescription description));

        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.Equal([0, 101], audio.RtpMaps.ToArray().Select(static map => map.PayloadType).ToArray());
        Assert.Equal([(byte)101], audio.Fmtps.ToArray().Select(static fmtp => fmtp.PayloadType).ToArray());
        Assert.Empty(audio.RtcpFeedback.ToArray());
    }

    [Fact]
    public void Tolerant_KeepsTheFirstOfDuplicateFmtps()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 0 101
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
a=fmtp:101 0-15
""";

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(Sdp, out _));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));

        Assert.Equal("0-16", Assert.Single(description.MediaSections.Span[0].Fmtps.ToArray()).Parameters);
    }

    [Theory]
    [InlineData("a=rtcp-mux", "rtcp-mux", null)]
    [InlineData("a=rtpmap:0 PCMU/8000", "rtpmap", "0 PCMU/8000")]
    [InlineData("a=mid:audio", "mid", "audio")]
    [InlineData("a=rtcp-rsize", "rtcp-rsize", null)]
    [InlineData("a=fmtp:101 0-15", "fmtp", "101 0-15")]
    [InlineData("a=rtcp-fb:* nack", "rtcp-fb", "* nack")]
    [InlineData("a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level", "extmap", "1 urn:ietf:params:rtp-hdrext:ssrc-audio-level")]
    [InlineData("a=ssrc:1234 cname:pbx", "ssrc", "1234 cname:pbx")]
    [InlineData("a=msid:stream track", "msid", "stream track")]
    [InlineData("a=candidate:1 1 udp 1 192.0.2.1 4000 typ host", "candidate", "1 1 udp 1 192.0.2.1 4000 typ host")]
    [InlineData("a=end-of-candidates", "end-of-candidates", null)]
    public void Tolerant_StoresSessionLevelMediaAttributesAsSessionAttributes(string line, string name, string? value)
    {
        string sdp = string.Join(
            "\r\n",
            "v=0",
            "o=- 1 1 IN IP4 192.0.2.1",
            "s=-",
            "c=IN IP4 192.0.2.1",
            "t=0 0",
            line,
            "m=audio 4000 RTP/AVP 0",
            string.Empty);

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(sdp, out _));

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(sdp, out SdpSessionDescription description));

        SdpAttribute stored = Assert.Single(description.Attributes.ToArray());
        Assert.Equal(name, stored.Name);
        Assert.Equal(value, stored.Value);
        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.False(audio.RtcpMux);
        Assert.Null(audio.Mid);
        Assert.Empty(audio.RtpMaps.ToArray());
    }

    [Theory]
    [InlineData("v=1\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nt=0 0\r\n", SdpStatus.UnsupportedVersion)]
    [InlineData("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\n", SdpStatus.MissingRequiredAttribute)]
    [InlineData("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0 0\r\n", SdpStatus.InvalidSyntax)]
    [InlineData("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nt=0 0\r\nm=audio 4000 RTP/AVP 96\r\na=rtpmap:96 opus/48000/2\r\na=rtpmap:96 PCMU/8000\r\n", SdpStatus.InvalidSyntax)]
    [InlineData("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\na=rtpmap:0 PCMU/0\r\n", SdpStatus.InvalidSyntax)]
    [InlineData("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nt=0 0\r\nmid:1\r\n", SdpStatus.InvalidSyntax)]
    public void Tolerant_KeepsEveryOtherRuleStrict(string sdp, SdpStatus expected)
    {
        Assert.Equal(expected, Tolerant.TryParse(sdp, out _));
    }

    [Fact]
    public void Tolerant_ParsesAWellFormedWebRtcOfferExactlyLikeStrict()
    {
        const string Offer = """
v=0
o=- 4611733057959812032 2 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:ufrag123
a=ice-pwd:password456
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtcp-rsize
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 transport-cc
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=setup:actpass
a=candidate:1 1 udp 2122260223 192.0.2.1 54400 typ host generation 0
a=end-of-candidates
a=ssrc:1234 cname:test-cname
a=msid:stream track
""";

        Assert.Equal(SdpStatus.Success, Strict.TryParse(Offer, out SdpSessionDescription strict));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Offer, out SdpSessionDescription tolerant));

        Assert.Equal(Write(strict), Write(tolerant));
    }

    [Fact]
    public void AsteriskOffer_ParsesWithTypedTimingAndTelephoneEvents()
    {
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(AsteriskOffer, out SdpSessionDescription description));

        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.Equal(12228, audio.Port);
        Assert.Equal("RTP/AVP", audio.Protocol);
        Assert.Equal([0, 101], audio.PayloadTypes.ToArray());
        Assert.True(SdpMediaAttributes.TryGetPacketTime(audio, description.Attributes.Span, out TimeSpan packetTime));
        Assert.Equal(TimeSpan.FromMilliseconds(20), packetTime);
        Assert.False(SdpMediaAttributes.TryGetMaxPacketTime(audio, description.Attributes.Span, out _));
        Assert.False(SdpMediaAttributes.TryGetRtcp(audio, out _));
        Assert.Equal("off - - - -", Assert.Single(audio.Attributes.ToArray(), static a => a.Name == "silenceSupp").Value);
    }

    [Fact]
    public void CiscoOffer_WithRejectedVideoAndText_Parses()
    {
        // SIPSorcery SDPUnitTests.cs:168 (ParseAudioAndVideoConnectionsUnitTest).
        const string Cisco =
            "v=0\r\no=Cisco-SIPUA 6396 0 IN IP4 101.180.234.134\r\ns=SIP Call\r\nt=0 0\r\n" +
            "m=audio 19586 RTP/AVP 0\r\nc=IN IP4 101.180.234.134\r\na=rtpmap:0 PCMU/8000\r\na=sendrecv\r\n" +
            "m=video 0 RTP/AVP 96\r\nc=IN IP4 10.0.0.10\r\n" +
            "m=text 11000 RTP/AVP 98 100\r\na=rtpmap:98 t140/1000\r\na=fmtp:100 98/98";

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Cisco, out SdpSessionDescription description));

        ReadOnlySpan<SdpMediaSection> media = description.MediaSections.Span;
        Assert.Null(description.Connection);
        Assert.Equal(3, media.Length);
        Assert.Equal(SdpMediaKind.Audio, media[0].Kind);
        Assert.Equal("101.180.234.134", media[0].Connection!.Value.Address);
        Assert.Equal(SdpMediaKind.Video, media[1].Kind);
        Assert.Equal(0, media[1].Port);
        Assert.Equal("10.0.0.10", media[1].Connection!.Value.Address);
        Assert.Equal(SdpMediaKind.Unknown, media[2].Kind);
        Assert.Equal("text", media[2].MediaToken);
        Assert.Null(media[0].MediaToken);
        Assert.Equal("98/98", media[2].Fmtps.Span[0].Parameters);
    }

    [Fact]
    public void T38ImageOffer_ParsesAsANonRtpSection()
    {
        // SIPSorcery SDPUnitTests.cs:189 (ParseMediaTypeImageUnitTest).
        const string T38 =
            "v=0\r\no=OfficeMasterDirectSIP 806542878 806542879 IN IP4 10.2.0.110\r\ns=FOIP Call\r\nc=IN IP4 10.2.0.110\r\nt=0 0\r\n" +
            "m=image 50594 udptl t38\r\na=T38FaxRateManagement:transferredTCF\r\na=T38FaxVersion:0";

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(T38, out SdpSessionDescription description));

        SdpMediaSection image = Assert.Single(description.MediaSections.ToArray());
        Assert.Equal(SdpMediaKind.Unknown, image.Kind);
        Assert.Equal("image", image.MediaToken);
        Assert.Equal("udptl", image.Protocol);
        Assert.Equal(["t38"], image.Formats.ToArray());
        Assert.True(image.PayloadTypes.IsEmpty);
    }

    [Fact]
    public void EdgeOffer_ReadsRtcpAttributeWithAddressAndMaxPacketTime()
    {
        // SIPSorcery SDPUnitTests.cs:212 (ParseEdgeBrowserSdpUnitTest), abridged: fingerprint and candidates
        // left out, and the rejected video m-line, which Edge sent with no format, lists 96.
        const string Edge = """
v=0
o=- 8028343537520473029 0 IN IP4 127.0.0.1
s=-
t=0 0
a=msid-semantic: WMS
a=group:BUNDLE audio
m=audio 7038 UDP/TLS/RTP/SAVPF 0
c=IN IP4 10.0.75.1
a=rtpmap:0 PCMU/8000
a=rtcp:9 IN IP4 0.0.0.0
a=setup:active
a=mid:audio
a=maxptime:60
a=recvonly
a=ice-ufrag:1Fs+
a=ice-pwd:oiLbCgce1c9xzyamdrWtn9Q/
a=rtcp-mux
m=video 0 UDP/TLS/RTP/SAVPF 96
c=IN IP4 0.0.0.0
a=inactive
""";

        Assert.Equal(SdpStatus.Success, Strict.TryParse(Edge, out SdpSessionDescription description));

        SdpMediaSection audio = description.MediaSections.Span[0];
        Assert.True(SdpMediaAttributes.TryGetRtcp(audio, out SdpRtcpAttribute rtcp));
        Assert.Equal(9, rtcp.Port);
        Assert.Equal(SdpAddressType.IP4, rtcp.Connection!.Value.AddressType);
        Assert.Equal("0.0.0.0", rtcp.Connection.Value.Address);
        Assert.True(SdpMediaAttributes.TryGetMaxPacketTime(audio, description.Attributes.Span, out TimeSpan maxPacketTime));
        Assert.Equal(TimeSpan.FromMilliseconds(60), maxPacketTime);
        Assert.False(SdpMediaAttributes.TryGetPacketTime(audio, description.Attributes.Span, out _));
    }

    [Fact]
    public void Rfc3264Section10_1_OfferAndAnswerParse()
    {
        // RFC 3264 section 10.1, first offer and answer: the answer rejects the first video stream with port 0.
        const string Offer = """
v=0
o=alice 2890844526 2890844526 IN IP4 host.anywhere.com
s=
c=IN IP4 host.anywhere.com
t=0 0
m=audio 49170 RTP/AVP 0
a=rtpmap:0 PCMU/8000
m=video 51372 RTP/AVP 31
a=rtpmap:31 H261/90000
m=video 53000 RTP/AVP 32
a=rtpmap:32 MPV/90000
""";
        const string Answer = """
v=0
o=bob 2890844730 2890844730 IN IP4 host.example.com
s=
c=IN IP4 host.example.com
t=0 0
m=audio 49920 RTP/AVP 0
a=rtpmap:0 PCMU/8000
m=video 0 RTP/AVP 31
m=video 53000 RTP/AVP 32
a=rtpmap:32 MPV/90000
""";

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Offer, out SdpSessionDescription offer));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Answer, out SdpSessionDescription answer));

        Assert.Equal("host.anywhere.com", offer.Connection!.Value.Address);
        Assert.Equal(3, offer.MediaSections.Length);
        Assert.Equal(0, answer.MediaSections.Span[1].Port);
        Assert.Equal(53000, answer.MediaSections.Span[2].Port);
        Assert.Equal("MPV", answer.MediaSections.Span[2].RtpMaps.Span[0].EncodingName);
    }

    [Fact]
    public void Rfc3264Section10_1_SecondOfferAddsARecvOnlyEventStream()
    {
        // RFC 3264 section 10.1, Bob's second offer (the RFC writes "telephone-events") and Alice's answer.
        const string Offer = """
v=0
o=bob 2890844730 2890844731 IN IP4 host.example.com
s=
c=IN IP4 host.example.com
t=0 0
m=audio 65422 RTP/AVP 0
a=rtpmap:0 PCMU/8000
m=video 0 RTP/AVP 31
m=video 53000 RTP/AVP 32
a=rtpmap:32 MPV/90000
m=audio 51434 RTP/AVP 110
a=rtpmap:110 telephone-events/8000
a=recvonly
""";
        const string Answer = """
v=0
o=alice 2890844526 2890844527 IN IP4 host.anywhere.com
s=
c=IN IP4 host.anywhere.com
t=0 0
m=audio 49170 RTP/AVP 0
a=rtpmap:0 PCMU/8000
m=video 0 RTP/AVP 31
a=rtpmap:31 H261/90000
m=video 53000 RTP/AVP 32
a=rtpmap:32 MPV/90000
m=audio 53122 RTP/AVP 110
a=rtpmap:110 telephone-events/8000
a=sendonly
""";

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Offer, out SdpSessionDescription offer));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Answer, out SdpSessionDescription answer));

        Assert.Equal(SdpMediaDirection.SendRecv, offer.MediaSections.Span[0].Direction);
        Assert.Equal(SdpMediaDirection.RecvOnly, offer.MediaSections.Span[3].Direction);
        Assert.Equal(SdpMediaDirection.SendOnly, answer.MediaSections.Span[3].Direction);
        Assert.Equal(
            SdpMediaDirection.SendOnly,
            SdpAudioNegotiation.AnswerDirection(offer.MediaSections.Span[3].Direction, SdpMediaDirection.SendRecv));
    }

    [Fact]
    public void ChromeOffer_ParsesStrictAndTolerantAlike()
    {
        Assert.Equal(SdpStatus.Success, Strict.TryParse(SdpAudioAnswerRuleTests.ChromeOffer, out SdpSessionDescription strict));
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(SdpAudioAnswerRuleTests.ChromeOffer, out SdpSessionDescription tolerant));

        Assert.Equal(Write(strict), Write(tolerant));
        SdpMediaSection audio = strict.MediaSections.Span[0];
        Assert.Equal(13, audio.PayloadTypes.Length);
        Assert.True(SdpMediaAttributes.TryGetRtcp(audio, out SdpRtcpAttribute rtcp));
        Assert.Equal(9, rtcp.Port);
    }

    [Fact]
    public void PacketTime_FallsBackToTheSessionLevelAndMediaWins()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=ptime:30
a=maxptime:60
m=audio 4000 RTP/AVP 0
m=audio 4002 RTP/AVP 8
a=ptime:20
a=maxptime:40
""";

        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));
        ReadOnlySpan<SdpAttribute> session = description.Attributes.Span;
        SdpMediaSection inherits = description.MediaSections.Span[0];
        SdpMediaSection overrides = description.MediaSections.Span[1];

        Assert.True(SdpMediaAttributes.TryGetPacketTime(inherits, session, out TimeSpan inheritedPacketTime));
        Assert.Equal(TimeSpan.FromMilliseconds(30), inheritedPacketTime);
        Assert.True(SdpMediaAttributes.TryGetMaxPacketTime(inherits, session, out TimeSpan inheritedMax));
        Assert.Equal(TimeSpan.FromMilliseconds(60), inheritedMax);
        Assert.False(SdpMediaAttributes.TryGetPacketTime(inherits, ReadOnlySpan<SdpAttribute>.Empty, out _));

        Assert.True(SdpMediaAttributes.TryGetPacketTime(overrides, session, out TimeSpan ownPacketTime));
        Assert.Equal(TimeSpan.FromMilliseconds(20), ownPacketTime);
        Assert.True(SdpMediaAttributes.TryGetMaxPacketTime(overrides, session, out TimeSpan ownMax));
        Assert.Equal(TimeSpan.FromMilliseconds(40), ownMax);
    }

    [Theory]
    [InlineData("ptime", "20.5", 20.5)]
    [InlineData("ptime", " 20 ", 20.0)]
    [InlineData("ptime", "0", null)]
    [InlineData("ptime", "-20", null)]
    [InlineData("ptime", "twenty", null)]
    [InlineData("ptime", null, null)]
    public void PacketTime_ParsesPositiveMilliseconds(string name, string? value, double? expected)
    {
        var media = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 0 },
            Attributes = new[] { new SdpAttribute { Name = name, Value = value } }
        };

        bool found = SdpMediaAttributes.TryGetPacketTime(media, ReadOnlySpan<SdpAttribute>.Empty, out TimeSpan packetTime);

        Assert.Equal(expected is not null, found);
        if (expected is { } milliseconds)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), packetTime);
        }
    }

    [Theory]
    [InlineData("53020", 53020, null, null)]
    [InlineData("53020 IN IP4 126.16.64.4", 53020, SdpAddressType.IP4, "126.16.64.4")]
    [InlineData("53020 IN IP6 2001:2345:6789:ABCD:EF01:2345:6789:ABCD", 53020, SdpAddressType.IP6, "2001:2345:6789:ABCD:EF01:2345:6789:ABCD")]
    [InlineData("9  IN  IP4  0.0.0.0", 9, SdpAddressType.IP4, "0.0.0.0")]
    public void Rtcp_ParsesRfc3605Forms(string value, int port, SdpAddressType? addressType, string? address)
    {
        // RFC 3605 section 2.1 examples.
        Assert.True(SdpMediaAttributes.TryParseRtcp(value, out SdpRtcpAttribute rtcp));

        Assert.Equal(port, rtcp.Port);
        Assert.Equal(addressType, rtcp.Connection?.AddressType);
        Assert.Equal(address, rtcp.Connection?.Address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rtcp")]
    [InlineData("70000")]
    [InlineData("-1")]
    [InlineData("53020 IN IP4")]
    [InlineData("53020 IN IPX 192.0.2.1")]
    [InlineData("53020 ATM NSAP 47.0091")]
    [InlineData("53020 IN IP4 233.252.0.1/127")]
    [InlineData("53020 IN IP4 192.0.2.1 extra")]
    public void Rtcp_RejectsMalformedValues(string value)
    {
        Assert.False(SdpMediaAttributes.TryParseRtcp(value, out _));
    }

    [Fact]
    public void Offer_WithoutMid_WritesNoMidLine()
    {
        var local = new SdpAudioOfferOptions
        {
            Mid = null,
            Port = 4000,
            PayloadTypes = new byte[] { 0, 101 },
            RtpMaps = new SdpRtpMap[]
            {
                new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
                new() { PayloadType = 101, EncodingName = "telephone-event", ClockRate = 8000 }
            },
            Fmtps = new SdpFmtp[] { new() { PayloadType = 101, Parameters = "0-15" } }
        };
        SdpMediaSection offer = SdpAudioNegotiation.CreateOffer(local, "RTP/AVP");
        var description = new SdpSessionDescription
        {
            Origin = "- 1 1 IN IP4 192.0.2.1",
            SessionName = "HPD",
            Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "192.0.2.1" },
            MediaSections = new[] { offer }
        };

        string written = Write(description);

        Assert.Null(offer.Mid);
        Assert.DoesNotContain("a=mid", written);
        Assert.Contains("m=audio 4000 RTP/AVP 0 101\r\na=sendrecv\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\n", written);
    }

    private static SdpParser Parser(bool tolerant) => tolerant ? Tolerant : Strict;

    private static string Write(in SdpSessionDescription description)
    {
        var buffer = new ArrayBufferWriter<char>();
        Assert.Equal(SdpStatus.Success, new SdpWriter().TryWrite(description, buffer));
        return new string(buffer.WrittenSpan);
    }
}
