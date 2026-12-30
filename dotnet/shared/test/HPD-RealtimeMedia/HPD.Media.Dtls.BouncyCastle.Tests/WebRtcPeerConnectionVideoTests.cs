#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.Video.Codecs;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>Video negotiation of the peer connection (design V-S5 section 3).</summary>
public sealed partial class WebRtcPeerConnectionTests
{
    private static readonly RtpRtcpFeedback[] VideoFeedback =
        [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest, RtpRtcpFeedback.TransportCc];

    private static RtpCodecCapability Vp8 => VideoCapability("video/VP8", null);

    private static RtpCodecCapability VideoCapability(string mimeType, string? fmtp, bool encode = true, bool decode = true) => new()
    {
        Kind = RtpMediaKind.Video,
        MimeType = mimeType,
        ClockRate = 90000,
        SdpFmtpLine = fmtp,
        CanEncode = encode,
        CanDecode = decode,
        RtcpFeedback = VideoFeedback
    };

    private static RtpCodecCapability H264(string profileLevelId, int mode, bool encode = true) => VideoCapability(
        "video/H264", $"level-asymmetry-allowed=1;packetization-mode={mode};profile-level-id={profileLevelId}", encode);

    // Five profiles in two packetization modes; HPD only decodes Constrained High and High.
    private static RtpCodecCapability[] TenH264(bool encodeHigh = false) =>
    [
        .. new[] { ("42001f", true), ("42e01f", true), ("4d001f", true), ("640c1f", encodeHigh), ("64001f", encodeHigh) }
            .SelectMany(profile => new[] { H264(profile.Item1, 1, profile.Item2), H264(profile.Item1, 0, profile.Item2) })
    ];

