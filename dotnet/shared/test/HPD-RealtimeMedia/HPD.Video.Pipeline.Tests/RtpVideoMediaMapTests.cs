#nullable enable

using HPD.Media.Tests.Shared;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

public sealed class RtpVideoMediaMapTests
{
    private const string H264 = "profile-level-id=42e01f;packetization-mode=1;level-asymmetry-allowed=1";

    private static readonly RtpRtcpFeedback[] All =
    [
        RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest,
        RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate,
    ];

    private static RtpCodecParameters Codec(byte payloadType, string name, string? fmtp = null, params RtpRtcpFeedback[] feedback) =>
        new() { PayloadType = payloadType, MimeType = "video/" + name, ClockRate = 90000, SdpFmtpLine = fmtp, RtcpFeedback = feedback };

    private static RtpVideoMediaMapSide Side(params RtpCodecParameters[] codecs) => new() { Codecs = codecs };

    private static RtpVideoMediaMapStatus Create(
        RtpVideoMediaMapSide local,
        RtpVideoMediaMapSide remote,
        out RtpVideoMediaMap? map,
        RtpVideoNegotiationRole role = RtpVideoNegotiationRole.Offerer,
        SdpMediaDirection direction = SdpMediaDirection.SendRecv,
        RtpVideoMediaMap? previous = null)
    {
        RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(local, remote, role, direction, "1", 4, previous, out map, out string? reason);
        Assert.Equal(status == RtpVideoMediaMapStatus.Success, reason is null);
        Assert.Equal(status == RtpVideoMediaMapStatus.Success, map is not null);
        return status;
    }

    [Theory]
    [InlineData(RtpVideoNegotiationRole.Offerer, VideoEncoding.H264, 110)]
    [InlineData(RtpVideoNegotiationRole.Answerer, VideoEncoding.Vp8, 101)]
    public void TheSendFormatIsTheFirstOfTheAnswerWithThePeersNumber(RtpVideoNegotiationRole role, VideoEncoding encoding, int payloadType)
    {
        RtpVideoMediaMapSide local = Side(Codec(96, "VP8"), Codec(102, "H264", H264));
        RtpVideoMediaMapSide remote = Side(Codec(110, "H264", H264), Codec(101, "VP8"));

        Assert.Equal(RtpVideoMediaMapStatus.Success, Create(local, remote, out RtpVideoMediaMap? map, role));

        Assert.Equal(encoding, map!.SendFormat.Encoding);
        Assert.Equal(payloadType, map.SendPayloadType);
        Assert.Equal(new byte[] { 96, 102 }, map.ReceiveFormats.Select(static format => format.PayloadType));
        Assert.True(map.TryGetReceiveFormat(102, out RtpVideoReceiveFormat? received));
        Assert.Equal(H264PacketizationMode.NonInterleaved, received.Format.H264!.Value.Mode);
        Assert.False(map.TryGetReceiveFormat(110, out _));
        Assert.False(map.TryGetReceiveFormat(200, out _));
    }

    [Fact]
    public void H264MatchesByProfileAndPacketizationMode()
    {
        RtpVideoMediaMapSide local = Side(Codec(102, "H264", H264));
        RtpVideoMediaMapSide remote = Side(Codec(110, "H264", "profile-level-id=42e01f"), Codec(111, "H264", "profile-level-id=640c1f;packetization-mode=1"));

        Assert.Equal(RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap, Create(local, remote, out _));
    }

