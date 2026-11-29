#nullable enable

using System.Buffers;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// m-lines of kinds the model does not name (RFC 8866 section 5.14: <c>image</c>, <c>text</c>, <c>message</c>,
/// any token) keep their media token, transport, and formats through parse and write; rejected sections can be
/// produced for any kind; and the writer emits every line a SIP description needs.
/// </summary>
public sealed class SdpMediaTokenTests
{
    private static readonly SdpParser Strict = new();
    private static readonly SdpParser Tolerant = new(new SdpParserOptions { Tolerant = true });

    // Written in the writer's line order, so parse then write reproduces it byte for byte. The T.38 attributes
    // follow SIPSorcery SDPUnitTests.cs:189 and ITU-T T.38 Annex D; MSRP follows RFC 4975 section 7.4 (TCP/MSRP *);
    // BFCP follows RFC 8856 (TCP/BFCP *); real-time text follows RFC 4103 section 8 (t140 with red).
    private static readonly string MixedKinds = Sdp(
        "v=0",
        "o=- 2890844526 2890844526 IN IP4 192.0.2.1",
        "s= ",
        "c=IN IP4 192.0.2.1",
        "t=0 0",
        "m=audio 49170 RTP/AVP 0",
        "a=sendrecv",
        "a=rtpmap:0 PCMU/8000",
        "m=image 50594 udptl t38",
        "a=sendrecv",
        "a=T38FaxVersion:0",
        "a=T38MaxBitRate:14400",
        "a=T38FaxRateManagement:transferredTCF",
        "a=T38FaxUdpEC:t38UDPRedundancy",
        "m=text 11000 RTP/AVP 98 100",
        "a=sendrecv",
        "a=rtpmap:98 t140/1000",
        "a=rtpmap:100 red/1000",
        "a=fmtp:100 98/98",
        "m=message 7394 TCP/MSRP *",
        "a=sendrecv",
        "a=accept-types:text/plain",
        "a=path:msrp://192.0.2.1:7394/2s93i9;tcp",
        "m=application 50000 TCP/BFCP *",
        "a=sendrecv",
        "a=floorctrl:c-only",
        "m=Audio 0 RTP/AVP 0",
        "a=inactive",
        "m=x-hpd.data 0 TCP/x-hpd+wire ~",
        "a=mid:x",
        "a=inactive");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnnamedKinds_RoundTripByteForByte(bool tolerant)
    {
        Assert.Equal(SdpStatus.Success, Parser(tolerant).TryParse(MixedKinds, out SdpSessionDescription description));

        ReadOnlySpan<SdpMediaSection> media = description.MediaSections.Span;
        Assert.Equal(7, media.Length);
        AssertSection(media[0], SdpMediaKind.Audio, null, "RTP/AVP", payloadTypes: [0]);
        AssertSection(media[1], SdpMediaKind.Unknown, "image", "udptl", formats: ["t38"]);
        AssertSection(media[2], SdpMediaKind.Unknown, "text", "RTP/AVP", payloadTypes: [98, 100]);
        AssertSection(media[3], SdpMediaKind.Unknown, "message", "TCP/MSRP", formats: ["*"]);
        AssertSection(media[4], SdpMediaKind.Application, null, "TCP/BFCP", formats: ["*"]);
        AssertSection(media[5], SdpMediaKind.Unknown, "Audio", "RTP/AVP", payloadTypes: [0]);
        AssertSection(media[6], SdpMediaKind.Unknown, "x-hpd.data", "TCP/x-hpd+wire", formats: ["~"]);
        Assert.Equal(" ", description.SessionName);
        Assert.Equal("t140", media[2].RtpMaps.Span[0].EncodingName);
        Assert.Equal("98/98", media[2].Fmtps.Span[0].Parameters);
        Assert.Equal(["T38FaxVersion", "T38MaxBitRate", "T38FaxRateManagement", "T38FaxUdpEC"], media[1].Attributes.ToArray().Select(static a => a.Name));
        Assert.Equal("x", media[6].Mid);

        Assert.Equal(MixedKinds, Write(description));
    }