    private static WebRtcPeerConnectionOptions VideoOptions(params RtpCodecCapability[] video) => Options() with
    {
        FormatRules = AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default),
        Codecs = new RtpCodecCapabilities { Audio = OpusAndPcmu, Video = video }
    };

    private static WebRtcTransceiver AddVideo(WebRtcPeerConnection connection, SdpMediaDirection direction = SdpMediaDirection.SendRecv) =>
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Video, Direction = direction });

    private static async Task<(WebRtcRemoteOfferResult Remote, string Answer)> AnswerAsync(WebRtcPeerConnection connection, string offer, SdpMediaDirection direction = SdpMediaDirection.SendRecv)
    {
        await connection.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcRemoteOfferResult remote = await connection.SetRemoteOfferAsync(offer);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        foreach (WebRtcTransceiver added in remote.Added.Where(t => !t.IsStopping))
        {
            added.Direction = direction;
        }

        return (remote, (await connection.CreateAnswerAsync()).Sdp);
    }

    private static string ChromiumOffer() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", "chromium-158-offer.sdp"));

    // A description's lines without what differs from run to run.
    private static string[] Stable(string sdp) =>
    [
        .. sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("a=candidate:", StringComparison.Ordinal) && line != "a=end-of-candidates")
            .Select(line => Regex.Replace(line, @"^(o=- ).*", "$1*"))
            .Select(line => Regex.Replace(line, @"^(a=(ice-ufrag|ice-pwd):).*", "$1*"))
            .Select(line => Regex.Replace(line, @"^(a=fingerprint:sha-256 ).*", "$1*"))
            .Select(line => Regex.Replace(line, @"^a=ssrc:\d+ cname:.*", "a=ssrc:* cname:*"))
            .Select(line => Regex.Replace(line, @"^a=ssrc:\d+ msid:", "a=ssrc:* msid:"))
            .Select(line => Regex.Replace(line, @"^a=ssrc-group:FID \d+ \d+$", "a=ssrc-group:FID * *"))
    ];

    private static string[] Sections(string sdp) => [.. Regex.Split(sdp, @"(?m)^(?=m=)").Skip(1)];

    private static int[] Numbers(string section) =>
        [.. section.Split("\r\n")[0].Split(' ').Skip(3).Select(int.Parse)];

    private static string[] SessionAnswer(string bundle) =>
    [
        "v=0", "o=- *", "s=-", "t=0 0", "a=group:BUNDLE " + bundle,
        "a=fingerprint:sha-256 *", "a=ice-ufrag:*", "a=ice-pwd:*", "a=ice-options:trickle", "a=extmap-allow-mixed"
    ];

    private static readonly string[] ChromiumAudioAnswer =
    [
        "m=audio 9 UDP/TLS/RTP/SAVPF 111 0",
        "c=IN IP4 0.0.0.0",
        "a=mid:0",
        "a=sendrecv",
        "a=rtpmap:111 opus/48000/2",
        "a=rtpmap:0 PCMU/8000",
        "a=fmtp:111 minptime=10;useinbandfec=1",
        "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
        "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid",
        "a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01",
        "a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time",
        "a=setup:active",
        "a=rtcp-mux",
        "a=rtcp-rsize",
        "a=ssrc:* cname:*"
    ];

    public static TheoryData<string> ChromiumAnswers => new() { "vp8", "vp8+h264", "none" };

    [Theory]
    [MemberData(nameof(ChromiumAnswers))]
    public async Task ChromiumOffer_IsAnsweredLineByLine(string video)
    {
        RtpCodecCapability[] codecs = video switch
        {
            "vp8" => [Vp8],
            "vp8+h264" => [Vp8, .. TenH264()],
            _ => []
        };
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(codecs));
        (_, string answer) = await AnswerAsync(answerer, ChromiumOffer());
        foreach (string line in Stable(answer))
        {
            output.WriteLine(line);
        }

        string[] expected = video switch
        {
            "none" => [.. SessionAnswer("0"), .. ChromiumAudioAnswer, "m=video 0 UDP/TLS/RTP/SAVPF 96 97 102 103 104 107 108 109 114 115 116 117 39 40 45 46 98 99 100 101 118 119 120", "c=IN IP4 0.0.0.0", "a=mid:1", "a=inactive"],
            "vp8" => [.. SessionAnswer("0 1"), .. ChromiumAudioAnswer, .. ChromiumVideoAnswer([(96, 97, "VP8/90000", null)])],
            _ => [.. SessionAnswer("0 1"), .. ChromiumAudioAnswer, .. ChromiumVideoAnswer(
                [
                    (96, 97, "VP8/90000", null),
                    (102, 103, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42001f"),
                    (104, 107, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42001f"),
                    (108, 109, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"),
                    (114, 115, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f"),
                    (116, 117, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=4d001f"),
                    (39, 40, "H264/90000", "level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=4d001f")
                ])]
        };
        Assert.Equal(expected, Stable(answer));
    }

    private static string[] ChromiumVideoAnswer((int Payload, int Rtx, string Map, string? Fmtp)[] formats) =>
    [
        "m=video 9 UDP/TLS/RTP/SAVPF " + string.Join(' ', formats.Select(f => $"{f.Payload} {f.Rtx}")),
        "c=IN IP4 0.0.0.0",
        "a=mid:1",
        "a=sendrecv",
        .. formats.SelectMany(f => new[] { $"a=rtpmap:{f.Payload} {f.Map}", $"a=rtpmap:{f.Rtx} rtx/90000" }),
        .. formats.SelectMany(f => f.Fmtp is null ? new[] { $"a=fmtp:{f.Rtx} apt={f.Payload}" } : [$"a=fmtp:{f.Payload} {f.Fmtp}", $"a=fmtp:{f.Rtx} apt={f.Payload}"]),
        .. formats.SelectMany(f => new[] { $"a=rtcp-fb:{f.Payload} nack", $"a=rtcp-fb:{f.Payload} nack pli", $"a=rtcp-fb:{f.Payload} ccm fir", $"a=rtcp-fb:{f.Payload} transport-cc" }),
        "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid",
        "a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01",
        "a=extmap:5 http://www.webrtc.org/experiments/rtp-hdrext/playout-delay",
        "a=extmap:13 urn:3gpp:video-orientation",
        "a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time",
        "a=setup:active",
        "a=rtcp-mux",
        "a=rtcp-rsize",
        "a=ssrc-group:FID * *",
        "a=ssrc:* cname:*",
        "a=ssrc:* cname:*"
    ];

    [Fact]
    public async Task Offer_ListsTenH264FormatsWithRtxAndFid_AndTheAnswerKeepsTheNumbers()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(TenH264(encodeHigh: true)));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(TenH264(encodeHigh: true)));
        Add(offerer);
        WebRtcTransceiver local = AddVideo(offerer);
        (WebRtcLocalOffer offer, _, WebRtcSessionDescription answer) = await NegotiateAsync(offerer, answerer);

        string video = Sections(offer.Description.Sdp)[1];
        int[] numbers = Numbers(video);
        Assert.Equal(20, numbers.Length);
        Assert.Equal(20, numbers.Distinct().Count());
        Assert.All(numbers, n => Assert.True(n is (>= 96 and <= 127) or (>= 35 and <= 63)));
        for (int i = 0; i < numbers.Length; i += 2)
        {
            Assert.Contains($"a=rtpmap:{numbers[i]} H264/90000", video, StringComparison.Ordinal);
            Assert.Contains($"a=rtpmap:{numbers[i + 1]} rtx/90000", video, StringComparison.Ordinal);
            Assert.Contains($"a=fmtp:{numbers[i + 1]} apt={numbers[i]}\r\n", video, StringComparison.Ordinal);
            Assert.Equal(numbers[i] + 1, numbers[i + 1]);
        }

        Assert.NotEqual(0u, local.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        Assert.Contains($"a=ssrc-group:FID {local.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()} {local.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()}", video, StringComparison.Ordinal);
        Assert.Contains($"a=ssrc:{local.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()} cname:", video, StringComparison.Ordinal);
        Assert.DoesNotContain("goog-remb", video, StringComparison.Ordinal);
        Assert.Contains("a=extmap:5 http://www.webrtc.org/experiments/rtp-hdrext/playout-delay", video, StringComparison.Ordinal);
        Assert.Contains("a=extmap:13 urn:3gpp:video-orientation", video, StringComparison.Ordinal);

        // Audio RTX stays answer-only.
        string audio = Sections(offer.Description.Sdp)[0];
        Assert.DoesNotContain("rtx", audio, StringComparison.Ordinal);
        Assert.DoesNotContain("playout-delay", audio, StringComparison.Ordinal);

        Assert.Equal(numbers, Numbers(Sections(answer.Sdp)[1]));
        Assert.Equal(numbers[0], local.Negotiation!.Codec!.PayloadType);
        Assert.Equal((byte)numbers[1], local.Negotiation.SendRtx!.Value.PayloadType);
        Assert.Contains($"a=ssrc:{local.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault()} cname:", video, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SdpMediaDirection.SendRecv, 6)]
    [InlineData(SdpMediaDirection.SendOnly, 6)]
    [InlineData(SdpMediaDirection.RecvOnly, 10)]
    [InlineData(SdpMediaDirection.Inactive, 10)]
    public async Task Offer_ListsTheCodecsOfItsDirection(SdpMediaDirection direction, int codecs)
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(TenH264()));
        AddVideo(offerer, direction);
        string offer = (await offerer.CreateOfferAsync()).Description.Sdp;
        Assert.Equal(codecs, Regex.Matches(offer, "H264/90000").Count);
    }

    private const string SendTimeLine = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";

    private static RtpCodecCapability Vp8WithRemb => Vp8 with { RtcpFeedback = [.. VideoFeedback, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate] };

    // The estimate behind REMB reads the send time of what arrives, so only a section that receives asks for it. goog-remb is on every video
    // section, whatever its direction: sections of one bundle that share a payload type list the same feedback (RFC 9143 section 9.1.1).
    [Theory]
    [InlineData(SdpMediaDirection.SendRecv, true)]
    [InlineData(SdpMediaDirection.RecvOnly, true)]
    [InlineData(SdpMediaDirection.SendOnly, false)]
    [InlineData(SdpMediaDirection.Inactive, false)]
    public async Task Offer_ListsRembForVideo_AndAsksForTheSendTime_OnlyWhereItReceives(SdpMediaDirection direction, bool asks)
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        Add(offerer);
        AddVideo(offerer, direction);
        string[] sections = Sections((await offerer.CreateOfferAsync()).Description.Sdp);

        Assert.Contains("goog-remb", sections[1], StringComparison.Ordinal);
        Assert.Equal(asks, sections[1].Contains(SendTimeLine, StringComparison.Ordinal));
        Assert.DoesNotContain("goog-remb", sections[0], StringComparison.Ordinal);
        Assert.DoesNotContain(SendTimeLine, sections[0], StringComparison.Ordinal);
    }

    // As when a call receives a camera and publishes one: the peer takes the offer, and the answer, with both sections in one bundle.
    [Fact]
    public async Task AVideoThatIsReceived_AndOneThatIsSent_ShareTheirPayloadTypes()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        AddVideo(offerer, SdpMediaDirection.RecvOnly);
        AddVideo(offerer, SdpMediaDirection.SendOnly);

        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        string[] feedback = [.. Sections((await offerer.CreateOfferAsync()).Description.Sdp)
            .Select(s => string.Join('\n', Regex.Matches(s, @"(?m)^a=rtcp-fb:[^\r]*").Select(m => m.Value)))];
        Assert.Contains("a=rtcp-fb:96 goog-remb", feedback[0], StringComparison.Ordinal);
        Assert.Equal(feedback[0], feedback[1]);
        Assert.True(await offerer.RollbackLocalOfferAsync());

        await NegotiateAsync(offerer, answerer);

        Assert.All(offerer.Transceivers, static video => Assert.NotNull(video.Negotiation));
        Assert.Equal(2, answerer.Transceivers.Count);
        Assert.All(answerer.Transceivers, static video => Assert.NotNull(video.Negotiation));
    }

    /// <summary>A server that receives one video and sends another lists transport-cc only where it receives.</summary>
    [Fact]
    public async Task AnAnswerWithFeedbackOnOneSectionOnly_IsTaken()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        AddVideo(offerer, SdpMediaDirection.SendOnly);
        AddVideo(offerer, SdpMediaDirection.RecvOnly);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        int second = answer.LastIndexOf("m=video", StringComparison.Ordinal);
        string uneven = answer[..second] + answer[second..].Replace("a=rtcp-fb:96 transport-cc\r\n", "", StringComparison.Ordinal);
        Assert.Single(Regex.Matches(uneven, "a=rtcp-fb:96 transport-cc"));

        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(uneven, offer.OfferId));
        Assert.All(offerer.Transceivers, static video => Assert.NotNull(video.Negotiation));
    }

    [Theory]
    [InlineData("sendrecv")]
    [InlineData("sendonly")]
    [InlineData("recvonly")]
    public async Task Answer_AgreesRembAndTheSendTime_WhateverTheDirection(string offered)
    {
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        string offer = PeerOffer(
            offered,
            "a=rtpmap:96 VP8/90000",
            "a=rtcp-fb:96 nack",
            "a=rtcp-fb:96 goog-remb",
            "a=extmap:2 " + SendTimeLine);

        (_, string answer) = await AnswerAsync(answerer, offer);

        Assert.Contains("a=rtcp-fb:96 goog-remb", answer, StringComparison.Ordinal);
        Assert.Contains("a=extmap:2 " + SendTimeLine, answer, StringComparison.Ordinal);
    }

    // Both sides list goog-remb on a section that sends and receives: each agrees it for what it receives, and neither sends with it, so
    // a peer's REMB does not bound what it sends.
    [Fact]
    public async Task AVideoSectionThatSendsAndReceives_AgreesRemb_AndItsSentCodecDoesNotTakeIt()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8WithRemb));
        AddVideo(offerer);

        await NegotiateAsync(offerer, answerer);

        foreach (WebRtcPeerConnection side in new[] { offerer, answerer })
        {
            WebRtcTransceiver video = Assert.Single(side.Transceivers);
            Assert.Contains(RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate, video.Negotiation!.ReceiveCodecs[0].RtcpFeedback);
            Assert.DoesNotContain(RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate, video.Negotiation.Codec!.RtcpFeedback);
            Assert.Contains(RtpRtcpFeedback.TransportCc, video.Negotiation.Codec.RtcpFeedback);
        }
    }

    private static string PeerOffer(string direction, params string[] video) => PeerSections(
        "0",
        [["m=video 9 UDP/TLS/RTP/SAVPF " + string.Join(' ', video.Where(l => l.StartsWith("a=rtpmap:", StringComparison.Ordinal)).Select(l => l[9..l.IndexOf(' ')])), "a=mid:0", "a=" + direction, .. video]]);

    private static string PeerSections(string bundle, string[][] sections) => string.Join("\r\n",
    [
        "v=0", "o=- 1 2 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE " + bundle,
        "a=ice-ufrag:abcd", "a=ice-pwd:abcdefghijklmnopqrstuvwx", "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("3C", 32)),
        .. sections.SelectMany(section => new[] { section[0], "c=IN IP4 0.0.0.0", "a=setup:actpass", "a=rtcp-mux" }.Concat(section.Skip(1))),
        string.Empty
    ]);

    private static string[] HighFormat =>
    [
        "a=rtpmap:100 H264/90000", "a=fmtp:100 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=64001f",
        "a=rtcp-fb:100 nack"
    ];

    private static string[] BaselineFormat =>
    [
        "a=rtpmap:102 H264/90000", "a=fmtp:102 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
        "a=rtcp-fb:102 nack"
    ];

    [Theory]
    [InlineData("sendonly", false, "recvonly")]
    [InlineData("sendrecv", false, "recvonly")]
    [InlineData("sendrecv", true, "sendrecv")]
    public async Task H264High_IsReceivedButNeverSent(string offered, bool withBaseline, string answered)
    {
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(TenH264()));
        (WebRtcRemoteOfferResult remote, string answer) = await AnswerAsync(answerer, PeerOffer(offered, withBaseline ? [.. HighFormat, .. BaselineFormat] : HighFormat));
        WebRtcTransceiver video = Assert.Single(remote.Added);
        Assert.True(video.CanAccept);
        Assert.Contains("a=" + answered + "\r\n", answer, StringComparison.Ordinal);
        Assert.Contains("m=video 9 ", answer, StringComparison.Ordinal);
        Assert.Equal(WebRtcRejectionReason.None, video.RejectionReason);
        if (withBaseline)
        {
            Assert.Equal(102, video.Negotiation!.Codec!.PayloadType);
            Assert.DoesNotContain("a=rtpmap:100", answer, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(video.Negotiation!.Codec);
            Assert.Equal(100, Assert.Single(video.Negotiation.ReceiveCodecs).PayloadType);
        }
    }

    [Fact]
    public async Task H264High_IsNotSentWhenAReceiveOnlyOfferGetsItBack()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(H264("64001f", 1, encode: false), Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(H264("64001f", 1), Vp8));
        WebRtcTransceiver local = AddVideo(offerer, SdpMediaDirection.RecvOnly);
        await NegotiateAsync(offerer, answerer);
        Assert.Equal("video/VP8", local.Negotiation!.Codec!.MimeType);
    }

    [Fact]
    public async Task ASectionWithNoCodecInCommon_IsRefusedAfterTheAnswer()
    {
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        string[] audio = ["m=audio 9 UDP/TLS/RTP/SAVPF 0", "a=mid:0", "a=sendrecv"];
        string[] video = ["m=video 9 UDP/TLS/RTP/SAVPF 100", "a=mid:1", "a=sendrecv", .. HighFormat];
        (WebRtcRemoteOfferResult remote, string answer) = await AnswerAsync(answerer, PeerSections("0 1", [audio, video]));
        Assert.Equal([RtpMediaKind.Audio, RtpMediaKind.Video], remote.Added.Select(t => t.Kind));
        WebRtcTransceiver refused = remote.Added[1];
        Assert.False(refused.CanAccept);
        Assert.True(refused.IsStopped);
        Assert.Equal(WebRtcRejectionReason.NoCommonCodec, refused.RejectionReason);
        Assert.Contains("m=video 0 ", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APeersNumbers_AreKeptAndNeverGivenAnotherMeaning()
    {
        // Firefox numbers VP8 120; it also uses numbers HPD would pick itself (96, 97, 98) for formats HPD does not take.
        string[] audio =
        [
            "m=audio 9 UDP/TLS/RTP/SAVPF 109 0 101", "a=mid:0", "a=sendrecv",
            "a=rtpmap:109 opus/48000/2", "a=rtpmap:0 PCMU/8000", "a=rtpmap:101 telephone-event/8000"
        ];
        string[] video =
        [
            "m=video 9 UDP/TLS/RTP/SAVPF 120 124 96 97 98", "a=mid:1", "a=sendrecv",
            "a=rtpmap:120 VP8/90000", "a=rtpmap:124 rtx/90000", "a=rtpmap:96 VP9/90000", "a=rtpmap:97 rtx/90000", "a=rtpmap:98 AV1/90000",
            "a=fmtp:124 apt=120", "a=fmtp:97 apt=96", "a=rtcp-fb:120 nack"
        ];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions([Vp8, .. TenH264()]));
        (_, string answer) = await AnswerAsync(connection, PeerSections("0 1", [audio, video]));
        Assert.Equal([120, 124], Numbers(Sections(answer)[1]));
        await connection.SetRemoteOfferAsync(PeerSections("0 1", [audio, video]));
        await connection.CreateAnswerAsync();

        string offer = (await connection.CreateOfferAsync()).Description.Sdp;
        string[] sections = Sections(offer);
        Assert.StartsWith("m=audio 9 UDP/TLS/RTP/SAVPF 109 0\r\n", sections[0], StringComparison.Ordinal);
        Assert.Equal([120, 124], Numbers(sections[1]).Take(2));
        Assert.Contains("a=rtpmap:120 VP8/90000", sections[1], StringComparison.Ordinal);
        int[] fresh = [.. Numbers(sections[1]).Skip(2)];
        Assert.NotEmpty(fresh);
        Assert.Empty(fresh.Intersect([109, 0, 101, 120, 124, 96, 97, 98]));
        Assert.Equal(fresh.Length, fresh.Distinct().Count());
    }

    [Fact]
    public async Task AnExtensionIdAbove14_StaysAndIsNotGivenToAnotherExtension()
    {
        string[] video =
        [
            "m=video 9 UDP/TLS/RTP/SAVPF 96", "a=mid:0", "a=sendrecv", "a=rtpmap:96 VP8/90000",
            "a=extmap:20 urn:3gpp:video-orientation", "a=extmap:5 urn:example:unknown"
        ];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await AnswerAsync(connection, PeerSections("0", [video]));
        string offer = (await connection.CreateOfferAsync()).Description.Sdp;
        Assert.Contains("a=extmap:20 urn:3gpp:video-orientation", offer, StringComparison.Ordinal);
        Assert.DoesNotContain("a=extmap:5 ", offer, StringComparison.Ordinal);
        Assert.Contains(" http://www.webrtc.org/experiments/rtp-hdrext/playout-delay", offer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOfferToAChromiumPeer_KeepsItsNumbers()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions([Vp8, .. TenH264()]));
        await AnswerAsync(connection, ChromiumOffer());
        string offer = (await connection.CreateOfferAsync()).Description.Sdp;
        int[] video = Numbers(Sections(offer)[1]);
        Assert.Equal([96, 97, 102, 103, 104, 107, 108, 109, 114, 115, 116, 117, 39, 40], video);
    }

    [Fact]
    public async Task WithoutVideoCodecs_NoVideoTransceiverCanBeAdded()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Options());
        Assert.Throws<NotSupportedException>(() => AddVideo(connection));
    }

    [Fact]
    public async Task ARejectedFirstSection_LeavesTheBundleToTheNextOne_AndKeepsItsPlace()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions());
        WebRtcTransceiver video = AddVideo(offerer);
        WebRtcTransceiver audio = Add(offerer);
        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        (_, string answer) = await AnswerAsync(answerer, offer.Description.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer, offer.OfferId));
        Assert.StartsWith("m=video 0 ", Sections(answer)[0], StringComparison.Ordinal);
        Assert.Contains("a=group:BUNDLE 1\r\n", answer, StringComparison.Ordinal);
        Assert.True(video.IsStopped);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        audio.Sender.Send(0, Pcmu(1, RtpAudioLevel.None));
        using RtpIncomingPacket packet = await ReceiveRtpAsync(answerer.Transceivers.Single(t => t.Mid == "1").Receiver);

        // The next offer from either side still has both m-lines, in order.
        string next = (await answerer.CreateOfferAsync()).Description.Sdp;
        Assert.Equal(2, Sections(next).Length);
        Assert.StartsWith("m=video 0 ", Sections(next)[0], StringComparison.Ordinal);
    }

    private static string[] Mids(string sdp) => [.. Regex.Matches(sdp, @"a=mid:(\S+)").Select(m => m.Groups[1].Value)];

    [Fact]
    public async Task AStoppedVideoSection_IsRecycledByAnAudioOne_WithANewMid()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver camera = AddVideo(offerer);
        Add(offerer);
        AddVideo(offerer);
        await NegotiateAsync(offerer, answerer);
        WebRtcTransceiver[] before = [.. answerer.Transceivers];

        camera.Stop();
        await NegotiateAsync(offerer, answerer);
        Assert.True(before[0].IsStopped);
        Assert.Equal(WebRtcRejectionReason.None, before[0].RejectionReason);

        WebRtcTransceiver added = Add(offerer);
        (WebRtcLocalOffer offer, WebRtcRemoteOfferResult remote, WebRtcSessionDescription answer) = await NegotiateAsync(offerer, answerer);
        Assert.Equal(["3", "1", "2"], Mids(offer.Description.Sdp));
        Assert.StartsWith("m=audio 9 ", Sections(offer.Description.Sdp)[0], StringComparison.Ordinal);
        Assert.Equal(["3", "1", "2"], Mids(answer.Sdp));
        WebRtcTransceiver recycled = Assert.Single(remote.Added);
        Assert.Equal(RtpMediaKind.Audio, recycled.Kind);
        Assert.Equal(["3", "1", "2"], answerer.Transceivers.Select(t => t.Mid));
        Assert.Equal("3", added.Mid);
    }

    [Fact]
    public async Task SectionsAnOfferStops_AreStoppedBeforeItsNewOnesAreAnswered()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver microphone = Add(offerer);
        WebRtcTransceiver camera = AddVideo(offerer);
        await NegotiateAsync(offerer, answerer);
        WebRtcTransceiver[] before = [.. answerer.Transceivers];

        microphone.Stop();
        camera.Stop();
        Add(offerer);
        AddVideo(offerer);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Equal(["0", "1", "2", "3"], Mids(offer.Description.Sdp));
        Assert.Equal(["0", "0"], Sections(offer.Description.Sdp).Take(2).Select(s => s.Split(' ')[1]));
        Assert.Contains("a=group:BUNDLE 2 3\r\n", offer.Description.Sdp, StringComparison.Ordinal);

        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.All(before, t => Assert.True(t.IsStopped));
        Assert.All(before, t => Assert.Equal(WebRtcRejectionReason.None, t.RejectionReason));
        Assert.Equal([RtpMediaKind.Audio, RtpMediaKind.Video], remote.Added.Select(t => t.Kind));
        Assert.Equal(["2", "3"], remote.Added.Select(t => t.Mid));
        Assert.All(remote.Added, t => Assert.True(t.CanAccept));
    }

    [Fact]
    public async Task ARejectedVideoSectionOutsideTheBundle_IsAnsweredRejected()
    {
        string[] audio = ["m=audio 9 UDP/TLS/RTP/SAVPF 0", "a=mid:0", "a=sendrecv"];
        string[] video = ["m=video 0 UDP/TLS/RTP/SAVPF 96", "a=mid:1", "a=inactive", "a=rtpmap:96 VP8/90000"];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        (WebRtcRemoteOfferResult remote, string answer) = await AnswerAsync(connection, PeerSections("0", [audio, video]));
        Assert.Equal(RtpMediaKind.Audio, Assert.Single(remote.Added).Kind);
        Assert.StartsWith("m=video 0 ", Sections(answer)[1], StringComparison.Ordinal);
        Assert.Contains("a=group:BUNDLE 0\r\n", answer, StringComparison.Ordinal);
        Assert.Equal(["0", "1"], Mids((await connection.CreateOfferAsync()).Description.Sdp));
    }

    [Fact]
    public async Task ASectionFirstOfferedRejected_ThenLiveWithTheSameMid_IsOneSection()
    {
        string[] audio = ["m=audio 9 UDP/TLS/RTP/SAVPF 0", "a=mid:0", "a=sendrecv"];
        string[] rejected = ["m=video 0 UDP/TLS/RTP/SAVPF 96", "a=mid:1", "a=inactive", "a=rtpmap:96 VP8/90000"];
        string[] live = ["m=video 9 UDP/TLS/RTP/SAVPF 96", "a=mid:1", "a=sendrecv", "a=rtpmap:96 VP8/90000"];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await AnswerAsync(connection, PeerSections("0", [audio, rejected]));
        (WebRtcRemoteOfferResult remote, string answer) = await AnswerAsync(connection, PeerSections("0 1", [audio, live]));
        Assert.Equal(RtpMediaKind.Video, Assert.Single(remote.Added).Kind);
        Assert.StartsWith("m=video 9 ", Sections(answer)[1], StringComparison.Ordinal);
        string next = (await connection.CreateOfferAsync()).Description.Sdp;
        Assert.Equal(["0", "1"], Mids(next));
        Assert.StartsWith("m=video 9 ", Sections(next)[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoppingANewTransceiver_KeepsTheRtxStreamAPendingOfferNamed()
    {
        // The first exchange leaves the sender without RTX: the peer has no NACK.
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8 with { RtcpFeedback = [] }));
        WebRtcTransceiver video = AddVideo(offerer);
        AddVideo(answerer);
        await NegotiateAsync(offerer, answerer);
        Assert.Equal(0u, video.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());

        string offer = (await offerer.CreateOfferAsync()).Description.Sdp;
        uint named = video.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();
        Assert.Contains($"a=ssrc-group:FID {video.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()} {named}\r\n", offer, StringComparison.Ordinal);
        AddVideo(offerer).Stop();
        Assert.Equal(named, video.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
    }

    [Fact]
    public async Task ASectionThatStopsSending_GoesOnNamingItsTrackAndSources_InAnswersAndOffers()
    {
        // RFC 9429 section 5.2.2, and what Chrome does. When a source leaves the description and comes back with the same SSRC, Chrome decodes it and
        // shows nothing.
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver offered = AddVideo(offerer);
        offered.SetStreams(["offerer"]);
        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        await answerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcTransceiver? answering = null;

        async Task<(string[] Offer, string[] Answer, string Direction)> ExchangeAsync(SdpMediaDirection theirs, SdpMediaDirection ours)
        {
            offered.Direction = theirs;
            if (answering is not null)
            {
                answering.Direction = ours;
            }

            WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
            WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
            Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
            if (answering is null)
            {
                answering = Assert.Single(remote.Added);
                answering.Direction = ours;
                answering.SetStreams(["answerer"]);
            }

            string answer = (await answerer.CreateAnswerAsync()).Sdp;
            Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer, offer.OfferId));
            return (Named(offer.Description.Sdp), Named(answer), Regex.Match(Sections(answer)[0], "a=(sendrecv|sendonly|recvonly|inactive)").Groups[1].Value);
        }

        static string[] Named(string sdp) => [.. Sections(sdp)[0].Split("\r\n").Where(static line => line.StartsWith("a=ssrc", StringComparison.Ordinal) || line.StartsWith("a=msid", StringComparison.Ordinal))];

        // A side that has not sent yet names nothing.
        (string[] theirs, string[] ours, string direction) = await ExchangeAsync(SdpMediaDirection.SendOnly, SdpMediaDirection.RecvOnly);
        Assert.Equal("recvonly", direction);
        Assert.Contains(theirs, static line => line.StartsWith("a=ssrc-group:FID", StringComparison.Ordinal));
        Assert.Empty(ours);

        (_, ours, direction) = await ExchangeAsync(SdpMediaDirection.SendRecv, SdpMediaDirection.SendRecv);
        Assert.Equal("sendrecv", direction);
        Assert.Contains(ours, static line => line.StartsWith("a=ssrc-group:FID", StringComparison.Ordinal));
        Assert.Contains(ours, static line => line.StartsWith("a=msid:answerer", StringComparison.Ordinal));

        foreach ((SdpMediaDirection from, SdpMediaDirection to, string agreed) in new[]
        {
            (SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv, "recvonly"),
            (SdpMediaDirection.RecvOnly, SdpMediaDirection.SendRecv, "sendonly"),
            (SdpMediaDirection.Inactive, SdpMediaDirection.SendRecv, "inactive"),
            (SdpMediaDirection.SendRecv, SdpMediaDirection.SendRecv, "sendrecv")
        })
        {
            (string[] offer, string[] answer, direction) = await ExchangeAsync(from, to);
            Assert.Equal(agreed, direction);
            Assert.Equal(theirs, offer);
            Assert.Equal(ours, answer);
        }
    }

    [Fact]
    public async Task TransceiversAddedInAnotherOrder_FollowTheOffersOrder()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        Add(offerer);
        AddVideo(offerer);
        AddVideo(answerer);
        Add(answerer);
        await NegotiateAsync(offerer, answerer);
        Assert.Equal([RtpMediaKind.Audio, RtpMediaKind.Video], answerer.Transceivers.Select(t => t.Kind));
        string next = (await answerer.CreateOfferAsync()).Description.Sdp;
        Assert.Equal(["0", "1"], Mids(next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOfferRolledBack_AssociatedNothing_AndItsMediaIdentifiersAreFree(bool glare)
    {
        // The polite side's video has mid "0", which the peer's offer uses for audio.
        await using WebRtcPeerConnection polite = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection impolite = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver video = AddVideo(polite);
        Add(impolite);
        AddVideo(impolite);
        await polite.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        await impolite.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        await polite.CreateOfferAsync();
        if (!glare)
        {
            Assert.True(await polite.RollbackLocalOfferAsync());
        }

        WebRtcLocalOffer offer = await impolite.CreateOfferAsync();
        (WebRtcRemoteOfferResult remote, string answer) = await AnswerAsync(polite, offer.Description.Sdp);
        Assert.Equal(RtpMediaKind.Audio, Assert.Single(remote.Added).Kind);
        Assert.Equal("1", video.Mid);
        Assert.Equal(["0", "1"], polite.Transceivers.Select(t => t.Mid));
        Assert.Equal(["0", "1"], Mids(answer));
        Assert.Equal(WebRtcSessionStatus.Success, await impolite.SetRemoteAnswerAsync(answer, offer.OfferId));
        Assert.NotNull(video.Negotiation);
    }

    [Fact]
    public async Task SetStreams_WritesMsidsInTheAnswer_WithATrackIdentifier()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        Add(offerer);
        AddVideo(offerer);
        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        await answerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
            added.SetStreams(["call"]);
        }

        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        string[] tracks = [.. Sections(answer).Select(s => Regex.Match(s, @"(?m)^a=msid:call (\S+)\r$").Groups[1].Value)];
        Assert.All(tracks, track => Assert.NotEmpty(track));
        Assert.Equal(2, tracks.Distinct().Count());
        await offerer.SetRemoteAnswerAsync(answer, offer.OfferId);
        await DrainEventsAsync(answerer);

        // The same streams again change nothing; other streams keep the track and ask for negotiation.
        remote.Added[0].SetStreams(["call"]);
        Assert.Equal(0, await CountEventsAsync(answerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));
        remote.Added[0].SetStreams(["screen"]);
        Assert.Equal(1, await CountEventsAsync(answerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));
        Assert.Equal(tracks[0], remote.Added[0].Msid!.Value.TrackId);
        remote.Added[0].Stop();
        Assert.Throws<InvalidOperationException>(() => remote.Added[0].SetStreams(["call"]));
    }

    [Fact]
    public async Task AVideoSectionOfferingBothCongestionMechanisms_IsAnsweredWithOne()
    {
        string[] video =
        [
            "m=video 9 UDP/TLS/RTP/SAVPF 96", "a=mid:0", "a=sendrecv", "a=rtpmap:96 VP8/90000",
            "a=rtcp-fb:96 transport-cc", "a=rtcp-fb:96 ack ccfb",
            "a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01"
        ];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        (_, string answer) = await AnswerAsync(connection, PeerSections("0", [video]));
        Assert.Contains("a=rtcp-fb:96 transport-cc", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("ccfb", answer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("packetization-mode=1", "packetization-mode=0", true)]
    [InlineData("packetization-mode=1", "packetization-mode=1", false)]
    public async Task VideoSectionsSharingANumber_MustSayTheSamePacketization(string first, string second, bool refused)
    {
        string[] Section(string mid, string fmtp) => ["m=video 9 UDP/TLS/RTP/SAVPF 96", "a=mid:" + mid, "a=sendrecv", "a=rtpmap:96 H264/90000", $"a=fmtp:96 {fmtp};profile-level-id=42e01f"];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(TenH264()));
        WebRtcRemoteOfferResult result = await connection.SetRemoteOfferAsync(PeerSections("0 1", [Section("0", first), Section("1", second)]));
        Assert.Equal(refused ? WebRtcSessionStatus.InvalidDescription : WebRtcSessionStatus.Success, result.Status);
    }

    [Fact]
    public async Task VideoSectionsSharingAnRtxNumber_MustNameTheSamePrimary()
    {
        string[] Section(string mid, int apt) => ["m=video 9 UDP/TLS/RTP/SAVPF 96 98 97", "a=mid:" + mid, "a=sendrecv", "a=rtpmap:96 VP8/90000", "a=rtpmap:98 VP8/90000", "a=rtpmap:97 rtx/90000", $"a=fmtp:97 apt={apt}"];
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcRemoteOfferResult result = await connection.SetRemoteOfferAsync(PeerSections("0 1", [Section("0", 96), Section("1", 98)]));
        Assert.Equal(WebRtcSessionStatus.InvalidDescription, result.Status);
    }

    [Fact]
    public async Task SendEncodings_NameACodecWithoutAPayloadType()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        var codec = new RtpCodec { MimeType = "video/vp8", ClockRate = 90000 };
        WebRtcTransceiver local = offerer.AddTransceiver(new WebRtcTransceiverInit
        {
            Kind = RtpMediaKind.Video,
            SendEncodings = [new RtpEncodingParameters { Codec = codec }]
        });
        await NegotiateAsync(offerer, answerer);
        RtpSendParameters parameters = local.Sender.GetParameters();
        local.Sender.SetParameters(parameters);
        parameters = local.Sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => local.Sender.SetParameters(
            parameters with { Encodings = [parameters.Encodings[0] with { Codec = codec with { MimeType = "video/H264" } }] }));
    }

    [Fact]
    public async Task TwoConnections_CarryAudioAndVideoBothWays_AndRtxRepairsALoss()
    {
        WebRtcPeerConnectionOptions options = VideoOptions(Vp8);
        VideoDroppingPath? lossy = null;
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(options with
        {
            SelectedPathWrapperForTesting = path => lossy = new VideoDroppingPath(path)
        });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(options);
        WebRtcTransceiver audio = Add(offerer);
        WebRtcTransceiver video = AddVideo(offerer);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver remoteAudio = answerer.Transceivers.Single(t => t.Kind == RtpMediaKind.Audio);
        WebRtcTransceiver remoteVideo = answerer.Transceivers.Single(t => t.Kind == RtpMediaKind.Video);

        const int Count = 100;
        // Every tenth first transmission of the video is lost on the offerer's path (VP8 is the only video codec, so its number is 96).
        using var stop = new CancellationTokenSource();
        Task pumping = Task.Run(async () =>
        {
            ushort sequence = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    sequence++;
                    video.Sender.Send(0, Marked((byte)'v', sequence));
                    audio.Sender.Send(0, Marked((byte)'a', sequence));
                    remoteVideo.Sender.Send(0, Marked((byte)'V', sequence));
                    remoteAudio.Sender.Send(0, Marked((byte)'A', sequence));
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // Every video packet of the lossy direction arrives, and each lost one only through RTX: nothing else carries it again.
        var recovered = new HashSet<int>();
        Task<int> repaired = ReceiveAllAsync(remoteVideo.Receiver, (byte)'v', Count, recovered);
        Task<int> heard = ReceiveAllAsync(video.Receiver, (byte)'V', Count);
        Task<int> remoteHeard = ReceiveAllAsync(remoteAudio.Receiver, (byte)'a', Count);
        Task<int> localHeard = ReceiveAllAsync(audio.Receiver, (byte)'A', Count);
        await Task.WhenAll(repaired, heard, remoteHeard, localHeard).WaitAsync(Timeout);
        stop.Cancel();
        await pumping;

        Assert.Equal(Enumerable.Range(1, Count).Where(n => n % 10 == 5), recovered.Order());
        Assert.True(lossy!.Dropped >= 10);
        Assert.NotNull(video.Negotiation!.SendRtx);
        Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets + answerer.Transport.Statistics.RejectedSrtpPackets);
    }

    private sealed class VideoDroppingPath(IDatagramPath inner) : IDatagramPath
    {
        private int sent;
        private int dropped;

        public int Dropped => Volatile.Read(ref dropped);

        public System.Net.IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public System.Net.IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => inner.ReadStateChangeAsync(cancellationToken);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReceiveAsync(destination, cancellationToken);

        // SRTP leaves the RTP header readable: version 2, then the marker bit and the payload type.
        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            ReadOnlySpan<byte> packet = payload.Span;
            if (packet.Length > 12 && (packet[0] & 0xC0) == 0x80 && (packet[1] & 0x7F) == 96 && Interlocked.Increment(ref sent) % 10 == 5)
            {
                Interlocked.Increment(ref dropped);
                return ValueTask.CompletedTask;
            }

            return inner.SendAsync(payload, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static RtpOutgoingPayload Marked(byte mark, ushort sequence)
    {
        byte[] payload = new byte[160];
        payload[0] = mark;
        payload[1] = (byte)(sequence >> 8);
        payload[2] = (byte)sequence;
        return new RtpOutgoingPayload { Payload = payload, Timestamp = sequence * 900u, Marker = true };
    }

    // Reads until the first <count> sequence numbers arrived; every packet must carry this receiver's mark.
    private static async Task<int> ReceiveAllAsync(RtpReceiver receiver, byte mark, int count, HashSet<int>? recovered = null)
    {
        var seen = new HashSet<int>();
        while (seen.Count < count)
        {
            using RtpIncomingPacket packet = await ReceiveRtpAsync(receiver);
            Assert.Equal(mark, packet.Payload.Span[0]);
            int sequence = (packet.Payload.Span[1] << 8) | packet.Payload.Span[2];
            if (sequence <= count && seen.Add(sequence) && packet.IsRecovered)
            {
                recovered?.Add(sequence);
            }
        }

        return seen.Count;
    }

    [Fact]
    public async Task EveryStream_HasAReplayWindowOf1024Packets()
    {
        var provider = new RecordingSrtpProvider();
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options() with { Srtp = provider });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options());
        Add(offerer);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(1024, provider.Window);
    }

    private sealed class RecordingSrtpProvider : IWebRtcPacketProtectorFactoryProvider
    {
        public int Window { get; private set; }

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize)
        {
            Window = replayWindowSize;
            return new SrtpProvider().Create(material, replayWindowSize);
        }
    }
}