    [Fact]
    public void ThePeersLimitsAreItsOwn()
    {
        RtpVideoMediaMapSide local = Side(Codec(96, "VP8", "max-fs=100"));
        Create(local, Side(Codec(96, "VP8", "max-fs=3600;max-fr=15")), out RtpVideoMediaMap? vp8);
        Assert.Equal((3600, 15d), (vp8!.PeerLimits.MaxFrameSize!.Value, vp8.PeerLimits.MaxFrameRate!.Value));

        // Level asymmetry applies only when both sides allow it.
        string peer = "profile-level-id=42e01f;packetization-mode=1;level-asymmetry-allowed=1";
        Create(Side(Codec(102, "H264", "profile-level-id=42e00d;packetization-mode=1")), Side(Codec(102, "H264", peer)), out RtpVideoMediaMap? low);
        Create(Side(Codec(102, "H264", "profile-level-id=42e00d;packetization-mode=1;level-asymmetry-allowed=1")), Side(Codec(102, "H264", peer)), out RtpVideoMediaMap? high);
        Assert.Equal(396, low!.PeerLimits.MaxFrameSize);
        Assert.Equal(3600, high!.PeerLimits.MaxFrameSize);
    }

    [Fact]
    public void ThePeersParameterSetsAndTheLocalKeyFrameRuleBelongToTheReceivedFormat()
    {
        string sets = Convert.ToBase64String(new HPD.Video.Codecs.Tests.SpsSpec { ProfileIop = 0xE0 }.Build()) + "," + Convert.ToBase64String(TestCodec.Pps(0));
        Create(
            Side(Codec(102, "H264", H264 + ";sps-pps-idr-in-keyframe=1"), Codec(96, "VP8")),
            Side(Codec(102, "H264", H264 + ";sprop-parameter-sets=" + sets), Codec(96, "VP8")),
            out RtpVideoMediaMap? map);

        Assert.True(map!.TryGetReceiveFormat(102, out RtpVideoReceiveFormat? h264));
        Assert.Equal(2, h264.ParameterSets.Count);
        Assert.True(h264.RequiresSpsPpsIdrInKeyFrame);
        Assert.True(map.TryGetReceiveFormat(96, out RtpVideoReceiveFormat? vp8));
        Assert.Empty(vp8.ParameterSets);
        Assert.False(vp8.RequiresSpsPpsIdrInKeyFrame);
    }

    [Theory]
    [InlineData("profile-level-id=zz;packetization-mode=1", H264)]
    [InlineData(H264, "packetization-mode=2")]
    [InlineData(H264, H264 + ";sprop-parameter-sets=!!!")]
    public void AnFmtpThatCannotBeReadIsRefusedWithAReason(string local, string remote) =>
        Assert.Equal(
            RtpVideoMediaMapStatus.InvalidFormatParameters,
            Create(Side(Codec(102, "H264", local)), Side(Codec(102, "H264", remote)), out _));

    [Fact]
    public void OtherMediaAndAmbiguousNumbersAreRefused()
    {
        var audio = new RtpCodecParameters { PayloadType = 111, MimeType = "audio/opus", ClockRate = 48000 };
        Assert.Equal(RtpVideoMediaMapStatus.VideoMediaNotFound, Create(Side(audio), Side(Codec(96, "VP8")), out _));
        Assert.Equal(RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap, Create(Side(Codec(96, "VP8"), Codec(96, "H264", H264)), Side(Codec(96, "VP8")), out _));
        Assert.Equal(RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap, Create(Side(Codec(96, "AV1")), Side(Codec(96, "VP8")), out _));
    }

    [Fact]
    public void DirectionAndVersionFollowTheNegotiation()
    {
        RtpVideoMediaMapSide local = Side(Codec(96, "VP8"));
        Create(local, local, out RtpVideoMediaMap? first, direction: SdpMediaDirection.RecvOnly);
        Assert.Equal((false, true, 1UL, 4UL, "1"), (first!.CanSend, first.CanReceive, first.Version, first.MediaGeneration, first.Mid));
        Create(local, local, out RtpVideoMediaMap? same, direction: SdpMediaDirection.RecvOnly, previous: first);
        Assert.Equal(1UL, same!.Version);
        Create(local, local, out RtpVideoMediaMap? changed, direction: SdpMediaDirection.SendOnly, previous: same);
        Assert.Equal((true, false, 2UL), (changed!.CanSend, changed.CanReceive, changed.Version));
    }

