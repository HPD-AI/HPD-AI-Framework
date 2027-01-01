#nullable enable

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Several sizes, the broadcast and recovery against a real SFU (design V-S6 section 9 rows 2, 3, 6 and 7): an agent publishes a
/// 1280x720 picture, and HPD's own room client watches it.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitGroupVideoInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private static readonly (int Width, int Height)[] Sizes = [(320, 180), (640, 360), (1280, 720)];

    [DockerFact]
    public async Task TheViewerAsksForEachSize_ItArrives_AndTheSizesNobodyWantsStop()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output);
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output);
        LiveKitCall call = await agent.CallAsync("alice");

        // The server reports the arrival of video only. With a voice beside it the estimate must survive the time nobody watches.
        using var hush = new CancellationTokenSource();
        Task voice = InteropAudio.StreamToneAsync(call.Audio.Outbound, 600, int.MaxValue, hush.Token);
        await using var picture = Writing.Start(call.Video, InteropVideo.Moving(1280, 720));
        await using InteropVideo.Viewer viewer = await InteropVideo.Viewer.WatchAsync(alice);
        await InteropVideo.UntilAsync(() => viewer.Seen.Width == 1280, "The largest size did not arrive.");
        output.WriteLine($"load {Load()}");

        foreach (int asked in new[] { 0, 1, 2, 1, 0, 2 })
        {
            (int width, int height) = Sizes[asked];
            var clock = Stopwatch.StartNew();
            await viewer.AskAsync(new LiveKitTrackSettings { MaxWidth = width, MaxHeight = height });
            await InteropVideo.UntilAsync(() => viewer.Seen.Width == width, $"{width}x{height} did not arrive.");
            TimeSpan arrived = clock.Elapsed;
            await InteropVideo.UntilAsync(() => Active(call) == asked + 1, $"Sizes above {width}x{height} did not stop, or those below it.");
            output.WriteLine($"asked {width}x{height}: arrived {arrived.TotalMilliseconds:F0} ms, {asked + 1} size(s) sent after {clock.Elapsed.TotalMilliseconds:F0} ms");
            Assert.True(arrived < TimeSpan.FromSeconds(2), $"{width}x{height} took {arrived}.");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Sizes above {width}x{height} stopped after {clock.Elapsed}.");
        }

        var stopping = Stopwatch.StartNew();
        await viewer.AskAsync(LiveKitTrackSettings.Off);
        await InteropVideo.UntilAsync(() => Active(call) == 0 && call.Video.State.SendPause == VideoPause.NotWatched, "Not every size stopped.");
        output.WriteLine($"nobody watching: every size stopped after {stopping.Elapsed.TotalMilliseconds:F0} ms");
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(10), $"The sizes stopped after {stopping.Elapsed}.");
        await Task.Delay(TimeSpan.FromSeconds(8));

        int before = viewer.Seen.Count;
        var back = Stopwatch.StartNew();
        await viewer.AskAsync(new LiveKitTrackSettings());
        await InteropVideo.UntilAsync(() => viewer.Seen.Count > before + 2, "The picture did not come back.");
        output.WriteLine($"asked again: a picture after {back.Elapsed.TotalMilliseconds:F0} ms");
        Assert.True(back.Elapsed < TimeSpan.FromSeconds(2), $"The picture took {back.Elapsed}.");
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
        await hush.CancelAsync();
        await voice;
    }

    // V-S8 sections 4.2 and 4.3: what the server makes of an ended picture, and what it says of the sizes watched.
    [DockerFact]
    public async Task TheViewersSizeIsThePeersRequest_AndAnEndedPictureIsMutedUntilTheNextOne()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output);
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output);
        LiveKitCall call = await agent.CallAsync("alice");
        using var hush = new CancellationTokenSource();
        Task voice = InteropAudio.StreamToneAsync(call.Audio.Outbound, 600, int.MaxValue, hush.Token);
        var picture = Writing.Start(call.Video, InteropVideo.Moving(1280, 720));
        await using InteropVideo.Viewer viewer = await InteropVideo.Viewer.WatchAsync(alice);
        await InteropVideo.UntilAsync(() => viewer.Seen.Width == 1280, "The largest size did not arrive.");
        output.WriteLine($"load {Load()}");

        foreach ((int width, int height) in new[] { (320, 180), (640, 360), (1280, 720), (320, 180) })
        {
            var clock = Stopwatch.StartNew();
            await viewer.AskAsync(new LiveKitTrackSettings { MaxWidth = width, MaxHeight = height });
            VideoReceiveRequest expected = width == 1280 ? VideoReceiveRequest.Full : new VideoReceiveRequest { MaxWidth = width, MaxHeight = height };
            await InteropVideo.UntilAsync(() => call.Video.State.PeerRequest == expected, $"The request never became {width}x{height}: {call.Video.State.PeerRequest}.");
            output.WriteLine($"asked {width}x{height}: peer request after {clock.Elapsed.TotalMilliseconds:F0} ms");
        }

        await viewer.AskAsync(new LiveKitTrackSettings());
        await InteropVideo.UntilAsync(() => call.Video.State.PeerRequest == VideoReceiveRequest.Full, "The limit stayed.");

        // Twice, the second time long enough for whatever the server does about a muted track.
        foreach (int seconds in new[] { 1, 8 })
        {
            await picture.DisposeAsync();
            var ending = Stopwatch.StartNew();
            call.Video.EndPicture();
            await alice.NextEventAsync<LiveKitRemoteTrackMutedEvent>(e => e.Track.Info.Muted);
            output.WriteLine($"ended: the viewer hears of the mute after {ending.Elapsed.TotalMilliseconds:F0} ms");
            Assert.True(ending.Elapsed < TimeSpan.FromSeconds(2), $"The mute took {ending.Elapsed}.");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            Assert.Equal(VideoPause.None, call.Video.State.SendPause);

            int before = viewer.Seen.Count;
            var back = Stopwatch.StartNew();
            picture = Writing.Start(call.Video, InteropVideo.Moving(1280, 720));
            await alice.NextEventAsync<LiveKitRemoteTrackMutedEvent>(e => !e.Track.Info.Muted);
            await InteropVideo.UntilAsync(() => viewer.Seen.Count > before + 2, "The picture did not come back.");
            output.WriteLine($"written again after {seconds} s: a picture after {back.Elapsed.TotalMilliseconds:F0} ms, {call.Video.State.SendPause}");
            Assert.True(back.Elapsed < TimeSpan.FromSeconds(2), $"The picture took {back.Elapsed}.");
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(VideoPause.None, call.Video.State.SendPause);
        }

        // Nobody watches while the picture is ended: said once one begins.
        await picture.DisposeAsync();
        call.Video.EndPicture();
        await alice.NextEventAsync<LiveKitRemoteTrackMutedEvent>(e => e.Track.Info.Muted);
        await viewer.AskAsync(LiveKitTrackSettings.Off);
        await Task.Delay(TimeSpan.FromSeconds(8));
        picture = Writing.Start(call.Video, InteropVideo.Moving(1280, 720));
        await InteropVideo.UntilAsync(() => call.Video.State.SendPause == VideoPause.NotWatched, "Nobody watching was not said.");
        await picture.DisposeAsync();
        await hush.CancelAsync();
        await voice;
    }

    // Row 2. A viewer for each size, so that each size's arrival is measured for the whole minute.
    [DockerFact]
    public async Task AStillPicture_KeepsEverySize_ForAMinute()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output);
        await using LiveKitRoomBroadcast everyone = await agent.Room.OpenBroadcastAsync();
        var participants = new List<InteropParticipant>();
        var viewers = new List<InteropVideo.Viewer>();
        try
        {
            // Written once: what repeats it is the pipeline.
            Assert.True(everyone.Video.Outbound.TryWrite(InteropVideo.Moving(1280, 720, 1)[0]));
            foreach ((int width, int height) in Sizes)
            {
                InteropParticipant participant = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, $"viewer-{width}", output);
                participants.Add(participant);
                viewers.Add(await InteropVideo.Viewer.WatchAsync(participant, new LiveKitTrackSettings { MaxWidth = width, MaxHeight = height }));
            }

            for (int i = 0; i < viewers.Count; i++)
            {
                int width = Sizes[i].Width;
                InteropVideo.Viewer viewer = viewers[i];
                await InteropVideo.UntilAsync(() => viewer.Seen.Width == width, $"{width} did not arrive.");
            }

            long from = Stopwatch.GetTimestamp();
            int fewest = 3;
            while (Stopwatch.GetElapsedTime(from) < TimeSpan.FromSeconds(60))
            {
                fewest = Math.Min(fewest, Active(everyone));
                await Task.Delay(200);
            }

            long to = Stopwatch.GetTimestamp();
            output.WriteLine($"load {Load()}; fewest sizes sent during the minute: {fewest}");
            for (int i = 0; i < viewers.Count; i++)
            {
                List<InteropVideo.Arrived> arrived = [.. viewers[i].Seen.All.Where(one => one.At >= from && one.At <= to)];
                TimeSpan gap = viewers[i].Seen.LongestGap(from, to);
                int others = arrived.Count(one => one.Width != Sizes[i].Width);
                output.WriteLine($"viewer of {Sizes[i].Width}x{Sizes[i].Height}: {arrived.Count} pictures, {others} of another size, longest gap {gap.TotalMilliseconds:F0} ms");
                Assert.Equal(0, others);
                Assert.True(gap < TimeSpan.FromSeconds(1), $"No picture for {gap}.");
            }

            Assert.Equal(3, fewest);
        }
        finally
        {
            foreach (InteropVideo.Viewer viewer in viewers)
            {
                await viewer.DisposeAsync();
            }

            foreach (InteropParticipant participant in participants)
            {
                await participant.DisposeAsync();
            }
        }
    }

    // Row 6.
    [DockerFact]
    public async Task ABroadcastWithFiveViewers_HasOneEncoderForEachSize_AndIsFoundByName()
    {
        var codecs = new CountingCodecs(RealtimeMediaDefaults.Video.Codecs);
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output, codecs);
        await using LiveKitRoomBroadcast everyone = await agent.Room.OpenBroadcastAsync();
        await using var picture = Writing.Start(everyone.Video, InteropVideo.Moving(1280, 720));
        var participants = new List<InteropParticipant>();
        var viewers = new List<InteropVideo.Viewer>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                InteropParticipant participant = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, $"viewer-{i}", output);
                participants.Add(participant);
                (int width, int height) = Sizes[i % 3];
                viewers.Add(await InteropVideo.Viewer.WatchAsync(
                    participant, new LiveKitTrackSettings { MaxWidth = width, MaxHeight = height }, LiveKitRoomBroadcast.TrackName));
                await InteropVideo.UntilAsync(() => viewers[i].Seen.Width == width, $"Viewer {i} got no {width}x{height}.");
            }

            await Task.Delay(TimeSpan.FromSeconds(3));
            output.WriteLine($"five viewers: {Active(everyone)} sizes sent, {codecs.Encoders} encoders made");
            Assert.Equal(3, Active(everyone));
            Assert.Equal(3, codecs.Encoders);
            Assert.Equal(5, agent.Room.Calls.Count);
        }
        finally
        {
            foreach (InteropVideo.Viewer viewer in viewers)
            {
                await viewer.DisposeAsync();
            }

            foreach (InteropParticipant participant in participants)
            {
                await participant.DisposeAsync();
            }
        }
    }

    // Row 7. Each way by itself and both at once: a section the server sends on and one it receives on are answered with
    // different RTCP feedback, which only a connection with video both ways sees.
    [DockerFact]
    public Task AResumeAndARejoin_BringTheAgentsPictureBack() => RecoverAsync(sends: true, receives: false);

    [DockerFact]
    public Task AResumeAndARejoin_BringTheReceivedPictureBack_WithTheRequestKept() => RecoverAsync(sends: false, receives: true);

    [DockerFact]
    public Task AResumeAndARejoin_OfACallWithPictureBothWays() => RecoverAsync(sends: true, receives: true);

    private async Task RecoverAsync(bool sends, bool receives)
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output);
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output);
        LiveKitCall call = await agent.CallAsync("alice");
        var received = new InteropVideo.Sink();
        using var stop = new CancellationTokenSource();
        var wanted = new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180 };
        Task reading = Task.CompletedTask;
        InteropVideo.Source? camera = null;
        Writing? picture = null;
        InteropVideo.Viewer? viewer = null;
        var half = new LiveKitTrackSettings { MaxWidth = 640, MaxHeight = 360 };
        try
        {
            if (receives)
            {
                call.Video.ReceiveRequest = wanted;
                reading = Task.Run(async () =>
                {
                    await foreach (OwnedVideoFrame frame in call.Video.ReadAsync(stop.Token))
                    {
                        received.TryWrite(frame);
                    }
                });
                camera = await InteropVideo.Source.StartAsync(alice, LiveKitTrackSource.Camera, InteropVideo.Moving(1280, 720));
                await InteropVideo.UntilAsync(() => received.Width == 320, "The participant's picture did not arrive.");
            }

            if (sends)
            {
                picture = Writing.Start(call.Video, InteropVideo.Moving(1280, 720));
                viewer = await InteropVideo.Viewer.WatchAsync(alice, half);
                await InteropVideo.UntilAsync(() => viewer.Seen.Width == 640, "The agent's picture did not arrive.");
            }

            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Null(call.End);
            long cut = Stopwatch.GetTimestamp();
            agent.Connection.SimulateSignalLoss();
            await InteropVideo.UntilAsync(() => agent.Log.Count(5487) >= 1, "The session was not resumed.");
            await Task.Delay(TimeSpan.FromSeconds(4));
            long after = Stopwatch.GetTimestamp();
            if (viewer is not null)
            {
                TimeSpan gap = viewer.Seen.LongestGap(cut, after);
                output.WriteLine($"load {Load()}; resume: longest gap of the agent's picture {gap.TotalMilliseconds:F0} ms");
                Assert.True(gap < TimeSpan.FromSeconds(2), $"The agent's picture stopped for {gap}.");
                // The server may give a smaller size first; the one asked for has to come again, with nothing asked anew.
                await InteropVideo.UntilAsync(() => viewer.Seen.Width == 640, "The size asked for did not come again after the resume.");
                output.WriteLine($"load {Load()}; resume: the size asked for is there {Stopwatch.GetElapsedTime(cut).TotalMilliseconds:F0} ms after the cut");
            }

            if (receives)
            {
                TimeSpan gap = received.LongestGap(cut, after);
                output.WriteLine($"load {Load()}; resume: longest gap of the received picture {gap.TotalMilliseconds:F0} ms");
                Assert.True(gap < TimeSpan.FromSeconds(2), $"The received picture stopped for {gap}.");
                Assert.Equal(320, received.Width);
            }

            var clock = Stopwatch.StartNew();
            await agent.Connection.SimulateServerLeaveAsync(LiveKitLeaveAction.Reconnect, LiveKitDisconnectReason.StateMismatch);
            int arrived = received.Count;
            if (viewer is not null)
            {
                await viewer.FollowAsync(half);
                int seen = viewer.Seen.Count;
                await InteropVideo.UntilAsync(() => viewer.Seen.Count > seen, "The agent's picture did not come back.");
                output.WriteLine($"load {Load()}; rejoin: the agent's picture after {clock.Elapsed.TotalMilliseconds:F0} ms, {viewer.Seen.Width} wide");
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"The agent's picture took {clock.Elapsed}.");
                await InteropVideo.UntilAsync(() => viewer.Seen.Width == 640, "The size asked for did not come.");
                output.WriteLine($"load {Load()}; rejoin: the size asked for after {clock.Elapsed.TotalMilliseconds:F0} ms");
            }

            if (receives)
            {
                await InteropVideo.UntilAsync(() => received.Count > arrived + 3 && received.Width == 320, "The received picture did not come back.");
                output.WriteLine($"load {Load()}; rejoin: the received picture after {clock.Elapsed.TotalMilliseconds:F0} ms");
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"The received picture took {clock.Elapsed}.");
                Assert.Equal(wanted, call.Video.ReceiveRequest);
            }

            Assert.Null(call.End);
        }
        finally
        {
            await stop.CancelAsync();
            await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (viewer is not null)
            {
                await viewer.DisposeAsync();
            }

            if (picture is not null)
            {
                await picture.DisposeAsync();
            }

            if (camera is not null)
            {
                await camera.DisposeAsync();
            }
        }
    }

    private static string NewRoom() => "hpd-group-" + Guid.NewGuid().ToString("N")[..8];

    private static int Active(Call call) => call.Video.Statistics.Outbound.Encodings.Count(encoding => encoding.Active);

    private static string Load() => File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Split(' ')[0] : "unknown";

    private sealed class CountingCodecs(IVideoCodecFactory inner) : IVideoCodecFactory
    {
        private int encoders;

        public int Encoders => Volatile.Read(ref encoders);

        public IReadOnlyList<VideoCodecCapability> Capabilities => inner.Capabilities;

        public bool TryCreateEncoder(
            in EncodedVideoFormat format,
            in VideoEncoderConfiguration configuration,
            [NotNullWhen(true)] out IVideoEncoder? encoder,
            [NotNullWhen(false)] out string? reason)
        {
            bool made = inner.TryCreateEncoder(format, configuration, out encoder, out reason);
            if (made)
            {
                Interlocked.Increment(ref encoders);
            }

            return made;
        }

        public bool TryCreateDecoder(
            in EncodedVideoFormat format,
            [NotNullWhen(true)] out IVideoDecoder? decoder,
            [NotNullWhen(false)] out string? reason) => inner.TryCreateDecoder(format, out decoder, out reason);
    }
}

