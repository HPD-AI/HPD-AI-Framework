#nullable enable

using System.Text;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.Media.Sdp;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>What a call does with each later offer of a browser (design V-S5 sections 2.2, 3.6 and 4).</summary>
public sealed class WebRtcCallVideoNegotiationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(FakeVideoCodecs codecs) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        Video = new RtpVideoOptions { Codecs = codecs }
    };

    /// <summary>
    /// Safari 27.2 lists H.264 first, then H.265, VP8, VP9 and AV1 (measured, V-S6-seeds/Z0-browsers.md). A server without an
    /// H.264 codec takes VP8 from further down the list, with its retransmissions, and nothing else.
    /// </summary>
    [Fact]
    public async Task AnOfferWithH264First_IsAnsweredWithVp8_ByAServerWithoutH264()
    {
        const string Feedback = "goog-remb|transport-cc|ccm fir|nack|nack pli";
        (int Payload, string Name, string? Fmtp)[] listed =
        [
            (96, "H264", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=640c1f"),
            (98, "H264", "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"),
            (100, "H264", "level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f"),
            (102, "H265", null),
            (104, "VP8", null),
            (106, "VP9", "profile-id=0"),
            (108, "AV1", null),
        ];
        var video = new StringBuilder("m=video 9 UDP/TLS/RTP/SAVPF " + string.Join(' ', listed.Select(codec => $"{codec.Payload} {codec.Payload + 1}")) + "\r\n");
        video.Append("c=IN IP4 0.0.0.0\r\na=ice-ufrag:safa\r\na=ice-pwd:safarisafarisafarisafari\r\n");
        video.Append("a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32)) + "\r\n");
        video.Append("a=setup:actpass\r\na=mid:0\r\na=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid\r\na=sendrecv\r\na=rtcp-mux\r\na=rtcp-rsize\r\n");
        foreach ((int payload, string name, string? fmtp) in listed)
        {
            video.Append($"a=rtpmap:{payload} {name}/90000\r\n");
            foreach (string feedback in Feedback.Split('|'))
            {
                video.Append($"a=rtcp-fb:{payload} {feedback}\r\n");
            }

            if (fmtp is not null)
            {
                video.Append($"a=fmtp:{payload} {fmtp}\r\n");
            }

            video.Append($"a=rtpmap:{payload + 1} rtx/90000\r\na=fmtp:{payload + 1} apt={payload}\r\n");
        }

        string offer = "v=0\r\no=- 1 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0\r\n" + video;

        await using WebRtcCall call = await WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = offer }, Options(new FakeVideoCodecs()));

        string answered = call.LocalDescription.Sdp[call.LocalDescription.Sdp.IndexOf("m=video", StringComparison.Ordinal)..];
        Assert.StartsWith("m=video 9 UDP/TLS/RTP/SAVPF 104 105\r\n", answered, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:104 VP8/90000\r\n", answered, StringComparison.Ordinal);
        Assert.Contains("a=sendrecv\r\n", answered, StringComparison.Ordinal);
        Assert.Equal(CallMediaKinds.Video, call.Media);
    }

    /// <summary>A camera and a screen each try the codecs in their own order, in an offer and, with the browser's numbers, in an answer.</summary>
    [Fact]
    public async Task TheCameraAndTheScreen_EachHaveTheirOwnOrderOfCodecs()
    {
        VideoCodecCapability vp8 = new FakeVideoCodecs().Capabilities[0];
        var codecs = new FakeVideoCodecs { Capabilities = [vp8, vp8 with { Encoding = VideoEncoding.H264, H264Profile = H264Profile.ConstrainedBaseline }] };
        WebRtcCallOptions options = Options(codecs);
        options = options with { Video = options.Video! with { ScreenCodecPreference = [VideoEncoding.H264] } };

        await using WebRtcCall offering = await WebRtcCall.OfferAsync(options);
        Assert.Equal(["VP8", "H264"], FirstCodecs(offering.LocalDescription.Sdp));

        await using WebRtcCall answering = await WebRtcCall.AnswerAsync(offering.LocalDescription, options with
        {
            Video = options.Video! with { CodecPreference = [VideoEncoding.Av1, VideoEncoding.H264], ScreenCodecPreference = null }
        });
        Assert.Equal(["H264", "VP8"], FirstCodecs(answering.LocalDescription.Sdp));
    }

    [Fact]
    public void ACodecThatIsNotOne_IsRefusedInAPreference()
    {
        RtpVideoOptions options = new() { Codecs = new FakeVideoCodecs() };
        Assert.Throws<ArgumentException>(() => (options with { CodecPreference = [(VideoEncoding)0] }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { ScreenCodecPreference = [(VideoEncoding)99] }).Validate());
        (options with { CodecPreference = [], ScreenCodecPreference = [] }).Validate();
    }

    // The name of the first codec of each video section.
    private static string[] FirstCodecs(string sdp) =>
    [
        .. sdp.Split("\r\nm=").Where(static section => section.StartsWith("video", StringComparison.Ordinal)).Select(static section =>
            section.Split("a=rtpmap:" + section.Split("\r\n")[0].Split(' ')[3] + " ")[1].Split('/')[0])
    ];

    [Fact]
    public async Task VideoAddedLater_FlowsBothWays()
    {
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer();
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        Assert.Equal(CallMediaKinds.Audio, call.Media);
        Assert.False(call.Video.State.CanSend);
        Assert.NotEqual(VideoPause.None, call.Video.State.SendPause);

        // A picture written before there is a section for it is kept and sent when there is one.
        Assert.True(call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(5)));

        WebRtcTransceiver camera = peer.AddVideo();
        await peer.OfferAsync();
        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, call.Media);
        Assert.Equal("sendrecv", peer.Answered(microphone));
        Assert.Equal("sendrecv", peer.Answered(camera));
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        await UntilAsync(() => seen.Marks.Length >= 1);
        Assert.Equal(5, seen.Marks[0]);

        await using var pictures = new WebRtcCallVideoTests.Pictures(call.Video);
        VideoPipeline sending = peer.SendVideo(camera);
        await SendUntilAsync(() => pictures.Count >= 3, (sending.OutboundVideo!, 6));
        Assert.Equal([6], pictures.Marks);
    }

    [Fact]
    public async Task AVideoCall_GainsAudio()
    {
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        Assert.Equal(CallMediaKinds.Video, call.Media);
        Assert.False(call.Audio.State.CanReceive);
        await using var voice = new Voice(call);
        await UntilAsync(() => call.Statistics.RoundTripTime is not null || call.State == CallState.Connected);

        WebRtcTransceiver microphone = peer.AddAudio();
        await peer.OfferAsync();
        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, call.Media);
        Assert.True(call.Audio.State.CanReceive);
        Assert.True(call.Audio.State.CanSend);
        var heard = new Counting();
        var sent = peer.StartAudio(microphone, heard);
        byte[] silence = new byte[320];
        var format = sent.OutboundAudio!.PreferredFormat!.Value;
        await TickUntilAsync(() => voice.Count >= 5 && heard.Count >= 5, () =>
        {
            sent.OutboundAudio.TryWrite(new AudioFrame { Data = silence, Format = format, SamplesPerChannel = silence.Length / 2 });
            AudioFormat played = call.Audio.Outbound!.PreferredFormat!.Value;
            call.Audio.Outbound.TryWrite(new AudioFrame { Data = silence, Format = played, SamplesPerChannel = silence.Length / 2 });
        });
    }

    [Fact]
    public async Task AnOfferWithoutACommonAudioCodec_IsAVideoCall()
    {
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();

        Assert.Null(peer.Answered(microphone));
        Assert.Equal("sendrecv", peer.Answered(camera));
        Assert.Equal(CallMediaKinds.Video, call.Media);
        Assert.NotNull(call.Audio.Inbound);
        Assert.False(call.Audio.State.CanSend);
    }

    [Fact]
    public async Task DirectionOff_AndBack_ReceivingStartsAfreshAndTheKeptPictureIsSentAsAKeyFrame()
    {
        await using var peer = new BrowserPeer();
        peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        VideoPipeline sending = peer.SendVideo(camera);

        // The video is read, or nothing of it would be decoded; then nobody reads for a while, and what arrives waits.
        await WebRtcCallVideoTests.ReadOnceAsync(call.Video);
        await SendUntilAsync(
            () => seen.Marks.Contains((byte)1) && call.Video.Statistics.Inbound.Frames >= 5,
            (sending.OutboundVideo!, 2), (call.Video.Outbound, 1));

        // The peer stops sending: what waits unread is disposed, and the reader waits.
        camera.Direction = SdpMediaDirection.RecvOnly;
        await peer.OfferAsync();
        Assert.False(call.Video.State.CanReceive);
        Assert.Equal(VideoPause.Off, call.Video.State.ReceivePause);
        Assert.True(call.Video.State.CanSend);
        await using var pictures = new WebRtcCallVideoTests.Pictures(call.Video);

        camera.Direction = SdpMediaDirection.SendRecv;
        await peer.OfferAsync();
        Assert.True(call.Video.State.CanReceive);
        await SendUntilAsync(() => pictures.Count >= 3, (sending.OutboundVideo!, 3));
        Assert.Equal([3], pictures.Marks);
        Assert.True(pictures.FirstWasDiscontinuity);
        Assert.Equal(0, call.Video.Statistics.Inbound.FreezeCount);

        // The peer stops receiving: a write is taken and only the newest is kept.
        camera.Direction = SdpMediaDirection.SendOnly;
        await peer.OfferAsync();
        Assert.False(call.Video.State.CanSend);
        Assert.NotEqual(VideoPause.None, call.Video.State.SendPause);
        Assert.True(call.Video.State.CanReceive);
        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].Active == false);
        Assert.True(call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(8)));
        Assert.True(call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(9)));
        long keyFrames = call.Video.Statistics.Outbound.Encodings[0].KeyFrames;

        camera.Direction = SdpMediaDirection.SendRecv;
        await peer.OfferAsync();
        Assert.True(call.Video.State.CanSend);
        await UntilAsync(() => seen.Marks.Contains((byte)9));
        Assert.DoesNotContain((byte)8, seen.Marks);
        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].KeyFrames == keyFrames + 1);
    }

    [Fact]
    public async Task SecondAudioAndThirdVideoSections_AreInactive()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver sharedSound = peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcTransceiver screen = peer.AddScreen();
        WebRtcTransceiver third = peer.AddVideo();
        await peer.OfferAsync(Options(new FakeVideoCodecs()));

        Assert.Equal("sendrecv", peer.Answered(microphone));
        Assert.Equal("inactive", peer.Answered(sharedSound));
        Assert.Equal("sendrecv", peer.Answered(camera));
        Assert.Equal("sendrecv", peer.Answered(screen));
        Assert.Equal("inactive", peer.Answered(third));
    }

    [Fact]
    public async Task AStoppedSections_RoleGoesToTheNewSectionOfTheSameOffer()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver first = peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();

        // The camera section is stopped, and its place taken by audio, as Chrome does it.
        camera.Stop();
        await peer.OfferAsync();
        Assert.Equal(CallMediaKinds.Audio, call.Media);

        // The microphone is stopped and another added in one offer: the new one is the caller's voice.
        first.Stop();
        WebRtcTransceiver second = peer.AddAudio();
        await peer.OfferAsync();
        Assert.Equal("sendrecv", peer.Answered(second));
        Assert.True(call.Audio.State.CanReceive);
        await using var voice = new Voice(call);
        AudioPipelineSource source = new(peer.StartAudio(second, new Counting()));
        await TickUntilAsync(() => voice.Count >= 5, source.Write);
    }

    [Fact]
    public async Task ARefusedCamera_LeavesTheScreenTheScreen_AndItsRoleFreeAfterTheExchange()
    {
        await using var peer = new BrowserPeer();
        peer.AddAudio();
        WebRtcTransceiver refused = peer.AddVideo();
        refused.SetCodecPreferences([BrowserPeer.H264]);
        WebRtcTransceiver screen = peer.AddScreen();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();
        Assert.Null(peer.Answered(refused));
        Assert.False(call.Video.State.CanReceive);
        Assert.True(call.Screen.State.CanReceive);
        await using var shared = new WebRtcCallVideoTests.Pictures(call.Screen);
        VideoPipeline sendingScreen = peer.SendVideo(screen);
        await SendUntilAsync(() => shared.Count >= 2, (sendingScreen.OutboundVideo!, 4));

        WebRtcTransceiver camera = peer.AddVideo();
        await peer.OfferAsync();
        Assert.True(call.Video.State.CanReceive);
        await using var seen = new WebRtcCallVideoTests.Pictures(call.Video);
        VideoPipeline sendingCamera = peer.SendVideo(camera);
        await SendUntilAsync(() => seen.Count >= 2, (sendingCamera.OutboundVideo!, 5));
        Assert.Equal([5], seen.Marks);
        Assert.Equal([4], shared.Marks);
    }

    [Fact]
    public async Task ASectionThatReplacesAStoppedCamera_IsTheCamera_AndCountersDoNotGoBack()
    {
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer();
        peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        await using var pictures = new WebRtcCallVideoTests.Pictures(call.Video);
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        VideoPipeline sending = peer.SendVideo(camera);
        await SendUntilAsync(() => pictures.Count >= 5 && seen.Marks.Length >= 5, (sending.OutboundVideo!, 2), (call.Video.Outbound, 1));
        long received = call.Video.Statistics.Inbound.Frames;
        long encoded = call.Video.Statistics.Outbound.Encodings[0].Frames;

        camera.Stop();
        await peer.OfferAsync();
        Assert.True(call.Video.Statistics.Inbound.Frames >= received);
        Assert.True(call.Video.Statistics.Outbound.Encodings[0].Frames >= encoded);

        WebRtcTransceiver next = peer.AddVideo();
        await peer.OfferAsync();
        Assert.True(call.Video.State.CanReceive);
        VideoPipeline again = peer.SendVideo(next);
        int before = pictures.Count;
        await SendUntilAsync(() => pictures.Count >= before + 5, (again.OutboundVideo!, 3), (call.Video.Outbound, 1));
        Assert.True(call.Video.Statistics.Inbound.Frames > received);
        Assert.True(call.Video.Statistics.Outbound.Encodings[0].Frames > encoded);
    }

    [Fact]
    public async Task RenegotiationBeforeTheCallIsConnected_AppliesWhenItConnects()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<DtlsRole, ISecureHandshake> real = BouncyCastleDtlsSrtpHandshake.ForCalls();
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer();
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options(codecs) with { Dtls = role => new HeldHandshake(real(role), gate.Task) });
        WebRtcTransceiver camera = peer.AddVideo();
        await peer.OfferAsync();
        Assert.NotEqual(CallState.Connected, call.State);
        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, call.Media);
        Assert.True(call.Video.State.CanReceive);
        Assert.NotEqual(VideoPause.None, call.Video.State.SendPause);
        Assert.Equal(0, codecs.DecodersMade);
        call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(7));

        gate.SetResult();
        await peer.ConnectedAsync();
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        await using var pictures = new WebRtcCallVideoTests.Pictures(call.Video);
        VideoPipeline sending = peer.SendVideo(camera);
        await SendUntilAsync(() => pictures.Count >= 2 && seen.Marks.Length >= 1, (sending.OutboundVideo!, 6));
        Assert.Equal(7, seen.Marks[0]);
    }

    [Fact]
    public async Task ClosingAsARenegotiationStartsPipelines_DisposesEveryCodecAndFrame()
    {
        for (int round = 0; round < 10; round++)
        {
            var codecs = new FakeVideoCodecs();
            var peer = new BrowserPeer();
            await using (peer)
            {
                peer.AddAudio();
                WebRtcCall call = await peer.OfferAsync(Options(codecs));
                await peer.ConnectedAsync();
                call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(1));
                peer.AddVideo();
                WebRtcLocalOffer offer = await peer.Connection.CreateOfferAsync();
                Task renegotiation = Task.Run(() => call.RenegotiateAsync(new WebRtcCallDescription { Sdp = offer.Description.Sdp }));
                await Task.Delay(round);
                await call.HangUpAsync();
                try
                {
                    await renegotiation.WaitAsync(Timeout);
                }
                catch (Exception ex) when (ex is CallException or ObjectDisposedException)
                {
                    // The call ended first, before the renegotiation or during it.
                }
            }

            await UntilAsync(() => codecs.EncodersMade == codecs.EncodersDisposed &&
                codecs.DecodersMade == codecs.DecodersDisposed && codecs.FramesRented == codecs.FramesReturned);
        }
    }

    [Fact]
    public async Task VideoSectionsWithoutFrames_HaveNoPacketOfAnyKind()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver microphone = peer.AddAudio();
        peer.AddVideo();
        peer.AddScreen();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();

        // Long enough for the bandwidth estimator to have probed, which it does as media starts.
        AudioFormat format = call.Audio.Outbound!.PreferredFormat!.Value;
        byte[] silence = new byte[320];
        await TickUntilAsync(
            () => microphone.Receiver.Statistics.PacketsReceived >= 100,
            () => call.Audio.Outbound.TryWrite(new AudioFrame { Data = silence, Format = format, SamplesPerChannel = silence.Length / 2 }));

        RtpTransportStatistics received = peer.Connection.Transport.Statistics;
        Assert.Equal(0, received.PaddingPacketsReceived);
        Assert.InRange(received.ReceivedRtpPackets, 100, microphone.Receiver.Statistics.PacketsReceived);
    }

    /// <summary>
    /// The route's methods run under the video's lock and take the pipelines' and the channel's: writes, statistics, keyframe
    /// requests and state reads, from their own threads, while exchanges stop and start both directions.
    /// </summary>
    [Fact]
    public async Task WritesStatisticsKeyFrameRequestsAndExchanges_AtOnce_DoNotDeadlock()
    {
        await using var peer = new BrowserPeer();
        peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();
        await using var pictures = new WebRtcCallVideoTests.Pictures(call.Video);
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        VideoPipeline sending = peer.SendVideo(camera);
        await SendUntilAsync(() => pictures.Count >= 2 && seen.Marks.Length >= 2, (sending.OutboundVideo!, 2), (call.Video.Outbound, 1));

        using var stop = new CancellationTokenSource();
        VideoFrame picture = WebRtcCallVideoTests.Picture(1);
        Task Busy(Action action) => Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    action();
                    Thread.Yield();
                }
            },
            TaskCreationOptions.LongRunning);
        Task[] busy =
        [
            Busy(() => call.Video.Outbound.TryWrite(picture)),
            Busy(() => _ = call.Video.Statistics),
            Busy(() => call.Video.RequestKeyFrame()),
            Busy(() => _ = (call.Video.State, call.Statistics))
        ];
        SdpMediaDirection[] directions = [SdpMediaDirection.SendOnly, SdpMediaDirection.RecvOnly, SdpMediaDirection.Inactive, SdpMediaDirection.SendRecv];
        for (int round = 0; round < 12; round++)
        {
            camera.Direction = directions[round % directions.Length];
            await peer.OfferAsync().WaitAsync(Timeout);
        }

        await stop.CancelAsync();
        await Task.WhenAll(busy).WaitAsync(Timeout);
        int before = seen.Marks.Length;
        await SendUntilAsync(() => seen.Marks.Length >= before + 2, (call.Video.Outbound, 1));
    }

    private static Task SendUntilAsync(Func<bool> done, params (IVideoFrameSink Sink, byte Mark)[] sources)
    {
        VideoFrame[] pictures = [.. sources.Select(source => WebRtcCallVideoTests.Picture(source.Mark))];
        return TickUntilAsync(done, () =>
        {
            for (int i = 0; i < sources.Length; i++)
            {
                sources[i].Sink.TryWrite(pictures[i]);
            }
        });
    }

    private static async Task TickUntilAsync(Func<bool> done, Action tick)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!done())
        {
            Assert.True(clock.Elapsed < Timeout, "The media did not arrive.");
            tick();
            await timer.WaitForNextTickAsync();
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold.");
            await Task.Delay(20);
        }
    }

    private sealed class AudioPipelineSource(HPD.Audio.Rtp.AudioPipeline pipeline)
    {
        private readonly byte[] silence = new byte[320];

        public void Write()
        {
            AudioFormat format = pipeline.OutboundAudio!.PreferredFormat!.Value;
            pipeline.OutboundAudio.TryWrite(new AudioFrame { Data = silence, Format = format, SamplesPerChannel = silence.Length / 2 });
        }
    }

    private sealed class Counting : IAudioFrameViewSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public bool TryWrite(in AudioFrameView frame)
        {
            Interlocked.Increment(ref count);
            return true;
        }
    }

    // Counts the frames call.Audio delivers.
    private sealed class Voice : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task reading;
        private int count;

        public Voice(Call call) => reading = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                AudioReadResult result = await call.Audio.Inbound!.ReadAsync(stop.Token);
                if (!result.HasFrame)
                {
                    return;
                }

                Interlocked.Increment(ref count);
            }
        });

        public int Count => Volatile.Read(ref count);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                await reading;
            }
            catch (OperationCanceledException)
            {
            }

            stop.Dispose();
        }
    }

    private sealed class HeldHandshake(ISecureHandshake inner, Task release) : ISecureHandshake
    {
        public async ValueTask<SecureHandshakeResult> HandshakeAsync(
            IDatagramPath path,
            LocalCertificate localCertificate,
            SecureHandshakeOptions options,
            CancellationToken cancellationToken = default)
        {
            await release.WaitAsync(cancellationToken);
            return await inner.HandshakeAsync(path, localCertificate, options, cancellationToken);
        }
    }
}
