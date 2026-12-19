#nullable enable

using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Audio.Rtp.Tests.Pipeline;

public sealed class RtpAudioMediaMapTests
{
    [Fact]
    public void TryCreate_FirstGenerationStartsAtVersionOne()
    {
        var state = CreateState();

        RtpAudioMediaMap map = CreateMap(AnswerRemoteOffer(state, RemoteOffer()), previous: null);

        Assert.Equal("0", map.Mid);
        Assert.Equal(1UL, map.Version);
        Assert.Equal(1UL, map.MediaGeneration);
        Assert.Equal(1UL, map.ReceiveFormats.Version);
        Assert.True(map.ReceiveFormats.TryGetFormat(111, out _));
        Assert.True(map.ReceiveFormats.TryGetFormat(0, out _));
        Assert.Equal(SdpMediaDirection.SendRecv, map.LocalDirection);
    }

    [Fact]
    public void TryCreate_IceRestartWithSameMediaKeepsVersionAndFormatMapInstance()
    {
        var state = CreateState();
        RtpAudioMediaMap first = CreateMap(AnswerRemoteOffer(state, RemoteOffer()), previous: null);

        WebRtcMediaGeneration restart = AnswerRemoteOffer(state, RemoteOffer(usernameFragment: "restartedUfrag"));
        RtpAudioMediaMap second = CreateMap(restart, first);

        Assert.True(restart.IceRestart);
        Assert.Equal(2UL, second.MediaGeneration);
        Assert.Equal(first.Version, second.Version);
        Assert.Same(first.ReceiveFormats, second.ReceiveFormats);
    }

    [Fact]
    public void TryCreate_CodecChangeIncrementsVersion()
    {
        var state = CreateState();
        RtpAudioMediaMap first = CreateMap(AnswerRemoteOffer(state, RemoteOffer()), previous: null);

        RtpAudioMediaMap second = CreateMap(AnswerRemoteOffer(state, RemoteOffer(payloads: "111")), first);

        Assert.Equal(2UL, second.Version);
        Assert.Equal(2UL, second.ReceiveFormats.Version);
        Assert.NotSame(first.ReceiveFormats, second.ReceiveFormats);
        Assert.False(second.ReceiveFormats.TryGetFormat(0, out _));
    }

    [Fact]
    public void TryCreate_DirectionChangeIncrementsVersion()
    {
        var state = CreateState();
        RtpAudioMediaMap first = CreateMap(AnswerRemoteOffer(state, RemoteOffer()), previous: null);

        RtpAudioMediaMap second = CreateMap(AnswerRemoteOffer(state, RemoteOffer(direction: "sendonly")), first);

        Assert.Equal(2UL, second.Version);
        Assert.Equal(SdpMediaDirection.RecvOnly, second.LocalDirection);
        Assert.True(second.CanReceive);
        Assert.False(second.CanSend);
    }

    [Fact]
    public void TryCreate_ExtMapChangeKeepsTheVersion()
    {
        var state = CreateState();
        RtpAudioMediaMap first = CreateMap(AnswerRemoteOffer(state, RemoteOffer(extMapId: 1)), previous: null);

        RtpAudioMediaMap second = CreateMap(AnswerRemoteOffer(state, RemoteOffer(extMapId: 4)), first);

        // Header extensions are the transport's state (RtpTransportParameters.HeaderExtensions), not the map's.
        Assert.Equal(1UL, second.Version);
        Assert.Same(first.ReceiveFormats, second.ReceiveFormats);
    }