    [Fact]
    public void TransportParametersCarryRtxAndTheFeedbackBothSidesList()
    {
        // A sender and a receiver come from a transport; only their identity is used here.
        RtpVideoMediaMapSide local = Side(
            Codec(96, "VP8", null, All), Codec(97, "rtx", "apt=96"),
            Codec(102, "H264", H264, All), Codec(103, "rtx", "apt=102"));
        RtpVideoMediaMapSide remote = Side(
            Codec(120, "VP8", "max-fr=30", RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate),
            Codec(121, "rtx", "apt=120;rtx-time=2000"),
            Codec(102, "H264", H264, All));
        Create(local, remote, out RtpVideoMediaMap? map, direction: SdpMediaDirection.SendRecv);

        var sender = (RtpSender)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RtpSender));
        var receiver = (RtpReceiver)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RtpReceiver));
        RtpTransportParameters parameters = map!.CreateTransportParameters(sender, receiver, rtcpMux: false);

        Assert.False(parameters.RtcpMux);
        RtpSenderParameters sending = Assert.Single(parameters.Senders);
        Assert.Same(sender, sending.Sender);
        Assert.True(sending.CanSend);
        Assert.Equal((120, "video/VP8", 90000), (sending.Codec!.PayloadType, sending.Codec.MimeType, sending.Codec.ClockRate));
        Assert.Equal([RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication], sending.Codec.RtcpFeedback);
        Assert.Equal(new RtpRtxParameters(121, TimeSpan.FromSeconds(2)), sending.Rtx);

        RtpReceiverParameters receiving = Assert.Single(parameters.Receivers);
        Assert.Same(receiver, receiving.Receiver);

        // The peer lists no RTX for H.264, so its pair is not taken.
        Assert.Equal(new byte[] { 96, 102, 97 }, receiving.Codecs.Select(static codec => codec.PayloadType));
        // goog-remb says what this side can receive: the received formats take it, the sent one does not.
        Assert.Equal([RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate], receiving.Codecs[0].RtcpFeedback);
        Assert.Equal(All, receiving.Codecs[1].RtcpFeedback);

        RtpTransportParameters none = map.CreateTransportParameters(null, null);
        Assert.Empty(none.Senders);
        Assert.Empty(none.Receivers);
    }

    // A section that sends and receives, goog-remb listed by both sides: a REMB that names the sent stream does not move the target.
    [Fact]
    public async Task AReceivedRemb_DoesNotBoundWhatIsSent()
    {
        const uint Ours = 0x1111;
        RtpCodecParameters codec = Maps.Vp8() with
        {
            RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate]
        };
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new QueuePath(),
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "hpd-video-test",
            Congestion = new RtpCongestionOptions { StartBitrate = 1_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = Ours });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        transport.Apply(Maps.Create([codec], SdpMediaDirection.SendRecv).CreateTransportParameters(sender, receiver));
        time.Advance(TimeSpan.FromSeconds(1));
        long before = transport.Bandwidth.TargetBitrate;
        Assert.True(before > 100_000);

        // An empty receiver report, then the REMB (draft-alvestrand-rmcat-remb-03 section 2.2) of 100 000 bit/s for our SSRC.
        byte[] rtcp =
        [
            0x80, 201, 0, 1, 0, 0, 0, 9,
            0x8F, 206, 0, 5, 0, 0, 0, 9, 0, 0, 0, 0, (byte)'R', (byte)'E', (byte)'M', (byte)'B',
            1, 0x01, 0x86, 0xA0, 0, 0, 0x11, 0x11
        ];
        for (int i = 0; i < 10; i++)
        {
            transport.ProcessDatagram(rtcp, rtcp.Length, null);
            time.Advance(TimeSpan.FromMilliseconds(200));
        }

        Assert.Equal(before, transport.Bandwidth.TargetBitrate);
    }
}
