#nullable enable

using System.Buffers;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// <c>a=ssrc-group</c> (RFC 5576 section 4.2) parsed and written, and the RTX negotiation vectors of design section 8 for audio sections (RFC 4588
/// section 8.1, RFC 9429 sections 5.3.1 and 5.10).
/// </summary>
public sealed class SdpSsrcGroupAndRtxTests
{
    // The rule set the WebRTC and LiveKit routes use: the audio rules with RTX (design section 8: the vectors run through it).
    private static readonly SdpFormatRules AudioRtx = AudioSdpFormatRules.WithRtx;

    private const string AudioWithFid = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=audio 9 UDP/TLS/RTP/SAVPF 111 112
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:112 rtx/48000/2
a=fmtp:112 apt=111;rtx-time=3000
a=rtcp-fb:111 nack
a=ssrc-group:FID 1111 2222
a=ssrc:1111 cname:alpha
a=ssrc:2222 cname:alpha
""";

    private static SdpMediaSection ParseMedia(string sdp)
    {
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(sdp, out SdpSessionDescription description));
        return description.MediaSections.Span[0];
    }

    private static SdpMediaFormat Audio(byte payloadType, string name, int clock, int? channels, string? fmtp = null, params SdpRtcpFeedback[] feedback) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = clock, ChannelCount = channels },
        Fmtp = fmtp,
        RtcpFeedback = feedback
    };

    private static SdpMediaOfferOptions Local(params SdpMediaFormat[] formats) => new() { Kind = SdpMediaKind.Audio, Mid = "0", Formats = formats };

    private static bool Answer(in SdpMediaSection offer, SdpMediaOfferOptions local, out SdpMediaSection answer) =>
        SdpMediaNegotiator.TryAnswer(offer, local, "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, AudioRtx, out answer);

    private static string? FmtpOf(in SdpMediaSection section, byte payloadType)
    {
        foreach (SdpFmtp fmtp in section.Fmtps.Span)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp.Parameters;
            }
        }

        return null;
    }

    // ---- a=ssrc-group

    [Fact]
    public void Rfc5576Section4_2_AFidGroupIsParsedAsATypedGroup_InTheOrderWritten()
    {
        SdpMediaSection media = ParseMedia(AudioWithFid);

        SdpSsrcGroup group = Assert.Single(media.SsrcGroups.ToArray());
        Assert.Equal("FID", group.Semantics);
        Assert.Equal(SdpSsrcGroup.FlowIdentification, group.Semantics);
        Assert.Equal([1111u, 2222u], group.Ssrcs.ToArray());
        Assert.Equal(2, media.SsrcAttributes.Length);
        Assert.DoesNotContain(media.Attributes.ToArray(), static a => a.Name == "ssrc-group");
    }

    [Fact]
    public void Rfc5576Section4_2_AGroupOfAnySemanticsAndSize_IsKept_NotInterpreted()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=video 9 UDP/TLS/RTP/SAVPF 96
c=IN IP4 0.0.0.0
a=rtpmap:96 VP8/90000
a=ssrc-group:SIM 1 2 3
a=ssrc-group:FID 1 4
a=ssrc-group:FEC-FR 1 5
a=ssrc-group:FID
""";

        SdpMediaSection media = ParseMedia(Sdp);

        SdpSsrcGroup[] groups = media.SsrcGroups.ToArray();
        Assert.Equal(["SIM", "FID", "FEC-FR", "FID"], groups.Select(static g => g.Semantics).ToArray());
        Assert.Equal([1u, 2u, 3u], groups[0].Ssrcs.ToArray());
        Assert.Equal([1u, 4u], groups[1].Ssrcs.ToArray());
        Assert.Empty(groups[3].Ssrcs.ToArray());
    }

    [Fact]
    public void Rfc5576Section4_2_AMalformedGroupIsRefused()
    {
        foreach (string line in new[] { "a=ssrc-group:FID 1111 abc", "a=ssrc-group:FID 1111 -2", "a=ssrc-group:FID 1111 4294967296", "a=ssrc-group:", "a=ssrc-group:FID  1111" })
        {
            string sdp = AudioWithFid.Replace("a=ssrc-group:FID 1111 2222", line, StringComparison.Ordinal);

            Assert.Equal(SdpStatus.InvalidSyntax, new SdpParser().TryParse(sdp, out _));
        }
    }

    [Fact]
    public void Rfc5576Section4_2_ASourceGroupBelongsToAMediaSection()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
