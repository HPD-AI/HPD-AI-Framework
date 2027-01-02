#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>Simulcast negotiation of the peer connection (design V-S6 section 3.2; RFC 8851, RFC 8852, RFC 8853).</summary>
public sealed partial class WebRtcPeerConnectionTests
{
    private const string RidExtension = "a=extmap:10 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
    private const string RepairedRidExtension = "a=extmap:11 urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";

    private static WebRtcTransceiver AddSimulcast(WebRtcPeerConnection connection, int encodings, SdpMediaDirection direction = SdpMediaDirection.SendOnly) =>
        connection.AddTransceiver(new WebRtcTransceiverInit
        {
            Kind = RtpMediaKind.Video,
            Direction = direction,
            SendEncodings = encodings == 1 ? [new RtpEncodingParameters()] : [.. new[] { "q", "h", "f" }.Take(encodings).Select(static rid => new RtpEncodingParameters { Rid = rid })]
        });

    private static string VideoSection(string sdp) => Sections(sdp).Single(static s => s.StartsWith("m=video", StringComparison.Ordinal));

    private static string[] Lines(string section, params string[] prefixes) =>
        [.. section.Split("\r\n").Where(line => prefixes.Any(p => line.StartsWith(p, StringComparison.Ordinal)))];

    // The golden video section of an offer: what a rid-named section and an SSRC-named one differ in is the end and the two extensions.
    private static string[] GoldenOffer(string[] identifiers, string[] streams) =>
    [
        "m=video 9 UDP/TLS/RTP/SAVPF 96 97", "c=IN IP4 0.0.0.0", "a=mid:0", "a=sendonly", "a=rtpmap:96 VP8/90000", "a=rtpmap:97 rtx/90000",
        "a=fmtp:97 apt=96", "a=rtcp-fb:96 nack", "a=rtcp-fb:96 nack pli", "a=rtcp-fb:96 ccm fir", "a=rtcp-fb:96 transport-cc",
        "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid",
        "a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01",
        "a=extmap:5 http://www.webrtc.org/experiments/rtp-hdrext/playout-delay", "a=extmap:13 urn:3gpp:video-orientation",
        "a=extmap:6 https://aomediacodec.github.io/av1-rtp-spec/#dependency-descriptor-rtp-header-extension",
        .. identifiers,
        "a=setup:actpass", "a=rtcp-mux", "a=rtcp-rsize",
        .. streams
    ];

    [Theory]
    [InlineData(1, null)]
    [InlineData(2, "a=simulcast:send q;h")]
    [InlineData(3, "a=simulcast:send q;h;f")]
    public async Task TheOffer_NamesOneToThreeEncodings_AsRfc8853Writes(int encodings, string? simulcast)
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver sending = AddSimulcast(offerer, encodings);

        string video = VideoSection((await offerer.CreateOfferAsync()).Description.Sdp);
        output.WriteLine(video);

        string[] golden = simulcast is null
            ? GoldenOffer([], ["a=ssrc-group:FID * *", "a=ssrc:* cname:*", "a=ssrc:* cname:*"])
            : GoldenOffer(
                [RidExtension, RepairedRidExtension],
                [.. new[] { "q", "h", "f" }.Take(encodings).Select(static rid => $"a=rid:{rid} send"), simulcast]);
        Assert.Equal(golden, Stable(video));

        // RFC 8853 section 5.1: one a=simulcast line, the streams separated by ";"; RFC 8851 section 10: a=rid:<id> send, one for each.
        string[] rids = simulcast is null ? [] : [.. new[] { "q", "h", "f" }.Take(encodings).Select(static rid => $"a=rid:{rid} send")];
        Assert.Equal(rids, Lines(video, "a=rid:"));
        Assert.Equal(simulcast is null ? [] : [simulcast], Lines(video, "a=simulcast"));
        if (simulcast is null)
        {
            Assert.DoesNotContain(RidExtension, video);
            Assert.DoesNotContain(RepairedRidExtension, video);
            Assert.Equal(2, Lines(video, "a=ssrc:").Select(static l => l.Split(' ')[0]).Distinct().Count());
            Assert.Single(Lines(video, "a=ssrc-group:FID"));
        }
        else
        {
            // RFC 8852: the identifiers need their header extensions. Streams named by rid are not also named by SSRC.
            Assert.Contains(RidExtension, video);
            Assert.Contains(RepairedRidExtension, video);
            Assert.Empty(Lines(video, "a=ssrc"));
        }

