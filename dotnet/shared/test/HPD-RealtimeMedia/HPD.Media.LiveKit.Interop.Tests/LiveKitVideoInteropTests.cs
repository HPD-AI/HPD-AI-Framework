#nullable enable

using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Calls.Rtp;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Camera and screen of LiveKit calls through a real SFU (design V-S6 section 4.2), with VP8: a hosted application with
/// <c>LiveKitCallOptions.Video</c>, and as the participant HPD's own room client with video pipelines on its tracks.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitVideoInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const byte CameraLuma = 60;
    private const byte ScreenLuma = 180;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstPicture = TimeSpan.FromSeconds(2);

    [DockerFact]
    public async Task ParticipantsCameraAndScreen_ArriveOnTheCall_AndAPauseStopsAndRestartsThem()
    {
        string room = "hpd-video-" + Guid.NewGuid().ToString("N")[..8];
        using IHost host = await StartAgentAsync(room);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        await using var camera = new Reader(call.Video);
        await using var screen = new Reader(call.Screen);

        var clock = Stopwatch.StartNew();
        await using Source sendingCamera = await Source.StartAsync(alice, LiveKitTrackSource.Camera, CameraLuma);
        await UntilAsync(() => camera.Count > 0, "The camera did not arrive.");
        TimeSpan first = clock.Elapsed;
        output.WriteLine($"first camera picture {first.TotalMilliseconds:F0} ms after publishing");
        Assert.True(first < FirstPicture, $"The first picture took {first}.");

        clock.Restart();
        await using Source sendingScreen = await Source.StartAsync(alice, LiveKitTrackSource.ScreenShare, ScreenLuma);
        await UntilAsync(() => screen.Count > 0, "The screen did not arrive.");
        Assert.True(clock.Elapsed < FirstPicture, $"The first screen picture took {clock.Elapsed}.");
        Assert.InRange(camera.Luma, CameraLuma - 8, CameraLuma + 8);
        Assert.InRange(screen.Luma, ScreenLuma - 8, ScreenLuma + 8);

        // Paused by the receive request: the server sends nothing more; resumed, it goes on.
        call.Video.ReceiveRequest = new VideoReceiveRequest { IsPaused = true };
        await Task.Delay(TimeSpan.FromSeconds(1));
        long received = call.Video.Statistics.Inbound.Frames;
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(received, call.Video.Statistics.Inbound.Frames);

        int before = camera.Count;
        clock.Restart();
        call.Video.ReceiveRequest = new VideoReceiveRequest();
        await UntilAsync(() => camera.Count > before + 5, "The camera did not resume.");
        output.WriteLine($"camera resumed after {clock.Elapsed.TotalMilliseconds:F0} ms");
        await host.StopAsync();
    }

    /// <summary>
    /// A LiveKit server names each subscribed track's RTCP source (CNAME) by participant and track, and by participant and
    /// stream only in a room with <c>sync_streams</c> (livekit <c>pkg/rtc/subscribedtrack.go</c>). The call's capture
    /// timeline puts the sources of one CNAME on a line, so voice and picture share it in such a room.
    /// </summary>
    [DockerFact]
    public async Task VoiceAndCamera_HaveCaptureTimesOnOneLine_InARoomWithSyncStreams()
    {
        string room = "hpd-video-" + Guid.NewGuid().ToString("N")[..8];
        using (var client = new LiveKitServerClient(new LiveKitServerOptions
        {
            Url = server.Url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret
        }))
        {
            await client.CreateRoomAsync(new LiveKitCreateRoom { Name = room, SyncStreams = true });
        }

        using IHost host = await StartAgentAsync(room);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        await using var camera = new Reader(call.Video);
        TimeSpan? voice = null;
        using var stop = new CancellationTokenSource();
        Task listening = Task.Run(async () =>
        {
            await foreach (AudioFrame frame in call.Audio.ReadAsync(stop.Token))
            {
                voice = frame.CaptureTime ?? voice;
            }
        });

        LiveKitLocalTrack mic = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "alice-mic", Name = "alice", StreamId = "av" });
        await using AudioPipeline speaking = InteropAudio.StartPipeline(mic.Transceiver, null);
        await using Source sending = await Source.StartAsync(alice, LiveKitTrackSource.Camera, CameraLuma, "av");
        Task tone = InteropAudio.StreamToneAsync(speaking.OutboundAudio!, 600, 50 * 25);

        await UntilAsync(() => voice is not null && camera.CaptureTime is not null, "Voice and camera have no capture times.");
        TimeSpan apart = (voice!.Value - camera.CaptureTime!.Value).Duration();
        output.WriteLine($"capture times of voice and camera {apart.TotalMilliseconds:F0} ms apart");
        Assert.True(apart < TimeSpan.FromSeconds(1), $"Voice and camera are {apart} apart.");

        await stop.CancelAsync();
        await listening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await host.StopAsync();
    }

    [DockerFact]
    public async Task TheCallsPicture_ArrivesAtTheParticipant_WithTheVoicesStream()
    {
        string room = "hpd-video-" + Guid.NewGuid().ToString("N")[..8];
        using IHost host = await StartAgentAsync(room);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        await alice.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:alice", Timeout);
        Assert.DoesNotContain(alice.Room.RemoteTracks, t => t.Kind == LiveKitTrackType.Video);

        using var stop = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        Task writing = WriteAsync(call.Video.Outbound, CameraLuma, stop.Token);
        LiveKitRemoteTrack track = (await alice.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(e => e.Track.Kind == LiveKitTrackType.Video, Timeout)).Track;
        var seen = new Sink();
        await using VideoPipeline receiving = VideoPipeline.Start(new VideoPipelineOptions
        {
            Receiver = track.Transceiver.Receiver,
            MediaMap = Map(track.Transceiver),
            Codecs = RealtimeMediaDefaults.Video.Codecs,
            InboundSink = seen
        });
        await alice.Room.SetTrackSettingsAsync(track.TrackSid, new LiveKitTrackSettings());
        await UntilAsync(() => seen.Count > 0, "The call's picture did not arrive.");
        output.WriteLine($"first picture of the call {clock.Elapsed.TotalMilliseconds:F0} ms after the first frame written");
        Assert.True(clock.Elapsed < FirstPicture, $"The first picture took {clock.Elapsed}.");
        Assert.InRange(seen.Luma, CameraLuma - 8, CameraLuma + 8);
        Assert.Equal(LiveKitTrackSource.Camera, track.Info.Source);
        Assert.Equal("hpd:alice", track.Info.Name);
        Assert.Equal((640, 360), (track.Info.Width, track.Info.Height));

        await stop.CancelAsync();
        await writing;
        await host.StopAsync();
    }

    private Task<InteropParticipant> JoinUserAsync(string room, string identity) =>
        InteropParticipant.JoinAsync(server, room, identity, output, options =>
        {
            var agent = new LiveKitTrackSubscription { Participants = p => p.Kind == LiveKitParticipantKind.Agent };
            return options with
            {
                PeerConnection = options.PeerConnection with
                {
                    FormatRules = options.PeerConnection.FormatRules.With(VideoSdpFormatRules.Default),
                    Codecs = new RtpCodecCapabilities
                    {
                        Audio = InteropParticipant.OpusOnly,
                        Video = LiveKitMedia.VideoCapabilities(RealtimeMediaDefaults.Video)
                    }
                },
                Subscriptions = new LiveKitSubscriptions { Audio = agent, Video = agent }
            };
        });

    private async Task<IHost> StartAgentAsync(string room)
    {
        var log = new EventCapture(line => output.WriteLine($"agent {line}"));
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(log);
        builder.Services.AddCalls<Waiting>().AddLiveKit(_ => new LiveKitOptions
        {
            Url = server.Url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret,
            Rooms = [room],
            Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback, Video = RealtimeMediaDefaults.Video }
        });
        IHost host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private static async Task<LiveKitCall> CallAsync(IHost host, string room, string identity)
    {
        CallHost calls = host.Services.GetRequiredService<CallHost>();
        Call? call = null;
        await UntilAsync(() => calls.TryGetCall($"lk:{room}:{identity}", out call), "No call.");
        return (LiveKitCall)call!;
    }

    private static HPD.Video.Pipeline.RtpVideoMediaMap Map(WebRtcTransceiver transceiver)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        return RtpVideoChannel.CreateMediaMap(
            negotiated.LocalSection, negotiated.RemoteSection, negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
            negotiated.Direction, transceiver.Mid, negotiated.Generation)!;
    }

    private static async Task WriteAsync(IVideoFrameSink sink, byte luma, CancellationToken cancellationToken)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 360 };
        byte[] data = new byte[format.ByteLength];
        data.AsSpan().Fill(128);
        data.AsSpan(0, 640 * 360).Fill(luma);
        VideoFrame picture = VideoFrame.CreateContiguous(format, data);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            do
            {
                sink.TryWrite(picture);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string because)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, because);
            await Task.Delay(10);
        }
    }

    /// <summary>Keeps the call open.</summary>
    private sealed class Waiting : ICallHandler
    {
        public Task HandleAsync(Call call, CancellationToken cancellationToken) => call.WaitForEndAsync(cancellationToken);
    }

    // A published camera or screen of the participant.
    private sealed class Source : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private VideoPipeline pipeline = null!;
        private Task writing = Task.CompletedTask;

        public static async Task<Source> StartAsync(InteropParticipant participant, LiveKitTrackSource source, byte luma, string? stream = null)
        {
            LiveKitLocalTrack track = await participant.Room.PublishTrackAsync(new LiveKitVideoTrackOptions
            {
                Cid = participant.Identity + "-" + source,
                Source = source,
                StreamId = stream,
                Width = 640,
                Height = 360
            });
            var sending = new Source();
            sending.pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = track.Transceiver.Sender,
                MediaMap = Map(track.Transceiver),
                Codecs = RealtimeMediaDefaults.Video.Codecs
            });
            sending.writing = WriteAsync(sending.pipeline.OutboundVideo!, luma, sending.stop.Token);
            return sending;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing;
            await pipeline.DisposeAsync();
        }
    }

    private sealed class Sink : IOwnedVideoFrameSink
    {
        private int count;
        private volatile byte luma;

        public int Count => Volatile.Read(ref count);

        public byte Luma => luma;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            using (frame)
            {
                luma = frame.Frame.Y.Data.Span[0];
                Interlocked.Increment(ref count);
            }

            return true;
        }
    }

    // Reads one video of the call until disposed.
    private sealed class Reader : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Sink sink = new();
        private readonly Task reading;

        public Reader(CallVideo video) => reading = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in video.ReadAsync(stop.Token))
            {
                CaptureTime = frame.Frame.CaptureTime ?? CaptureTime;
                sink.TryWrite(frame);
            }
        });

        public int Count => sink.Count;

        public int Luma => sink.Luma;

        public TimeSpan? CaptureTime { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