a=ssrc-group:FID 1 2
t=0 0
m=audio 9 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=rtpmap:111 opus/48000/2
""";

        Assert.Equal(SdpStatus.InvalidSyntax, new SdpParser().TryParse(Sdp, out _));
    }

    [Fact]
    public void ASsrcGroup_IsWrittenBeforeTheSsrcLines_AndParsesBackToTheSameGroup()
    {
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(AudioWithFid, out SdpSessionDescription description));
        var buffer = new ArrayBufferWriter<char>();

        Assert.Equal(SdpStatus.Success, new SdpWriter().TryWrite(description, buffer));
        string written = new(buffer.WrittenSpan);

        int group = written.IndexOf("a=ssrc-group:FID 1111 2222\r\n", StringComparison.Ordinal);
        int first = written.IndexOf("a=ssrc:1111 cname:alpha\r\n", StringComparison.Ordinal);
        Assert.True(group >= 0 && group < first, written);
        SdpMediaSection reparsed = ParseMedia(written);
        Assert.Equal([1111u, 2222u], Assert.Single(reparsed.SsrcGroups.ToArray()).Ssrcs.ToArray());
    }

    [Fact]
    public void TheWriterRefusesAGroupWithAnInvalidSemanticsToken()
    {
        SdpSessionDescription description = default;
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(AudioWithFid, out description));
        SdpMediaSection media = description.MediaSections.Span[0] with { };
        var bad = new SdpSessionDescription
        {
            Origin = description.Origin,
            SessionName = description.SessionName,
            MediaSections = new[]
            {
                new SdpMediaSection
                {
                    Kind = SdpMediaKind.Audio,
                    Protocol = "UDP/TLS/RTP/SAVPF",
                    Port = 9,
                    PayloadTypes = new byte[] { 111 },
                    RtpMaps = media.RtpMaps,
                    SsrcGroups = new[] { new SdpSsrcGroup { Semantics = "F ID", Ssrcs = new uint[] { 1 } } }
                }
            }
        };

        Assert.Equal(SdpStatus.InvalidSyntax, new SdpWriter().TryWrite(bad, new ArrayBufferWriter<char>()));
    }

    [Fact]
    public void AnOfferAndAnAnswer_CarryTheGroupsOfTheLocalSide()
    {
        SdpMediaOfferOptions options = Local(Audio(111, "opus", 48000, 2), Audio(112, "rtx", 48000, 2, "apt=111")) with
        {
            SsrcAttributes = new[]
            {
                new SdpSsrcAttribute { Ssrc = 5, Attribute = "cname", Value = "x" },
                new SdpSsrcAttribute { Ssrc = 6, Attribute = "cname", Value = "x" }
            },
            SsrcGroups = new[] { new SdpSsrcGroup { Semantics = "FID", Ssrcs = new uint[] { 5, 6 } } }
        };

        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(options, "UDP/TLS/RTP/SAVPF");
        Assert.Equal([5u, 6u], Assert.Single(offer.SsrcGroups.ToArray()).Ssrcs.ToArray());

        Assert.True(Answer(ParseMedia(AudioWithFid), options, out SdpMediaSection answer));
        Assert.Equal([5u, 6u], Assert.Single(answer.SsrcGroups.ToArray()).Ssrcs.ToArray());
    }

    // ---- RTX vectors (audio)

    [Fact]
    public void Rfc4588Section8_1_RtxIsOfferedAndAnswered_ForTheAnsweredPrimary_AndRtxTimeIsEchoed()
    {
        SdpMediaSection offer = ParseMedia(AudioWithFid);
        SdpMediaOfferOptions local = Local(
            Audio(100, "opus", 48000, 2, null, new SdpRtcpFeedback { Type = "nack" }),
            Audio(101, "rtx", 48000, 2, "apt=100"));

        Assert.True(Answer(offer, local, out SdpMediaSection answer));

        // The answer uses the offer's payload types; the RTX format keeps the offer's fmtp, rtx-time included (RFC 4588 section 8.1).
        Assert.Equal([111, 112], answer.PayloadTypes.ToArray());
        Assert.Equal("apt=111;rtx-time=3000", FmtpOf(answer, 112));
        Assert.Equal("rtx", answer.RtpMaps.Span[1].EncodingName);
        Assert.Equal(48000, answer.RtpMaps.Span[1].ClockRate);
    }

    [Fact]
    public void Rfc4588Section8_1_RtxIsNotAnswered_WhenTheOfferHasNone_EvenIfTheLocalSideHasIt()
    {
        const string NoRtx = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=audio 9 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=rtpmap:111 opus/48000/2
""";

        Assert.True(Answer(ParseMedia(NoRtx), Local(Audio(100, "opus", 48000, 2), Audio(101, "rtx", 48000, 2, "apt=100")), out SdpMediaSection answer));

        Assert.Equal([111], answer.PayloadTypes.ToArray());
    }

    [Fact]
    public void Rfc9429Section5_10_AnAudioRtxWhoseAptNamesAnAbsentPayloadType_IsAnErrorAndGetsNoAnswer()
    {
        SdpMediaSection offer = ParseMedia(AudioWithFid.Replace("apt=111", "apt=99", StringComparison.Ordinal));

        Assert.False(SdpMediaNegotiator.TryValidateRemote(offer, AudioRtx, out SdpNegotiationError error));
        Assert.Equal(SdpNegotiationErrorKind.MissingPrimaryFormat, error.Kind);
        Assert.Equal((byte)112, error.PayloadType);
        Assert.False(Answer(offer, Local(Audio(100, "opus", 48000, 2), Audio(101, "rtx", 48000, 2, "apt=100")), out _));
    }

    [Fact]
    public void Rfc4588Section8_1_AnAudioRtxWithNoAptParameter_IsAnError()
    {
        SdpMediaSection offer = ParseMedia(AudioWithFid.Replace("a=fmtp:112 apt=111;rtx-time=3000\n", string.Empty, StringComparison.Ordinal));

        Assert.False(SdpMediaNegotiator.TryValidateRemote(offer, AudioRtx, out SdpNegotiationError error));
        Assert.Equal(SdpNegotiationErrorKind.MissingPrimaryFormat, error.Kind);
        Assert.Contains("apt", error.Message, StringComparison.Ordinal);

        // An fmtp with only rtx-time has no apt either.
        SdpMediaSection onlyTime = ParseMedia(AudioWithFid.Replace("apt=111;rtx-time=3000", "rtx-time=3000", StringComparison.Ordinal));
        Assert.False(SdpMediaNegotiator.TryValidateRemote(onlyTime, AudioRtx, out _));
    }

    [Fact]
    public void Rfc9429Section5_10_AnRtxForAPrimaryNotChosen_IsDropped_NotAnError()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 112 113
