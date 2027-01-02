#nullable enable

using System.Net;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The other end of a call as a browser is: a peer connection that offers, again and again, sections it adds, stops and turns,
/// with media pipelines on them. A <see cref="WebRtcCall"/> offers only once, so this is what renegotiates one.
/// </summary>
internal sealed class BrowserPeer : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly List<IAsyncDisposable> running = [];
    private bool called;

    /// <param name="waits">
    /// Whether the peer outlasts a network that is gone, as a browser does: it keeps the connection 30 s without an answer,
    /// sends nothing meanwhile (so its own circuit breaker does not end it), and a newer restart replaces a running one.
    /// </param>
    public BrowserPeer(RtpCodecCapability[]? audio = null, bool data = false, bool dataWithVideo = false, bool waits = false)
    {
        Connection = WebRtcPeerConnection.Create(new WebRtcPeerConnectionOptions
        {
            Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
            Srtp = new Protectors(),
            FormatRules = AudioSdpFormatRules.Default.With(VideoSdpFormatRules.Default),
            Codecs = new RtpCodecCapabilities { Audio = audio ?? [Pcmu], Video = [Vp8, H264] },
            BindAddress = IPAddress.Loopback,
            EnableDataChannelSection = data,
            DataChannelSectionRequiresVideo = dataWithVideo,
            ReconnectTimeout = waits ? TimeSpan.FromSeconds(30) : null,
            HoldMediaWhilePathSilent = waits,
            ReplaceRunningRestart = waits
        });
    }

    public static RtpCodecCapability Pcmu { get; } =
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0 };

    public static RtpCodecCapability Opus { get; } =
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/opus", ClockRate = 48000, Channels = 2, PayloadType = 111 };

    public static RtpCodecCapability Vp8 { get; } = Video("video/VP8", null);

    public static RtpCodecCapability H264 { get; } =
        Video("video/H264", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f");

    public WebRtcPeerConnection Connection { get; }

    public FakeVideoCodecs Codecs { get; } = new();

    public WebRtcCall Call { get; private set; } = null!;

    public string Answer { get; private set; } = string.Empty;

    /// <summary>What the answer names its sections.</summary>
    public IReadOnlyDictionary<string, WebRtcSectionKind> AnswerNames { get; private set; } = new Dictionary<string, WebRtcSectionKind>();

    /// <summary>What the peer names its sections in every offer; a section that is not here goes unnamed.</summary>
    public Dictionary<WebRtcTransceiver, WebRtcSectionKind> Names { get; } = [];

    /// <summary>What the call is given of each offer, such as without its candidates.</summary>
    public Func<string, string> Offering { get; set; } = static sdp => sdp;

    /// <summary>What the peer is given of each answer, such as with a relay's candidate in place of the call's.</summary>
    public Func<string, string> Answering { get; set; } = static sdp => sdp;

    public WebRtcTransceiver AddAudio() =>
        Connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendRecv });

    public WebRtcTransceiver AddVideo() =>
        Connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Video, Direction = SdpMediaDirection.SendRecv });

    public WebRtcTransceiver AddScreen(params string[] streams) => Add(RtpMediaKind.Video, WebRtcSectionKind.Screen, streams);

    public WebRtcTransceiver AddScreenAudio(params string[] streams) => Add(RtpMediaKind.Audio, WebRtcSectionKind.ScreenAudio, streams);

    private WebRtcTransceiver Add(RtpMediaKind kind, WebRtcSectionKind name, string[] streams)
    {
        WebRtcTransceiver added = Connection.AddTransceiver(new WebRtcTransceiverInit { Kind = kind, Direction = SdpMediaDirection.SendRecv, StreamIds = streams });
        Names[added] = name;
        return added;
    }

    /// <summary>Comes back to a call that another peer had, as a browser does with a new connection.</summary>
    public async Task ReturnAsync(WebRtcCall call)
    {
        Call = call;
        called = true;
        await OfferAsync(returns: true);
    }

    /// <summary>Offers to the call: the first time as a new call, afterwards as a renegotiation.</summary>
    public async Task<WebRtcCall> OfferAsync(WebRtcCallOptions? options = null, bool iceRestart = false, bool returns = false)
    {
        await Connection.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcLocalOffer offer = await Connection.CreateOfferAsync(iceRestart);
        string sdp = Offering(offer.Description.Sdp);
        var description = new WebRtcCallDescription
        {
            Sdp = sdp,
            Sections = Names.Where(named => sdp.Contains($"\r\na=mid:{named.Key.Mid}\r\n", StringComparison.Ordinal))
                .ToDictionary(named => named.Key.Mid, named => named.Value)
        };
        WebRtcCallDescription answered;
        if (!called)
        {
            Call = await WebRtcCall.AnswerAsync(description, options!);
            answered = Call.LocalDescription;
            called = true;
        }
        else
        {
            answered = await (returns ? Call.ReturnAsync(description) : Call.RenegotiateAsync(description)).WaitAsync(Timeout);
        }

        (Answer, AnswerNames) = (answered.Sdp, answered.Sections);

        Assert.Equal(WebRtcSessionStatus.Success, await Connection.SetRemoteAnswerAsync(Answering(Answer), offer.OfferId));
        return Call;
    }

    public Task ConnectedAsync() => Task.WhenAll(Connection.WaitForConnectedAsync(), Call.WaitForConnectedAsync()).WaitAsync(Timeout);

    /// <summary>The direction the answer gave a section, or null when it refused the section.</summary>
    public string? Answered(WebRtcTransceiver transceiver)
    {
        foreach (string section in Answer.Split("\r\nm=").Skip(1))
        {
            if (section.Contains($"\r\na=mid:{transceiver.Mid}\r\n", StringComparison.Ordinal))
            {
                return section.Split(' ')[1] == "0"
                    ? null
                    : new[] { "sendrecv", "sendonly", "recvonly", "inactive" }.First(word => section.Contains($"\r\na={word}\r\n", StringComparison.Ordinal));
            }
        }

        throw new InvalidOperationException($"The answer has no section {transceiver.Mid}.");
    }

    public VideoPipeline SendVideo(WebRtcTransceiver transceiver)
    {
        VideoPipeline pipeline = VideoPipeline.Start(new VideoPipelineOptions
        {
            Sender = transceiver.Sender,
            MediaMap = VideoMap(transceiver),
            Codecs = Codecs
        });
        running.Add(pipeline);
        return pipeline;
    }

    public Received ReceiveVideo(WebRtcTransceiver transceiver)
    {
        var received = new Received();
        running.Add(VideoPipeline.Start(new VideoPipelineOptions
        {
            Receiver = transceiver.Receiver,
            MediaMap = VideoMap(transceiver),
            Codecs = Codecs,
            InboundSink = received
        }));
        return received;
    }

    public AudioPipeline StartAudio(WebRtcTransceiver transceiver, IAudioFrameViewSink sink, RtpAudioCodec? codec = null, AudioEncodingOptions? encoding = null)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
            RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        AudioPipeline pipeline = AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            Receivers = [transceiver.Receiver],
            MediaMap = map!,
            Codecs = RtpAudioCodec.Combine([codec ?? RtpAudioCodec.Pcmu()]),
            InboundAudioSink = sink,
            Encoding = encoding ?? new AudioEncodingOptions()
        });
        running.Add(pipeline);
        return pipeline;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IAsyncDisposable pipeline in running)
        {
            await pipeline.DisposeAsync();
        }

        await Connection.DisposeAsync();
        if (Call is not null)
        {
            await Call.DisposeAsync();
        }
    }

    private sealed class Protectors : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });
    }

    private static RtpVideoMediaMap VideoMap(WebRtcTransceiver transceiver)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        Assert.Equal(RtpVideoMediaMapStatus.Success, RtpVideoMediaMap.TryCreate(
            RtpVideoMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpVideoMediaMapSide.FromSdp(negotiated.RemoteSection),
            RtpVideoNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpVideoMediaMap? map,
            out _));
        return map!;
    }

    private static RtpCodecCapability Video(string mimeType, string? fmtp) => new()
    {
        Kind = RtpMediaKind.Video,
        MimeType = mimeType,
        ClockRate = 90000,
        SdpFmtpLine = fmtp,
        CanEncode = true,
        CanDecode = true,
        RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest, RtpRtcpFeedback.TransportCc]
    };

    /// <summary>The pictures the peer decoded, by their marks.</summary>
    internal sealed class Received : IOwnedVideoFrameSink
    {
        private readonly List<byte> marks = [];

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            using (frame)
            {
                lock (marks)
                {
                    marks.Add(frame.Frame.Y.Data.Span[0]);
                }
            }

            return true;
        }

        public byte[] Marks
        {
            get
            {
                lock (marks)
                {
                    return [.. marks];
                }
            }
        }
    }
}
