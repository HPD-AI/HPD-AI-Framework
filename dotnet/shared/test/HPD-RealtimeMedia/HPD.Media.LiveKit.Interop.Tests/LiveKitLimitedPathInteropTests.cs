#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Several sizes over a limited path against a real SFU (design V-S6 section 9 rows 4 and 5): the fixture's relay makes one
/// side's media path a bottleneck, then lifts it, and HPD's own estimates do the rest.
/// </summary>
[Collection(LiveKitReconnectServerCollection.Name)]
public sealed class LiveKitLimitedPathInteropTests(LiveKitReconnectServerFixture server, ITestOutputHelper output)
{
    private static readonly TimeSpan Limited = TimeSpan.FromSeconds(25);

    // Row 4: what the server sends HPD's call goes through 300 kbit/s.
    [DockerFact]
    public async Task ALimitedDownlink_LowersTheSizeReceived_AndTheVoiceGoesOn()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output, relayOnly: true);
        List<IPEndPoint> agents = [.. await FlowsAsync()];
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output, relayOnly: true);
        LiveKitCall call = await agent.CallAsync("alice");
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(InteropVideo.Timeout);
        using var stop = new CancellationTokenSource();
        var received = new InteropVideo.Sink();
        var pauses = new ConcurrentQueue<(long At, VideoPause Pause)>();
        var voice = new ConcurrentQueue<long>();
        Task video = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in call.Video.ReadAsync(stop.Token))
            {
                received.TryWrite(frame);
            }
        });
        Task audio = Task.Run(async () =>
        {
            await foreach (AudioFrame frame in call.Audio.ReadAsync(stop.Token))
            {
                if (IsLoud(frame))
                {
                    voice.Enqueue(Stopwatch.GetTimestamp());
                }
            }
        });

        LiveKitLocalTrack mic = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "alice-mic", Name = "alice" });
        await using AudioPipeline speaking = InteropAudio.StartPipeline(mic.Transceiver, null);
        Task tone = InteropAudio.StreamToneAsync(speaking.OutboundAudio!, 600, 50 * 90);
        await using InteropVideo.Source camera = await InteropVideo.Source.StartAsync(alice, LiveKitTrackSource.Camera, InteropVideo.Moving(1280, 720));
        await InteropVideo.UntilAsync(() => received.Width == 1280 && !voice.IsEmpty, "Voice and the largest size did not arrive.");
        await Task.Delay(TimeSpan.FromSeconds(5));
        output.WriteLine($"load {Load()}; before the limit {received.Width} wide");
        Task watching = WatchAsync(() => call.Video.State.ReceivePause, pauses, stop.Token);

        long limited = Stopwatch.GetTimestamp();
        server.Limit(agents, 300_000, towardsClient: true);
        TimeSpan? lower = null;
        TimeSpan? paused = null;
        while (Stopwatch.GetElapsedTime(limited) < Limited)
        {
            lower ??= received.All.Where(one => one.At > limited && one.Width < 1280).Select(one => (TimeSpan?)Stopwatch.GetElapsedTime(limited, one.At)).FirstOrDefault();
            paused ??= call.Video.State.ReceivePause.HasFlag(VideoPause.Bandwidth) ? Stopwatch.GetElapsedTime(limited) : null;
            await Task.Delay(50);
        }

        long lifted = Stopwatch.GetTimestamp();
        server.Limit(agents, 0, towardsClient: true);
        TimeSpan still = received.LongestGap(limited, lifted);
        output.WriteLine($"300 kbit/s: a smaller size after {Ms(lower)}, ReceivePause Bandwidth after {Ms(paused)}, {received.Width} wide at the end; longest gap of the picture {still.TotalMilliseconds:F0} ms");
        TimeSpan silence = Longest(voice, limited, lifted);
        output.WriteLine($"300 kbit/s: longest gap of the voice {silence.TotalMilliseconds:F0} ms");
        TimeSpan? back = null;
        while (back is null && Stopwatch.GetElapsedTime(lifted) < TimeSpan.FromSeconds(40))
        {
            back = received.All.Where(one => one.At > lifted && one.Width == 1280).Select(one => (TimeSpan?)Stopwatch.GetElapsedTime(lifted, one.At)).FirstOrDefault();
            await Task.Delay(50);
        }

        long end = Stopwatch.GetTimestamp();
        output.WriteLine($"load {Load()}; freed: the largest size back after {Ms(back)}; ReceivePause {call.Video.State.ReceivePause}; longest gap of the voice {Longest(voice, lifted, end).TotalMilliseconds:F0} ms");
        foreach ((long at, VideoPause pause) in pauses)
        {
            output.WriteLine($"ReceivePause {pause} at {Stopwatch.GetElapsedTime(limited, at).TotalMilliseconds:F0} ms after the limit");
        }

        await stop.CancelAsync();
        await Task.WhenAll(video, audio, watching).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TimeSpan? reaction = lower is { } a && paused is { } b ? (a < b ? a : b) : lower ?? paused;
        Assert.True(reaction < TimeSpan.FromSeconds(10), $"Neither a smaller size nor a pause within 10 s ({Ms(reaction)}).");
        Assert.True(still < TimeSpan.FromSeconds(10), $"The picture stood still for {still}.");
        Assert.True(silence < TimeSpan.FromMilliseconds(500), $"The voice stopped for {silence}.");
        Assert.True(back < TimeSpan.FromSeconds(15), $"The largest size was back after {Ms(back)}.");
    }

    // Row 5: what HPD sends goes through 600 kbit/s. A broadcast, so that one viewer can ask for the large size and another for the
    // small one of the same track.
    [DockerFact]
    public async Task ALimitedUplink_TakesTheLargeSizeFirst_AndTheSmallOneGoesOn()
    {
        await using GroupAgent agent = await GroupAgent.StartAsync(server.Url, NewRoom(), output, relayOnly: true);
        List<IPEndPoint> agents = [.. await FlowsAsync()];
        await using LiveKitRoomBroadcast everyone = await agent.Room.OpenBroadcastAsync();
        await using var picture = Writing.Start(everyone.Video, InteropVideo.Moving(1280, 720));
        await using InteropParticipant alice = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "alice", output, relayOnly: true);
        await using InteropVideo.Viewer viewer = await InteropVideo.Viewer.WatchAsync(alice, name: LiveKitRoomBroadcast.TrackName);
        await using InteropParticipant bob = await InteropVideo.JoinAsync(server.Url, agent.Room.Name, "bob", output, relayOnly: true);
        await using InteropVideo.Viewer small = await InteropVideo.Viewer.WatchAsync(
            bob, new LiveKitTrackSettings { MaxWidth = 320, MaxHeight = 180 }, LiveKitRoomBroadcast.TrackName);
        await InteropVideo.UntilAsync(() => viewer.Seen.Width == 1280 && small.Seen.Width == 320, "The sizes asked for did not arrive.");
        await Task.Delay(TimeSpan.FromSeconds(5));
        output.WriteLine($"load {Load()}; before the limit: {Sent(everyone)}");

        long limited = Stopwatch.GetTimestamp();
        server.Limit(agents, 600_000, towardsClient: false);
        var stopped = new TimeSpan?[3];
        string last = "";
        while (Stopwatch.GetElapsedTime(limited) < Limited)
        {
            IReadOnlyList<VideoEncodingStatistics> encodings = everyone.Video.Statistics.Outbound.Encodings;
            for (int i = 0; i < encodings.Count; i++)
            {
                if (!encodings[i].Active)
                {
                    stopped[i] ??= Stopwatch.GetElapsedTime(limited);
                }
            }

            string now = $"{Sent(everyone)}; viewer {viewer.Seen.Width} wide";
            if (now != last)
            {
                output.WriteLine($"limited +{Stopwatch.GetElapsedTime(limited).TotalMilliseconds:F0} ms: {now}");
                last = now;
            }

            await Task.Delay(100);
        }

        long lifted = Stopwatch.GetTimestamp();
        server.Limit(agents, 0, towardsClient: false);
        TimeSpan freeze = viewer.Seen.LongestGap(limited, lifted);
        TimeSpan smallFreeze = small.Seen.LongestGap(limited, lifted);
        output.WriteLine($"600 kbit/s: the small size's viewer had a longest gap of {smallFreeze.TotalMilliseconds:F0} ms, {small.Seen.Width} wide");
        output.WriteLine($"600 kbit/s: sizes first not sent after q {Ms(stopped[0])}, h {Ms(stopped[1])}, f {Ms(stopped[2])}; the large size's viewer's longest gap {freeze.TotalMilliseconds:F0} ms");
        long? sending = null;
        TimeSpan? used = null;
        while (used is null && Stopwatch.GetElapsedTime(lifted) < TimeSpan.FromSeconds(60))
        {
            if (sending is null && everyone.Video.Statistics.Outbound.Encodings[^1].Active)
            {
                sending = Stopwatch.GetTimestamp();
            }

            if (sending is { } from && viewer.Seen.All.Any(one => one.At > from && one.Width == 1280))
            {
                used = Stopwatch.GetElapsedTime(from);
            }

            await Task.Delay(50);
        }

        output.WriteLine($"load {Load()}; freed: the large size sent again after {Ms(sending is { } at ? Stopwatch.GetElapsedTime(lifted, at) : null)}, and at the viewer {Ms(used)} after that; the viewer's longest gap {viewer.Seen.LongestGap(lifted, Stopwatch.GetTimestamp()).TotalMilliseconds:F0} ms");
        Assert.True(stopped[2] is not null && (stopped[0] is null || stopped[2] <= stopped[0]), "The large size did not go first.");

        // 1 s in nine runs of ten, and never 3 (design V-S6 section 9): when nothing of a size comes for 500 ms, the server waits 2 s
        // before it forwards it again.
        Assert.True(smallFreeze < TimeSpan.FromSeconds(3), $"The small size froze for {smallFreeze}.");
        Assert.True(used < TimeSpan.FromSeconds(25), $"The large size was in use again after {Ms(used)}.");
    }

    // The relay's flows that were not there before: the joiner's.
    private async Task<IReadOnlyList<IPEndPoint>> FlowsAsync()
    {
        IReadOnlyList<IPEndPoint> flows = [];
        await InteropVideo.UntilAsync(() => (flows = [.. server.MediaFlows.Except(known)]).Count > 0, "No media flow.");
        await Task.Delay(TimeSpan.FromSeconds(1));
        return [.. server.MediaFlows.Except(known)];
    }

    // Flows of tests that ran before in this collection.
    private readonly HashSet<IPEndPoint> known = [.. server.MediaFlows];

    private static string Sent(Call call) => string.Join(
        ", ",
        call.Video.Statistics.Outbound.Encodings.Select(e => $"{e.Rid} {(e.Active ? $"{(e.Bitrate ?? 0) / 1000}k" : "off")}"));

    private static async Task WatchAsync(Func<VideoPause> read, ConcurrentQueue<(long, VideoPause)> changes, CancellationToken cancellationToken)
    {
        VideoPause last = read();
        while (!cancellationToken.IsCancellationRequested)
        {
            VideoPause now = read();
            if (now != last)
            {
                changes.Enqueue((Stopwatch.GetTimestamp(), now));
                last = now;
            }

            await Task.Delay(20, cancellationToken);
        }
    }

    private static bool IsLoud(in AudioFrame frame)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        for (int offset = 0; offset + 1 < data.Length; offset += 2)
        {
            if (Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(data[offset..])) > 2000)
            {
                return true;
            }
        }

        return false;
    }

    private static TimeSpan Longest(IEnumerable<long> arrivals, long from, long to)
    {
        long last = from;
        long longest = 0;
        foreach (long at in arrivals.Where(at => at >= from && at <= to))
        {
            longest = Math.Max(longest, at - last);
            last = at;
        }

        return Stopwatch.GetElapsedTime(0, Math.Max(longest, to - last));
    }

    private static string Ms(TimeSpan? time) => time is { } value ? $"{value.TotalMilliseconds:F0} ms" : "never";

    private static string NewRoom() => "hpd-limited-" + Guid.NewGuid().ToString("N")[..8];

    private static string Load() => File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Split(' ')[0] : "unknown";
}