c=IN IP4 0.0.0.0
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:112 rtx/48000/2
a=fmtp:112 apt=111
a=rtpmap:113 rtx/8000
a=fmtp:113 apt=0
""";
        SdpMediaSection offer = ParseMedia(Offer);

        Assert.True(SdpMediaNegotiator.TryValidateRemote(offer, AudioRtx, out _));

        // The local side takes PCMU and its RTX only: the RTX of Opus (112) is ignored.
        Assert.True(Answer(offer, Local(Audio(0, "PCMU", 8000, null), Audio(100, "rtx", 8000, null, "apt=0")), out SdpMediaSection answer));
        Assert.Equal([0, 113], answer.PayloadTypes.ToArray());
    }

    [Fact]
    public void Rfc4588Section8_1_AnRtxWhoseClockRateIsNotItsPrimarys_IsNotPaired()
    {
        // "The timestamp clockrate used by the retransmission payload type MUST be the same as the one used by the associated original payload type."
        SdpMediaSection offer = ParseMedia(AudioWithFid.Replace("rtx/48000/2", "rtx/16000", StringComparison.Ordinal));

        Assert.True(Answer(offer, Local(Audio(100, "opus", 48000, 2), Audio(101, "rtx", 16000, null, "apt=100")), out SdpMediaSection answer));

        Assert.Equal([111], answer.PayloadTypes.ToArray());
    }
}
