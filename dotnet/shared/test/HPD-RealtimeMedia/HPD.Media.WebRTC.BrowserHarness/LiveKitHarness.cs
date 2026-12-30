// The LiveKit side of the harness: an agent in a room of a LiveKit server, with the umbrella's video defaults. A participant of the
// room is a call, read and written by VideoProbe as a browser call is (/video/status?id=lk:<room>:<identity>); a broadcast to the
// room is written here. ci/livekit-chrome.mjs drives it, with LiveKit's own client on /livekit as the participant.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Reflection;
using System.Text.Json;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.FileProviders;

internal sealed class LiveKitHarness
{
    private readonly CountingCodecs codecs = new(RealtimeMediaDefaults.Video.Codecs);
    private LiveKitRoomBroadcast? broadcast;
    private volatile bool writing;
    private int written;

    public LiveKitHarness(Uri url, IPAddress address)
    {
        // The keys of a server started with --dev.
        Options = new LiveKitOptions
        {
            Url = url,
            ApiKey = "devkey",
            ApiSecret = "secret",
            Calls = RealtimeMediaDefaults.LiveKit with
            {
                BindAddress = address,
                Video = RealtimeMediaDefaults.Video with { Codecs = codecs }
            }
        };
    }

    public LiveKitOptions Options { get; }

    public void Map(WebApplication app, string? client, JsonSerializerOptions json)
    {
        if (client is not null)
        {
            app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(Path.GetFullPath(client)), RequestPath = "/lk" });
        }

        app.MapGet("/livekit", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("livekit.html")!, "text/html; charset=utf-8"));
        ILiveKitRooms rooms = app.Services.GetRequiredService<ILiveKitRooms>();

        app.MapPost("/livekit/join", async (string room) =>
        {
            await rooms.JoinAsync(room, new LiveKitJoinOptions { LeaveWhenEmpty = false });
            return Results.Json(new { room }, json);
        });
        app.MapPost("/livekit/broadcast", async (string room) =>
        {
            LiveKitRoom joined = Find(rooms, room);
            broadcast = await joined.OpenBroadcastAsync();
            written = 0;
            _ = Task.Run(() => WriteAsync(broadcast));
            return Results.Json(new { id = broadcast.Id }, json);
        });
        app.MapPost("/livekit/broadcast/camera", (int value) =>
        {
            writing = value != 0;
            return Results.Json(new { value }, json);
        });
        app.MapPost("/livekit/leave", async (string room) =>
        {
            LiveKitRoom joined = Find(rooms, room);
            await RejoinAsync(joined);
            return Results.Json(new { room }, json);
        });
        app.MapGet("/livekit/status", (string room) =>
        {
            LiveKitRoom joined = Find(rooms, room);
            return Results.Json(new
            {
                state = joined.State.ToString(),
                calls = joined.Calls.Select(static call => new { id = call.Id, state = call.State.ToString(), end = call.End?.ToString() }),
                encoders = codecs.Encoders,
                // The room's estimate of what the path carries of what HPD sends.
                bandwidth = Connection(joined).Bandwidth,
                broadcast = broadcast is { } open
                    ? new { sizes = open.Video.Statistics.Outbound.Encodings, sendPause = open.Video.State.SendPause.ToString(), written }
                    : null
            }, json);
        });
    }

    private static LiveKitRoom Find(ILiveKitRooms rooms, string name) =>
        rooms.Rooms.FirstOrDefault(room => room.Name == name) ?? throw new InvalidOperationException($"The room {name} is not joined.");

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // The room client under an application's room. The library keeps it and its test hook to itself, so both are reached by name.
    private static LiveKitRoomConnection Connection(LiveKitRoom room)
    {
        object membership = typeof(LiveKitRoom).GetProperty("Membership", Hidden)!.GetValue(room)!;
        return (LiveKitRoomConnection)membership.GetType().GetProperty("Connection", Hidden)!.GetValue(membership)!;
    }

    // What a server does when it wants the whole session again.
    private static Task RejoinAsync(LiveKitRoom room)
    {
        LiveKitRoomConnection connection = Connection(room);
        MethodInfo leave = connection.GetType().GetMethod("SimulateServerLeaveAsync", Hidden)!;
        Type[] types = [.. leave.GetParameters().Select(static parameter => parameter.ParameterType)];
        return (Task)leave.Invoke(connection, [Enum.Parse(types[0], "Reconnect"), Enum.Parse(types[1], "StateMismatch")])!;
    }

    // The broadcast's camera: the server camera of the other calls, at 30 frames a second.
    private async Task WriteAsync(LiveKitRoomBroadcast open)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = Source.Width, Height = Source.Height };
        byte[] pixels = new byte[format.ByteLength];
        pixels.AsSpan().Fill(128);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long last = -1;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        while (await timer.WaitForNextTickAsync() && open.End is null)
        {
            long due = (long)(clock.Elapsed.TotalSeconds * 30);
            if (due == last || !writing)
            {
                continue;
            }

            last = due;
            Source.Render(pixels, Source.ServerCamera, ++written);
            open.Video.Outbound.TryWrite(VideoFrame.CreateContiguous(format, pixels) with { CaptureTime = TimeSpan.FromSeconds(due / 30.0) });
        }
    }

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