    [Fact]
    public void TryCreate_OffererRoleReversesAnswerDirection()
    {
        var state = CreateState();
        WebRtcSessionDescription offer = LocalOffer();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(offer, out string negotiationId));
        var answer = new WebRtcSessionDescription
        {
            Type = WebRtcSessionDescriptionType.Answer,
            Sdp = AudioSdp("remoteUfrag", "111 0", "recvonly", extMapId: null, setup: "active")
        };
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(answer, negotiationId, out WebRtcMediaGeneration? generation));

        RtpAudioMediaMap map = CreateMap(generation!, previous: null);

        Assert.Equal(SdpMediaDirection.SendOnly, map.LocalDirection);
    }

    [Fact]
    public void TryCreate_ReturnsAudioMediaNotFoundWhenSectionIsNotAudio()
    {
        var state = CreateState();
        WebRtcSessionDescription offer = LocalOffer();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(offer, out string negotiationId));
        const string RejectingAnswer = """
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
m=audio 0 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=mid:0
a=inactive

""";

        // A rejected-only answer carries no ICE credentials, so the session refuses it before a map is needed.
        Assert.Equal(
            WebRtcSessionStatus.InvalidDescription,
            state.ApplyRemoteAnswer(
                new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = RejectingAnswer.ReplaceLineEndings("\r\n") },
                negotiationId,
                out _));

        // A section that is not audio has no audio map.
        WebRtcMediaGeneration generation = AnswerRemoteOffer(CreateState(), RemoteOffer());
        WebRtcMediaDescription audio = SelectAudio(generation);
        SdpMediaSection video = audio.SdpMedia with { Kind = SdpMediaKind.Video };
        Assert.Equal(
            RtpAudioMediaMapStatus.AudioMediaNotFound,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(video), RtpAudioMediaMapSide.FromSdp(audio.SdpMedia), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, audio.Mid, generation.Generation, previous: null, out RtpAudioMediaMap? map));
        Assert.Null(map);
    }

    private static RtpAudioMediaMap CreateMap(WebRtcMediaGeneration generation, RtpAudioMediaMap? previous)
    {
        WebRtcMediaDescription audio = SelectAudio(generation);
        SdpMediaDirection localDirection = generation.LocalRole == WebRtcNegotiationRole.Answerer
            ? audio.SdpMedia.Direction
            : Reverse(audio.SdpMedia.Direction);
        bool answerer = generation.LocalRole == WebRtcNegotiationRole.Answerer;
        SdpMediaSection offered = SelectOffered(generation, audio.Mid);
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(answerer ? audio.SdpMedia : offered),
                RtpAudioMediaMapSide.FromSdp(answerer ? offered : audio.SdpMedia),
                answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                localDirection,
                audio.Mid,
                generation.Generation,
                previous,
                out RtpAudioMediaMap? map));
        return map!;
    }

    private static SdpMediaSection SelectOffered(WebRtcMediaGeneration generation, string? mid)
    {
        foreach (WebRtcMediaDescription media in generation.Offer.MediaDescriptions.Span)
        {
            if (media.SdpMedia.Kind == SdpMediaKind.Audio && string.Equals(media.Mid, mid, StringComparison.Ordinal))
            {
                return media.SdpMedia;
            }
        }

        Assert.Fail("The offer has no audio section with the answer's mid.");
        return default;
    }

    private static WebRtcMediaDescription SelectAudio(WebRtcMediaGeneration generation)
    {
        foreach (WebRtcMediaDescription media in generation.Answer.MediaDescriptions.Span)
        {
            if (media.SdpMedia.Kind == SdpMediaKind.Audio && !media.IsRejected)
            {
                return media;
            }
        }

        Assert.Fail("The answer has no accepted audio section.");
        return default;
    }

    private static SdpMediaDirection Reverse(SdpMediaDirection direction) => direction switch
    {
        SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
        SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
        _ => direction
    };

    private static WebRtcMediaGeneration AnswerRemoteOffer(WebRtcSessionState state, WebRtcSessionDescription remoteOffer)
    {
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(remoteOffer, null, out WebRtcParsedSessionDescription _));
        WebRtcSessionDescription answer = LocalAnswerTo(remoteOffer);
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation));
        return generation!;
    }

    private static WebRtcSessionState CreateState()
    {
        return new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = new SdpParser() });
    }

    private static WebRtcSessionDescription RemoteOffer(
        string usernameFragment = "remoteUfrag",
        string payloads = "111 0",
        string direction = "sendrecv",
        int? extMapId = null)
    {
        return new WebRtcSessionDescription
        {
            Type = WebRtcSessionDescriptionType.Offer,
            Sdp = AudioSdp(usernameFragment, payloads, direction, extMapId, setup: "actpass")
        };
    }

    private static string AudioSdp(string usernameFragment, string payloads, string direction, int? extMapId, string setup)
    {
        string extMap = extMapId is null
            ? string.Empty
            : $"a=extmap:{extMapId} urn:ietf:params:rtp-hdrext:ssrc-audio-level\n";
        string pcmu = payloads.Contains(" 0", StringComparison.Ordinal) ? "a=rtpmap:0 PCMU/8000\n" : string.Empty;
        string sdp = $"""
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:{usernameFragment}
a=ice-pwd:remotePassword
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF {payloads}
c=IN IP4 0.0.0.0
a=mid:0
a={direction}
a=rtcp-mux
a=rtpmap:111 opus/48000/2

""" + pcmu + extMap + $"a=setup:{setup}\n";
        return sdp.ReplaceLineEndings("\r\n");
    }

    /// <summary>The offer a local peer that supports Opus, PCMU and the audio-level extension writes.</summary>
    private static WebRtcSessionDescription LocalOffer()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:localUfrag
a=ice-pwd:localPassword
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=extmap:9 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=setup:actpass

""";
        return new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = Sdp.ReplaceLineEndings("\r\n") };
    }

    /// <summary>
    /// The answer a local peer that supports Opus, PCMU and the audio-level extension writes to <paramref name="remoteOffer"/>:
    /// the offered payloads it supports, the offered extension id, the opposite direction, and its own ICE credentials and
    /// DTLS role.
    /// </summary>
    private static WebRtcSessionDescription LocalAnswerTo(WebRtcSessionDescription remoteOffer)
    {
        string direction = remoteOffer.Sdp.Contains("a=sendonly", StringComparison.Ordinal) ? "recvonly" : "sendrecv";
        string sdp = remoteOffer.Sdp
            .Replace("a=ice-ufrag:remoteUfrag", "a=ice-ufrag:localUfrag", StringComparison.Ordinal)
            .Replace("a=ice-ufrag:restartedUfrag", "a=ice-ufrag:localRestartUfrag", StringComparison.Ordinal)
            .Replace("a=ice-pwd:remotePassword", "a=ice-pwd:localPassword", StringComparison.Ordinal)
            .Replace("a=setup:actpass", "a=setup:active", StringComparison.Ordinal)
            .Replace("a=sendrecv", "a=" + direction, StringComparison.Ordinal)
            .Replace("a=sendonly", "a=" + direction, StringComparison.Ordinal);
        return new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = sdp };
    }
}
