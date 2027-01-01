using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.Calls.LiveKit;
using HPD.Calls.WebRTC;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// <see cref="CallBridge"/> between a browser-like call and a participant of a LiveKit room (V-S8 design 7, rows 6 and 8): the
/// "browser" is a <see cref="WebRtcCall"/> that offers, answered by the application's call, which is bridged to the room's.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitBridgeInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const int BrowserVoice = 600;
    private const int BrowserSound = 1000;
    private const int RoomVoice = 440;
    private const int RoomSound = 700;

    // What a source's picture and voice change to at one moment, to see how far apart a viewer places the two.
    private const int Changed = 3100;
    private const byte Dark = 60;
    private const byte Bright = 180;

    // Four sources, their bridge and their viewers run in one process: pictures of this size leave the machine time for all.
    private const int Wide = 640;
    private const int High = 360;

    private static WebRtcCallOptions Browser() => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        // Full size from the first picture: a picture that grew would be published to the room anew.
        Video = RealtimeMediaDefaults.Video with
        {
            Send = RealtimeMediaDefaults.Video.Send with { Degradation = VideoDegradationPreference.MaintainResolution },
            ScreenSend = RealtimeMediaDefaults.Video.ScreenSend with { Degradation = VideoDegradationPreference.MaintainResolution }
        }
    };

    [DockerFact]
    public async Task BrowserAndRoom_AllFourMediaCross_AndASmallerViewerPublishesNothingAnew()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output);
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output, screenSound: true);
        LiveKitCall room = await agent.CallAsync("alice");
        await using WebRtcCall browser = await WebRtcCall.OfferAsync(Browser());
        await using WebRtcCall answered = await WebRtcCall.AnswerAsync(browser.LocalDescription, Browser());
        await browser.AcceptAnswerAsync(answered.LocalDescription);
        await Task.WhenAll(browser.WaitForConnectedAsync(), answered.WaitForConnectedAsync()).WaitAsync(InteropVideo.Timeout);

        using var stop = new CancellationTokenSource();
        var browserVoice = new Heard();
        var browserSound = new PcmCapture();
        var browserCamera = new InteropVideo.Sink();
        var browserScreen = new InteropVideo.Sink();
        Task[] reading =
        [
            ReadAsync(browser.Audio, browserVoice, stop.Token),
            ReadAsync(browser.ScreenAudio, browserSound, stop.Token),
            ReadAsync(browser.Video, browserCamera, stop.Token),
            ReadAsync(browser.Screen, browserScreen, stop.Token)
        ];
        await using CallBridge bridge = CallBridge.Start(answered, room);

        // The browser talks, shows its camera and shares its screen with sound.
        var camera = new InteropVideo.Counted(browser.Video.Outbound);
        var screen = new InteropVideo.Counted(browser.Screen.Outbound);
        VideoFrame[] browserPictures = InteropVideo.Moving(Wide, High);
        VideoFrame[] roomPictures = InteropVideo.Moving(Wide, High);
        Task filming = InteropVideo.WriteAsync(camera, browserPictures, stop.Token);
        Task showing = InteropVideo.WriteAsync(screen, InteropVideo.Moving(Wide, High), stop.Token);
        await using var speaking = new Voice(browser.Audio.Outbound, BrowserVoice);
        Task playing = InteropAudio.StreamToneAsync(browser.ScreenAudio.Outbound, BrowserSound, int.MaxValue, stop.Token);

        // So does the participant.
        LiveKitLocalTrack microphone = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "alice-mic", Name = "alice", StreamId = "av" });
        await using AudioPipeline sayingRoom = InteropAudio.StartPipeline(microphone.Transceiver, null);
        await using var roomSpeaking = new Voice(sayingRoom.OutboundAudio!, RoomVoice);
        await using InteropVideo.Source roomCamera = await InteropVideo.Source.StartAsync(alice, LiveKitTrackSource.Camera, roomPictures, "av");
        await using InteropVideo.Source roomScreen = await InteropVideo.Source.StartAsync(alice, LiveKitTrackSource.ScreenShare, InteropVideo.Moving(Wide, High), "shared");
        LiveKitLocalTrack music = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions
        {
            Cid = "alice-screen-sound",
            Name = "alice",
            Source = LiveKitTrackSource.ScreenShareAudio,
            StreamId = "shared"
        });
        await using AudioPipeline sounding = InteropAudio.StartPipeline(music.Transceiver, null);
        Task roomPlaying = InteropAudio.StreamToneAsync(sounding.OutboundAudio!, RoomSound, int.MaxValue, stop.Token);

        // What the room gets of the browser.
        var roomHeard = new Heard();
        // The LiveKit server names each forwarded track with its own CNAME, and a timeline of HPD places one name only (a
        // browser groups by the stream instead). So this viewer has a timeline for the voice and one for the camera, started
        // together: both read the reports of the same clock, the server's.
        var voiceTimeline = new RtpCaptureTimeline();
        var pictureTimeline = new RtpCaptureTimeline();
        voiceTimeline.Connected();
        pictureTimeline.Connected();
        var roomHeardSound = new PcmCapture();
        LiveKitRemoteTrack voiceTrack = await SubscribedAsync(alice, LiveKitTrackSource.Microphone);
        await using AudioPipeline hearing = InteropAudio.StartPipeline(voiceTrack.Transceiver, roomHeard, voiceTimeline);
        LiveKitRemoteTrack soundTrack = await SubscribedAsync(alice, LiveKitTrackSource.ScreenShareAudio);
        await using AudioPipeline hearingSound = InteropAudio.StartPipeline(soundTrack.Transceiver, roomHeardSound);
        LiveKitRemoteTrack cameraTrack = await SubscribedAsync(alice, LiveKitTrackSource.Camera);
        var seenCamera = new InteropVideo.Sink();
        await using VideoPipeline watchingCamera = await WatchAsync(alice, cameraTrack, seenCamera, pictureTimeline);
        LiveKitRemoteTrack screenTrack = await SubscribedAsync(alice, LiveKitTrackSource.ScreenShare);
        var seenScreen = new InteropVideo.Sink();
        await using VideoPipeline watchingScreen = await WatchAsync(alice, screenTrack, seenScreen);

        await InteropVideo.UntilAsync(
            () => seenCamera.Width == Wide && seenScreen.Width == Wide && browserCamera.Count > 50 && browserScreen.Count > 50
                && browserVoice.Capture.Samples().Length > 96000 && browserSound.Samples().Length > 96000
                && roomHeard.Capture.Samples().Length > 96000 && roomHeardSound.Samples().Length > 96000,
            $"Not everything arrived: room camera {seenCamera.Count}, screen {seenScreen.Count}; browser camera {browserCamera.Count}, screen {browserScreen.Count}.");
        Assert.True(Level(roomHeard.Capture, BrowserVoice) > 3000, $"The browser's voice: {Level(roomHeard.Capture, BrowserVoice):F0}");
        Assert.True(Level(roomHeardSound, BrowserSound) > 3000, $"The browser's screen sound: {Level(roomHeardSound, BrowserSound):F0}");
        Assert.True(Level(browserVoice.Capture, RoomVoice) > 3000, $"The room's voice: {Level(browserVoice.Capture, RoomVoice):F0}");
        Assert.True(Level(browserSound, RoomSound) > 3000, $"The room's screen sound: {Level(browserSound, RoomSound):F0}");
        Assert.True(Level(roomHeard.Capture, BrowserSound) < 500 && Level(browserVoice.Capture, RoomSound) < 500, "Screen sound is in the voice.");
        output.WriteLine($"load {Load()}");

        // Ten seconds of pictures, each way.
        await Task.Delay(TimeSpan.FromSeconds(3));
        long from = Stopwatch.GetTimestamp();
        // "Of pictures": of those HPD encoded for the viewer, in the largest size it sends, which is the size the viewer asked.
        (InteropVideo.Sink Sink, CallVideo Sent, string What)[] viewers =
        [
            (seenCamera, room.Video, "camera at the room"),
            (seenScreen, room.Screen, "screen at the room"),
            (browserCamera, answered.Video, "camera at the browser"),
            (browserScreen, answered.Screen, "screen at the browser")
        ];
        (int Seen, long Encoded)[] before = [.. viewers.Select(viewer => (viewer.Sink.Count, Largest(viewer.Sent)))];
        (int, int, int, int) written = (camera.Count, screen.Count, roomCamera.Written, roomScreen.Written);
        await Task.Delay(TimeSpan.FromSeconds(10));
        output.WriteLine(
            $"written at the sources: {camera.Count - written.Item1}, {screen.Count - written.Item2}, "
            + $"{roomCamera.Written - written.Item3}, {roomScreen.Written - written.Item4}");
        long to = Stopwatch.GetTimestamp();
        var missing = new List<string>();
        for (int i = 0; i < viewers.Length; i++)
        {
            int got = viewers[i].Sink.Count - before[i].Seen;
            long encoded = Largest(viewers[i].Sent) - before[i].Encoded;
            TimeSpan gap = viewers[i].Sink.LongestGap(from, to);
            output.WriteLine($"{viewers[i].What}: {got} pictures in 10 s of {encoded} encoded ({100.0 * got / encoded:F1} %), longest gap {gap.TotalMilliseconds:F0} ms");
            if (encoded < 150 || got < 0.95 * encoded || gap > TimeSpan.FromMilliseconds(500))
            {
                missing.Add($"{viewers[i].What}: {got} of {encoded} pictures, gap {gap.TotalMilliseconds:F0} ms");
            }
        }

        CallBridgeStatistics counted = bridge.Statistics;
        output.WriteLine(
            $"bridge, browser to room: {counted.FirstToSecond.Camera.Frames}/{counted.FirstToSecond.Screen.Frames} handed, "
            + $"{counted.FirstToSecond.Camera.DroppedFrames}/{counted.FirstToSecond.Screen.DroppedFrames} dropped; room to browser: "
            + $"{counted.SecondToFirst.Camera.Frames}/{counted.SecondToFirst.Screen.Frames} handed, {counted.SecondToFirst.Camera.DroppedFrames}/{counted.SecondToFirst.Screen.DroppedFrames} dropped");
        output.WriteLine(
            $"encoded since the start: browser {Largest(browser.Video)}/{Largest(browser.Screen)}, to the room {Largest(room.Video)}/{Largest(room.Screen)}, "
            + $"to the browser {Largest(answered.Video)}/{Largest(answered.Screen)}; load {Load()}");
        Assert.True(missing.Count == 0, string.Join("; ", missing));

        // Picture and voice change at once at each source; each viewer places the two by their capture times.
        foreach ((VideoFrame[] pictures, Voice voice, Heard heard, InteropVideo.Sink seen, string what) in new[]
        {
            (browserPictures, speaking, roomHeard, seenCamera, "at the room"),
            (roomPictures, roomSpeaking, browserVoice, browserCamera, "at the browser")
        })
        {
            VideoFrame[] moving = [.. pictures];
            Array.Fill(pictures, Plain(Dark));
            await Task.Delay(TimeSpan.FromSeconds(1));
            long changed = Stopwatch.GetTimestamp();
            Array.Fill(pictures, Plain(Bright));
            voice.Change(Changed);
            InteropVideo.Arrived? Turned() => seen.All.Where(one => one.At > changed && one.Luma > (Dark + Bright) / 2)
                .Select(one => (InteropVideo.Arrived?)one).FirstOrDefault();
            await InteropVideo.UntilAsync(() => heard.Turned is not null && Turned() is not null, $"The change did not arrive {what}.");
            Assert.True(
                Turned()!.Value.CaptureTime is not null,
                $"{what}: {seen.All.Count(one => one.CaptureTime is not null)} of {seen.All.Count} pictures have a capture time; voice {heard.Turned}.");
            TimeSpan apart = Turned()!.Value.CaptureTime!.Value - heard.Turned!.Value;
            output.WriteLine($"lip sync {what}: the picture {apart.TotalMilliseconds:F0} ms after its voice");
            Assert.True(apart.Duration() <= TimeSpan.FromMilliseconds(80), $"Voice and picture are {apart} apart {what}.");
            moving.CopyTo(pictures, 0);
        }

        // The viewer shrinks the camera for 20 s and enlarges it again: the browser sends less, and the track stays.
        var following = Stopwatch.StartNew();
        await alice.Room.SetTrackSettingsAsync(cameraTrack.TrackSid, new LiveKitTrackSettings { MaxWidth = Wide / 2, MaxHeight = High / 2 });
        // The LiveKit server waits about five seconds before it tells a publisher to stop a size (a viewer may enlarge again).
        // That wait is the server's, so the two seconds of row 8 are measured from the room's sender stopping the size.
        await InteropVideo.UntilAsync(() => room.Video.Statistics.Outbound.Encodings.Count(one => one.Active) == 1, "The server asked for no fewer sizes.");
        TimeSpan told = following.Elapsed;
        await InteropVideo.UntilAsync(() => Width(browser.Video) is > 0 and <= Wide / 2, $"The browser kept sending {Width(browser.Video)} wide.");
        TimeSpan smaller = following.Elapsed;
        output.WriteLine(
            $"the room's sender stopped the large size after {told.TotalMilliseconds:F0} ms; the browser sends {Width(browser.Video)} wide "
            + $"{(smaller - told).TotalMilliseconds:F0} ms later, {smaller.TotalMilliseconds:F0} ms after the viewer asked");
        await Task.Delay(TimeSpan.FromSeconds(20));
        Assert.True(Width(browser.Video) <= Wide / 2, $"The browser went back to {Width(browser.Video)} wide while the viewer is small.");
        following.Restart();
        await alice.Room.SetTrackSettingsAsync(cameraTrack.TrackSid, new LiveKitTrackSettings { MaxWidth = Wide, MaxHeight = High });
        await InteropVideo.UntilAsync(() => Width(browser.Video) == Wide, $"The browser stayed at {Width(browser.Video)} wide.");
        TimeSpan full = following.Elapsed;
        await InteropVideo.UntilAsync(() => seenCamera.Width == Wide, "The viewer did not see full size again.");
        output.WriteLine($"back at full size after {full.TotalMilliseconds:F0} ms, seen after {following.Elapsed.TotalMilliseconds:F0} ms");
        Assert.True(smaller - told < TimeSpan.FromSeconds(2), $"The browser followed after {smaller - told}.");
        Assert.True(full < TimeSpan.FromSeconds(2), $"The browser was back at full size after {full}.");
        bool again = await alice.ArrivesAsync<LiveKitRemoteTrackSubscribedEvent>(
            e => e.Track.Info.Source == LiveKitTrackSource.Camera && e.Track.TrackSid != cameraTrack.TrackSid, TimeSpan.FromSeconds(2));
        Assert.False(again, "The camera was published again.");

        await stop.CancelAsync();
        await Task.WhenAll(filming, showing, playing, roomPlaying);
        foreach (Task task in reading)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
    }

    // Published, not gated (design 7): the processor time of one bridged 720p camera, sent to the room in one size and in three.
    [DockerFact]
    public Task ABridged720pCamera_InOneSize_CostsThisMuchProcessorTime() => MeasureAsync(1);

    [DockerFact]
    public Task ABridged720pCamera_InThreeSizes_CostsThisMuchProcessorTime() => MeasureAsync(3);

    private async Task MeasureAsync(int sizes)
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output, sizes: sizes);
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output);
        LiveKitCall room = await agent.CallAsync("alice");
        await using WebRtcCall browser = await WebRtcCall.OfferAsync(Browser());
        await using WebRtcCall answered = await WebRtcCall.AnswerAsync(browser.LocalDescription, Browser());
        await browser.AcceptAnswerAsync(answered.LocalDescription);
        await Task.WhenAll(browser.WaitForConnectedAsync(), answered.WaitForConnectedAsync()).WaitAsync(InteropVideo.Timeout);

        // A viewer that asks for the largest size and decodes nothing, so that the time is the sending's and the bridge's.
        async Task<double> CoresAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            using var process = Process.GetCurrentProcess();
            TimeSpan used = process.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(20));
            process.Refresh();
            return (process.TotalProcessorTime - used).TotalSeconds / clock.Elapsed.TotalSeconds;
        }

        double idle = await CoresAsync();
        await using CallBridge bridge = CallBridge.Start(answered, room);
        await using var camera = Writing.Start(browser.Video, InteropVideo.Moving(1280, 720));
        LiveKitRemoteTrack track = await SubscribedAsync(alice, LiveKitTrackSource.Camera);
        await alice.Room.SetTrackSettingsAsync(track.TrackSid, new LiveKitTrackSettings { MaxWidth = 1280, MaxHeight = 720 });
        await InteropVideo.UntilAsync(
            () => room.Video.Statistics.Outbound.Encodings.Count(encoding => encoding.Active) == sizes,
            $"Not {sizes} size(s): {room.Video.Statistics.Outbound.Encodings.Count(encoding => encoding.Active)}.");
        double bridged = await CoresAsync();
        long handed = bridge.Statistics.FirstToSecond.Camera.Frames;
        output.WriteLine($"load {Load()}; {sizes} size(s): {bridged - idle:F2} of a processor (the sender's encoding in this process included), idle {idle:F2}, {handed} pictures handed on");
    }

    // The pictures encoded in the largest size: a smaller size of a ladder comes first.
    private static long Largest(CallVideo video) => video.Statistics.Outbound.Encodings.MaxBy(encoding => encoding.Width)?.Frames ?? 0;

    private static int Width(CallVideo video) => video.Statistics.Outbound.Encodings.Count == 0 ? 0 : video.Statistics.Outbound.Encodings[0].Width;

    private static async Task<LiveKitRemoteTrack> SubscribedAsync(InteropParticipant participant, LiveKitTrackSource source) =>
        (await participant.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(e => e.Track.Info.Source == source, InteropVideo.Timeout)).Track;

    private static async Task<VideoPipeline> WatchAsync(InteropParticipant participant, LiveKitRemoteTrack track, InteropVideo.Sink sink, RtpCaptureTimeline? timeline = null)
    {
        await participant.Room.WaitForMediaConnectedAsync().WaitAsync(InteropVideo.Timeout);
        VideoPipeline pipeline = VideoPipeline.Start(new VideoPipelineOptions
        {
            Receiver = track.Transceiver.Receiver,
            MediaMap = InteropVideo.Map(track.Transceiver),
            Codecs = RealtimeMediaDefaults.Video.Codecs,
            InboundSink = sink,
            CaptureTimeline = timeline
        });
        await participant.Room.SetTrackSettingsAsync(track.TrackSid, new LiveKitTrackSettings());
        return pipeline;
    }

    private static async Task ReadAsync(CallAudio audio, PcmCapture capture, CancellationToken cancellationToken)
    {
        await foreach (AudioFrame frame in audio.ReadAsync(cancellationToken))
        {
            capture.TryWrite(new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel));
        }
    }

    private static async Task ReadAsync(CallAudio audio, Heard heard, CancellationToken cancellationToken)
    {
        await foreach (AudioFrame frame in audio.ReadAsync(cancellationToken))
        {
            heard.TryWrite(new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel, captureTime: frame.CaptureTime));
        }
    }

    private static VideoFrame Plain(byte luma)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = Wide, Height = High };
        byte[] data = new byte[format.ByteLength];
        data.AsSpan().Fill(128);
        data.AsSpan(0, Wide * High).Fill(luma);
        return VideoFrame.CreateContiguous(format, data);
    }

    // What was heard, and the capture time at which the changed tone began.
    private sealed class Heard : IAudioFrameViewSink
    {
        private TimeSpan? turned;

        public PcmCapture Capture { get; } = new();

        public TimeSpan? Turned
        {
            get
            {
                lock (Capture)
                {
                    return turned;
                }
            }
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            double cos = 0, sin = 0;
            int step = frame.Format.ChannelCount * 2;
            int count = frame.Data.Length / step;
            for (int i = 0; i < count; i++)
            {
                double sample = BinaryPrimitives.ReadInt16LittleEndian(frame.Data[(i * step)..]);
                cos += sample * Math.Cos(2 * Math.PI * Changed * i / frame.Format.SampleRate);
                sin += sample * Math.Sin(2 * Math.PI * Changed * i / frame.Format.SampleRate);
            }

            if (count > 0 && 2 * Math.Sqrt((cos * cos) + (sin * sin)) / count > 4000)
            {
                lock (Capture)
                {
                    turned ??= frame.CaptureTime;
                }
            }

            return Capture.TryWrite(frame);
        }
    }

    // A voice whose tone can be changed while it goes on.
    private sealed class Voice : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task writing;
        private volatile int hertz;

        public Voice(IAudioSink sink, int tone)
        {
            hertz = tone;
            AudioFormat format = sink.PreferredFormat!.Value;
            writing = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                int samples = format.SampleRate / 50;
                for (long first = 0; await timer.WaitForNextTickAsync(stop.Token); first += samples)
                {
                    byte[] pcm = new byte[samples * format.ChannelCount * 2];
                    for (int i = 0; i < samples * format.ChannelCount; i++)
                    {
                        double phase = 2 * Math.PI * hertz * (first + (i / format.ChannelCount)) / format.SampleRate;
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(phase) * 10000));
                    }

                    sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
                }
            });
        }

        public void Change(int tone) => hertz = tone;

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task ReadAsync(CallVideo video, InteropVideo.Sink sink, CancellationToken cancellationToken)
    {
        await foreach (OwnedVideoFrame frame in video.ReadAsync(cancellationToken))
        {
            sink.TryWrite(frame);
        }
    }

    // The amplitude of one frequency over the last second.
    private static double Level(PcmCapture capture, int hertz)
    {
        short[] samples = capture.Samples();
        double cos = 0, sin = 0;
        int count = Math.Min(48000, samples.Length);
        for (int i = samples.Length - count; i < samples.Length; i++)
        {
            cos += samples[i] * Math.Cos(2 * Math.PI * hertz * i / 48000.0);
            sin += samples[i] * Math.Sin(2 * Math.PI * hertz * i / 48000.0);
        }

        return count == 0 ? 0 : 2 * Math.Sqrt((cos * cos) + (sin * sin)) / count;
    }

    private static string NewRoom() => "bridge-" + Guid.NewGuid().ToString("N")[..12];

    private static string Load() => File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Split(' ')[0] : "?";
}