    [Fact]
    public void T38Answer_FromSipsorcery_RoundTripsWithItsToken()
    {
        // SIPSorcery SDPUnitTests.cs:189 (ParseMediaTypeImageUnitTest), with a direction line so the writer adds none.
        string t38 = Sdp(
            "v=0",
            "o=OfficeMasterDirectSIP 806542878 806542879 IN IP4 10.2.0.110",
            "s=FOIP Call",
            "c=IN IP4 10.2.0.110",
            "t=0 0",
            "m=image 50594 udptl t38",
            "a=sendrecv",
            "a=T38FaxRateManagement:transferredTCF",
            "a=T38FaxVersion:0");

        Assert.Equal(SdpStatus.Success, Strict.TryParse(t38, out SdpSessionDescription description));

        Assert.Equal(t38, Write(description));
    }

    [Theory]
    [InlineData("m=image 50594 udptl t38", "m=image 0 udptl t38")]
    [InlineData("m=image 50594 UDPTL t38", "m=image 0 UDPTL t38")]
    [InlineData("m=image 50594 udp/udptl t38", "m=image 0 udp/udptl t38")]
    [InlineData("m=text 11000 RTP/AVP 98 100", "m=text 0 RTP/AVP 98 100")]
    [InlineData("m=message 7394 TCP/MSRP *", "m=message 0 TCP/MSRP *")]
    [InlineData("m=message 7394 TCP/TLS/MSRP *", "m=message 0 TCP/TLS/MSRP *")]
    [InlineData("m=video 51372 RTP/AVP 31 32", "m=video 0 RTP/AVP 31 32")]
    [InlineData("m=video 9 UDP/TLS/RTP/SAVPF 96 97", "m=video 0 UDP/TLS/RTP/SAVPF 96 97")]
    [InlineData("m=application 9 UDP/DTLS/SCTP webrtc-datachannel", "m=application 0 UDP/DTLS/SCTP webrtc-datachannel")]
    [InlineData("m=application 50000/2 TCP/BFCP *", "m=application 0 TCP/BFCP *")]
    [InlineData("m=audio 49172 RTP/AVP 98", "m=audio 0 RTP/AVP 98")]
    [InlineData("m=x-custom 4000 x-proto fmt-1 fmt-2", "m=x-custom 0 x-proto fmt-1 fmt-2")]
    public void CreateRejected_EchoesAnyKindWithPortZeroAndInactive(string offered, string rejected)
    {
        string offer = Sdp("v=0", "o=- 1 1 IN IP4 192.0.2.1", "s=-", "c=IN IP4 192.0.2.1", "t=0 0", offered, "a=mid:m1", "a=rtcp-mux", "a=X-extra:1");
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(offer, out SdpSessionDescription parsed));

        SdpMediaSection answer = SdpAudioNegotiation.CreateRejected(parsed.MediaSections.Span[0]);