        // Every encoding has its RTX stream reserved before the offer goes out.
        Assert.All(Enumerable.Range(0, encodings), i => Assert.NotNull(sending.Sender.CurrentEncoding(i).RtxSsrc));
    }

    [Theory]
    [InlineData(SdpMediaDirection.SendRecv)]
    [InlineData(SdpMediaDirection.RecvOnly)]
    [InlineData(SdpMediaDirection.Inactive)]
    public async Task TheRidsStayInEveryOfferOfTheSection_WhateverItsDirection(SdpMediaDirection direction)
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        AddSimulcast(offerer, 3, direction);

        string video = VideoSection((await offerer.CreateOfferAsync()).Description.Sdp);

        Assert.Equal(["a=rid:q send", "a=rid:h send", "a=rid:f send"], Lines(video, "a=rid:"));
        Assert.Equal(["a=simulcast:send q;h;f"], Lines(video, "a=simulcast"));
    }

    [Fact]
    public async Task MoreEncodingsThanTheKindTakes_AreRefused()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(VideoOptions(Vp8));

        Assert.Throws<NotSupportedException>(() => connection.AddTransceiver(new WebRtcTransceiverInit
        {
            Kind = RtpMediaKind.Audio,
            SendEncodings = [new RtpEncodingParameters { Rid = "a" }, new RtpEncodingParameters { Rid = "b" }]
        }));
        Assert.Throws<NotSupportedException>(() => connection.AddTransceiver(new WebRtcTransceiverInit
        {
            Kind = RtpMediaKind.Video,
            SendEncodings = [.. new[] { "a", "b", "c", "d" }.Select(static rid => new RtpEncodingParameters { Rid = rid })]
        }));
    }

    // HPD's answer, with what a server that takes simulcast adds to it.
    private static string Accepting(string answer, params string[] lines)
    {
        string video = VideoSection(answer);
        string added = video.TrimEnd('\r', '\n') + "\r\n" + string.Join("\r\n", [RidExtension, RepairedRidExtension, .. lines]) + "\r\n";
        return answer.Replace(video, added);
    }

    public static TheoryData<string, string[], bool[]> Answers => new()
    {
        { "all", ["a=rid:q recv", "a=rid:h recv", "a=rid:f recv", "a=simulcast:recv q;h;f"], [true, true, true] },
        { "one left out", ["a=rid:q recv", "a=rid:f recv", "a=simulcast:recv q;f"], [true, false, true] },
        { "paused mark ignored", ["a=rid:q recv", "a=rid:h recv", "a=rid:f recv", "a=simulcast:recv ~q;h;f"], [true, true, true] },
        { "no rid line for one", ["a=rid:q recv", "a=rid:f recv", "a=simulcast:recv q;h;f"], [true, false, true] },
        { "no simulcast line", [], [false, false, true] },
        { "two simulcast lines", ["a=rid:q recv", "a=simulcast:recv q", "a=simulcast:recv q"], [false, false, true] }
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task TheAnswerSaysWhichSizesAreSent_RFC8853Section5_3_3(string name, string[] lines, bool[] sent)
    {
        output.WriteLine(name);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        WebRtcTransceiver sending = AddSimulcast(offerer, 3);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        (_, string answer) = await AnswerAsync(answerer, offer.Description.Sdp, SdpMediaDirection.RecvOnly);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(lines.Length == 0 ? answer : Accepting(answer, lines), offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        bool[] results = [.. Enumerable.Range(0, 3).Select(i => sending.Sender.Send(i, new RtpOutgoingPayload
        {
            Payload = new byte[20],
            Timestamp = 3000,
            Priority = RtpPacketPriority.Video
        }) == RtpSendResult.Queued)];

        Assert.Equal(sent, results);

        // RFC 8853 section 5.3.4: the next offer names the same rids in the same order.
        WebRtcLocalOffer again = await offerer.CreateOfferAsync();
        Assert.Equal(["a=rid:q send", "a=rid:h send", "a=rid:f send"], Lines(VideoSection(again.Description.Sdp), "a=rid:"));
        Assert.Equal(["a=simulcast:send q;h;f"], Lines(VideoSection(again.Description.Sdp), "a=simulcast"));
    }

    [Fact]
    public async Task ARejectedSection_LeavesTheSenderUnnegotiated()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions());
        offerer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
        WebRtcTransceiver sending = AddSimulcast(offerer, 3);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        (_, string answer) = await AnswerAsync(answerer, offer.Description.Sdp);
        Assert.StartsWith("m=video 0 ", VideoSection(answer), StringComparison.Ordinal);

        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer, offer.OfferId));

        Assert.False(sending.Sender.CanSend);
    }

    [Fact]
    public async Task AnOfferWithSimulcastToReceive_IsAnsweredWithout_ASimulcastLine()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8));
        AddSimulcast(offerer, 3);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();

        (_, string answer) = await AnswerAsync(answerer, offer.Description.Sdp, SdpMediaDirection.RecvOnly);

        Assert.Empty(Lines(VideoSection(answer), "a=rid:", "a=simulcast"));
        Assert.DoesNotContain(RidExtension, answer);
    }
}