/// <summary>An agent in one room, its calls kept open.</summary>
internal sealed class GroupAgent : IAsyncDisposable
{
    private readonly CallHost host;
    private readonly LiveKitRooms rooms;

    private GroupAgent(CallHost host, LiveKitRooms rooms, LiveKitRoom room, EventCapture log)
    {
        this.host = host;
        this.rooms = rooms;
        Room = room;
        Log = log;
    }

    public LiveKitRoom Room { get; }

    public EventCapture Log { get; }

    /// <summary>Gets the room client under the agent's room, for the test hooks.</summary>
    public LiveKitRoomConnection Connection => ((LiveKitConnectionMembership)Room.Membership).Connection;

    public static async Task<GroupAgent> StartAsync(
        Uri url, string room, ITestOutputHelper output, IVideoCodecFactory? codecs = null, bool relayOnly = false, int sizes = 3)
    {
        var log = new EventCapture(line => output.WriteLine($"agent {line}"));
        var host = new CallHost(
            (call, cancellationToken) => call.WaitForEndAsync(cancellationToken), new CallHostOptions { LoggerFactory = log });
        var rooms = new LiveKitRooms(host, new LiveKitOptions
        {
            Url = url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret,
            Calls = RealtimeMediaDefaults.LiveKit with
            {
                BindAddress = IPAddress.Loopback,
                IcePolicy = relayOnly ? HPD.Media.WebRTC.IceGatheringPolicy.RelayOnly : RealtimeMediaDefaults.LiveKit.IcePolicy,
                Video = RealtimeMediaDefaults.Video with
                {
                    Codecs = codecs ?? RealtimeMediaDefaults.Video.Codecs,
                    Send = RealtimeMediaDefaults.Video.Send with { MaxEncodings = sizes }
                }
            },
            LoggerFactory = log
        });
        LiveKitRoom joined = await rooms.JoinAsync(room, new LiveKitJoinOptions { LeaveWhenEmpty = false });
        return new GroupAgent(host, rooms, joined, log);
    }

    public async Task<LiveKitCall> CallAsync(string identity)
    {
        Call? call = null;
        await InteropVideo.UntilAsync(() => host.TryGetCall($"lk:{Room.Name}:{identity}", out call), "No call.");
        await call!.WaitForConnectedAsync().WaitAsync(InteropVideo.Timeout);
        return (LiveKitCall)call;
    }

    public async ValueTask DisposeAsync()
    {
        await rooms.DisposeAsync();
        await host.DisposeAsync();
    }
}

/// <summary>Writes a video of a call until disposed.</summary>
internal sealed class Writing : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private Task writing = Task.CompletedTask;

    public static Writing Start(CallVideo video, VideoFrame[] pictures)
    {
        var started = new Writing();
        started.writing = InteropVideo.WriteAsync(video.Outbound, pictures, started.stop.Token);
        return started;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await writing;
    }
}