        Assert.Equal(0, answer.Port);
        Assert.Null(answer.PortCount);
        Assert.Equal(SdpMediaDirection.Inactive, answer.Direction);
        string written = Write(new SdpSessionDescription
        {
            Origin = "- 2 1 IN IP4 192.0.2.2",
            SessionName = "-",
            Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "192.0.2.2" },
            MediaSections = new[] { answer }
        });
        Assert.EndsWith("t=0 0\r\n" + rejected + "\r\na=mid:m1\r\na=inactive\r\n", written);
        Assert.Equal(SdpStatus.Success, Strict.TryParse(written, out SdpSessionDescription reparsed));
        Assert.Equal(parsed.MediaSections.Span[0].Kind, reparsed.MediaSections.Span[0].Kind);
        Assert.Equal(parsed.MediaSections.Span[0].MediaToken, reparsed.MediaSections.Span[0].MediaToken);
    }

    [Theory]
    [InlineData("m=im\"age 0 udptl t38")]
    [InlineData("m=im(age 0 udptl t38")]
    [InlineData("m=image/x 0 udptl t38")]
    [InlineData("m=image 0 udp//tl t38")]
    [InlineData("m=image 0 /udptl t38")]
    [InlineData("m=image 0 udptl/ t38")]
    [InlineData("m=image 0 udp:tl t38")]
    [InlineData("m=image 0 udptl t3:8")]
    [InlineData("m=image 0 udptl t38 a@b")]
    [InlineData("m=message 0 TCP/MSRP <*>")]
    public void Parser_RejectsMediaLinesOutsideTheTokenGrammar(string mediaLine)
    {
        string sdp = Sdp("v=0", "o=- 1 1 IN IP4 192.0.2.1", "s=-", "t=0 0", mediaLine);

        Assert.Equal(SdpStatus.InvalidSyntax, Strict.TryParse(sdp, out _));
        Assert.Equal(SdpStatus.InvalidSyntax, Tolerant.TryParse(sdp, out _));
    }

    public static TheoryData<string, SdpMediaSection> InvalidSections => new()
    {
        { "unknown kind without a token", Image() with { MediaToken = null } },
        { "unknown kind with a named token", Image() with { MediaToken = "audio" } },
        { "unknown kind with application", Image() with { MediaToken = "application" } },
        { "named kind with a token", Image() with { Kind = SdpMediaKind.Video, MediaToken = "video" } },
        { "named kind with another token", Image() with { Kind = SdpMediaKind.Video } },
        { "undefined kind", Image() with { Kind = (SdpMediaKind)9, MediaToken = null } },
        { "empty token", Image() with { MediaToken = string.Empty } },
        { "token with a space", Image() with { MediaToken = "im age" } },
        { "token with a slash", Image() with { MediaToken = "image/x" } },
        { "token with a line break", Image() with { MediaToken = "image\r\na=x" } },
        { "protocol with an empty part", Image() with { Protocol = "udp//tl" } },
        { "protocol ending in a slash", Image() with { Protocol = "udptl/" } },
        { "protocol with a colon", Image() with { Protocol = "udp:tl" } },
        { "format with a colon", Image() with { Formats = new[] { "t3:8" } } },
        { "empty format", Image() with { Formats = new[] { string.Empty } } }
    };

    [Theory]
    [MemberData(nameof(InvalidSections))]
    public void Writer_RejectsInvalidMediaTokens(string reason, SdpMediaSection media)
    {
        var description = new SdpSessionDescription { Origin = "- 1 1 IN IP4 192.0.2.1", SessionName = "-", MediaSections = new[] { media } };

        Assert.True(SdpStatus.InvalidSyntax == new SdpWriter().TryWrite(description, new ArrayBufferWriter<char>()), reason);
    }

    [Fact]
    public void Writer_WritesAnUnnamedKindBuiltInCode()
    {
        var description = new SdpSessionDescription
        {
            Origin = "- 1 1 IN IP4 192.0.2.1",
            SessionName = "-",
            Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "192.0.2.1" },
            MediaSections = new[] { Image() with { Port = 50594, Attributes = new[] { new SdpAttribute { Name = "T38FaxVersion", Value = "0" } } } }
        };

        Assert.Equal(
            Sdp("v=0", "o=- 1 1 IN IP4 192.0.2.1", "s=-", "c=IN IP4 192.0.2.1", "t=0 0", "m=image 50594 udptl t38", "a=sendrecv", "a=T38FaxVersion:0"),
            Write(description));
    }

    [Fact]
    public void SessionName_SingleSpaceRoundTripsAndEmptyIsRejected()
    {
        // RFC 8866 section 5.3 recommends "s= " for a session without a name; pjmedia writes it.
        string sdp = Sdp("v=0", "o=- 1 1 IN IP4 192.0.2.1", "s= ", "c=IN IP4 192.0.2.1", "t=0 0", "m=audio 4000 RTP/AVP 0", "a=sendrecv");
        Assert.Equal(SdpStatus.Success, Strict.TryParse(sdp, out SdpSessionDescription description));

        Assert.Equal(sdp, Write(description));
        Assert.Equal(SdpStatus.MissingRequiredAttribute, new SdpWriter().TryWrite(description with { SessionName = string.Empty }, new ArrayBufferWriter<char>()));
    }

    /// <summary>
    /// Every line a SIP offer or answer carries: o= with a chosen id and version, session-level c=, media-level
    /// direction, rtpmaps for static payload types, a=rtcp with and without an address, a=crypto, a=ptime and
    /// a=maxptime, rtcp-mux, no a=mid, on each RTP profile SIP uses.
    /// </summary>
    [Theory]
    [InlineData("RTP/AVP")]
    [InlineData("RTP/SAVP")]
    [InlineData("RTP/AVPF")]
    [InlineData("RTP/SAVPF")]
    public void Writer_EmitsEverythingASipDescriptionNeeds(string protocol)
    {
        SdpMediaSection audio = SdpAudioNegotiation.CreateOffer(
            new SdpAudioOfferOptions
            {
                Mid = null,
                Port = 40000,
                Direction = SdpMediaDirection.SendOnly,
                PayloadTypes = new byte[] { 0, 8, 101, 13 },
                RtpMaps = new SdpRtpMap[]
                {
                    new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
                    new() { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 },
                    new() { PayloadType = 101, EncodingName = "telephone-event", ClockRate = 8000 },
                    new() { PayloadType = 13, EncodingName = "CN", ClockRate = 8000 }
                },
                Fmtps = new SdpFmtp[] { new() { PayloadType = 101, Parameters = "0-15" } },
                Attributes = new[]
                {
                    SdpMediaAttributes.CreatePacketTime(TimeSpan.FromMilliseconds(20)),
                    SdpMediaAttributes.CreateMaxPacketTime(TimeSpan.FromMilliseconds(40)),
                    SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute { Port = 40001 }),
                    new SdpAttribute { Name = "crypto", Value = "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:32" }
                }
            },
            protocol) with
        {
            RtcpMux = true
        };
        SdpMediaSection second = audio with
        {
            Port = 40002,
            Direction = SdpMediaDirection.RecvOnly,
            RtcpMux = false,
            PayloadTypes = new byte[] { 0 },
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
            Fmtps = ReadOnlyMemory<SdpFmtp>.Empty,
            Attributes = new[]
            {
                SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute
                {
                    Port = 53020,
                    Connection = new SdpConnectionData { AddressType = SdpAddressType.IP6, Address = "2001:db8::7" }
                })
            }
        };
        var description = new SdpSessionDescription
        {
            Origin = "- 4611686018427387903 7 IN IP4 192.0.2.10",
            SessionName = "HPD",
            Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "192.0.2.10" },
            MediaSections = new[] { audio, second }
        };

        string written = Write(description);

        Assert.Equal(
            Sdp(
                "v=0",
                "o=- 4611686018427387903 7 IN IP4 192.0.2.10",
                "s=HPD",
                "c=IN IP4 192.0.2.10",
                "t=0 0",
                $"m=audio 40000 {protocol} 0 8 101 13",
                "a=sendonly",
                "a=rtpmap:0 PCMU/8000",
                "a=rtpmap:8 PCMA/8000",
                "a=rtpmap:101 telephone-event/8000",
                "a=rtpmap:13 CN/8000",
                "a=fmtp:101 0-15",
                "a=rtcp-mux",
                "a=ptime:20",
                "a=maxptime:40",
                "a=rtcp:40001",
                "a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:32",
                $"m=audio 40002 {protocol} 0",
                "a=recvonly",
                "a=rtpmap:0 PCMU/8000",
                "a=rtcp:53020 IN IP6 2001:db8::7"),
            written);
        Assert.Equal(SdpStatus.Success, Strict.TryParse(written, out SdpSessionDescription reparsed));
        Assert.Equal(written, Write(reparsed));
        Assert.True(SdpMediaAttributes.TryGetRtcp(reparsed.MediaSections.Span[1], out SdpRtcpAttribute rtcp));
        Assert.Equal(53020, rtcp.Port);
        Assert.Equal("2001:db8::7", rtcp.Connection!.Value.Address);
        Assert.True(SdpMediaAttributes.TryGetMaxPacketTime(reparsed.MediaSections.Span[0], ReadOnlySpan<SdpAttribute>.Empty, out TimeSpan max));
        Assert.Equal(TimeSpan.FromMilliseconds(40), max);
    }

    [Theory]
    [InlineData(0, null, null, "0")]
    [InlineData(65535, null, null, "65535")]
    [InlineData(53020, SdpAddressType.IP4, "126.16.64.4", "53020 IN IP4 126.16.64.4")]
    [InlineData(53020, SdpAddressType.IP6, "2001:2345:6789:ABCD:EF01:2345:6789:ABCD", "53020 IN IP6 2001:2345:6789:ABCD:EF01:2345:6789:ABCD")]
    [InlineData(9, SdpAddressType.IP4, "pbx.example.com", "9 IN IP4 pbx.example.com")]
    public void CreateRtcp_WritesRfc3605FormsThatParseBack(int port, SdpAddressType? addressType, string? address, string value)
    {
        var rtcp = new SdpRtcpAttribute
        {
            Port = port,
            Connection = addressType is { } type ? new SdpConnectionData { AddressType = type, Address = address! } : null
        };

        SdpAttribute attribute = SdpMediaAttributes.CreateRtcp(rtcp);

        Assert.Equal("rtcp", attribute.Name);
        Assert.Equal(value, attribute.Value);
        Assert.True(SdpMediaAttributes.TryParseRtcp(attribute.Value, out SdpRtcpAttribute parsed));
        Assert.Equal(port, parsed.Port);
        Assert.Equal(address, parsed.Connection?.Address);
    }

    [Fact]
    public void CreateHelpers_RejectValuesTheyCannotWrite()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute { Port = 65536 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute { Port = -1 }));
        Assert.Throws<ArgumentException>(() => SdpMediaAttributes.CreateRtcp(Rtcp("233.252.0.1/127")));
        Assert.Throws<ArgumentException>(() => SdpMediaAttributes.CreateRtcp(Rtcp("192.0.2.1 extra")));
        Assert.Throws<ArgumentException>(() => SdpMediaAttributes.CreateRtcp(Rtcp(string.Empty)));
        Assert.Throws<ArgumentException>(() => SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute
        {
            Port = 9,
            Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "233.252.0.1", Ttl = 127 }
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => SdpMediaAttributes.CreatePacketTime(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => SdpMediaAttributes.CreatePacketTime(TimeSpan.FromMilliseconds(20.5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SdpMediaAttributes.CreateMaxPacketTime(TimeSpan.FromMilliseconds(-40)));
        Assert.Equal("30", SdpMediaAttributes.CreatePacketTime(TimeSpan.FromMilliseconds(30)).Value);
        Assert.Equal("maxptime", SdpMediaAttributes.CreateMaxPacketTime(TimeSpan.FromMilliseconds(60)).Name);

        static SdpRtcpAttribute Rtcp(string address) =>
            new() { Port = 9, Connection = new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = address } };
    }

    private static SdpMediaSection Image() => new()
    {
        Kind = SdpMediaKind.Unknown,
        MediaToken = "image",
        Port = 0,
        Protocol = "udptl",
        Formats = new[] { "t38" }
    };

    private static void AssertSection(
        in SdpMediaSection media,
        SdpMediaKind kind,
        string? token,
        string protocol,
        byte[]? payloadTypes = null,
        string[]? formats = null)
    {
        Assert.Equal(kind, media.Kind);
        Assert.Equal(token, media.MediaToken);
        Assert.Equal(protocol, media.Protocol);
        Assert.Equal(payloadTypes ?? [], media.PayloadTypes.ToArray());
        Assert.Equal(formats ?? [], media.Formats.ToArray());
    }

    private static SdpParser Parser(bool tolerant) => tolerant ? Tolerant : Strict;

    private static string Sdp(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Write(in SdpSessionDescription description)
    {
        var buffer = new ArrayBufferWriter<char>();
        Assert.Equal(SdpStatus.Success, new SdpWriter().TryWrite(description, buffer));
        return new string(buffer.WrittenSpan);
    }
}
