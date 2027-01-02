#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit watch screen: an agent that looks at the screen a person shares, a picture a second, and listens to
// the sound shared with it.
//
// You need a LiveKit server; the header of livekit-agent.cs shows how to run one in Docker. Video also
// needs libvpx (HPD-Video.Codecs.Vpx.Native ships it). Then run:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-watch-screen.cs
//
// Open http://localhost:5227/ in Chrome, click Join, then Share screen, and choose a screen or a window.
// The console prints "... shares a screen", then for the pictures it reads their size and how much of the
// picture changed, and "... stopped sharing" when you stop. Move a window to see the figure rise. A screen
// that stands still is printed as unchanged. Choose a tab and tick its audio to share the sound too: the agent
// prints how loud it is once a second. It is call.ScreenAudio, apart from your voice (call.Audio).
//
// The agent asks for at most one picture a second, asks for nothing while nothing is shared, and never
// asks for the camera: a video that is not read is not asked for. When the LiveKit server holds the screen
// back because the link to the agent is too small, the agent says so: what it read last is old until then.
//
// Settings: LiveKit__Url, LiveKit__ApiKey and LiveKit__ApiSecret, with the development server's defaults,
// and LiveKit__Rooms__0 (default screens).

using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5227");

IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
string room = livekit["Rooms:0"] ??= "screens";

builder.Services.AddCalls(async (call, ct) =>
{
    string who = call.From?.UserId ?? call.Id;

    // What is wanted while a screen is shared. It is a wish: the sender gives the nearest size it has, also a larger one, and frames
    // above the rate that the server cannot leave out are dropped here, after decoding.
    var wanted = new VideoReceiveRequest { MaxWidth = 1280, MaxHeight = 720, MaxFrameRate = 1 };
    call.Screen.ReceiveRequest = VideoReceiveRequest.Paused;

    // A read that waits counts as reading, so the screen is not paused as unread while it stands still.
    Task looking = LookAsync(call.Screen, who, ct);
    Task listening = ListenAsync(call.ScreenAudio, who, ct);

    bool shared = false;
    bool heldBack = false;
    await foreach (CallVideoState state in call.Screen.ReadStatesAsync(ct))
    {
        // CanReceive: the person shares a screen now.
        if (state.CanReceive != shared)
        {
            shared = state.CanReceive;
            call.Screen.ReceiveRequest = shared ? wanted : VideoReceiveRequest.Paused;
            Console.WriteLine(shared ? $"{who} shares a screen" : $"{who} stopped sharing");
        }

        if ((state.ReceivePause == VideoPause.Bandwidth) != heldBack)
        {
            heldBack = !heldBack;
            Console.WriteLine(heldBack
                ? $"The server holds {who}'s screen back: the link is too small. What was read last may be old."
                : $"{who}'s screen is no longer held back");
        }
    }

    await Task.WhenAll(looking, listening);
})
    .AddLiveKit(livekit, options => options with { Calls = options.Calls with { Video = RealtimeMediaDefaults.Video } });

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));

// In your own app, authenticate the user first: a token lets whoever holds it into the room.
app.MapGet("/token", (LiveKitServerClient server) =>
{
    string identity = "user-" + Guid.NewGuid().ToString("N")[..6];
    string token = server.CreateToken(new LiveKitTokenRequest { Identity = identity, Room = room, TimeToLive = TimeSpan.FromMinutes(10) });
    return Results.Json(new Join(livekit["Url"]!, token), ExampleJson.Default.Join);
});
app.Run();

// Reads the screen until the call ends. A model that describes pictures would take them here.
static async Task LookAsync(CallVideo screen, string who, CancellationToken ct)
{
    const int Across = 64;
    const int Down = 36;
    byte[] previous = new byte[Across * Down];
    byte[] current = new byte[Across * Down];
    bool first = true;
    await foreach (OwnedVideoFrame picture in screen.ReadAsync(ct))
    {
        // Each frame is the reader's: dispose it once.
        using (picture)
        {
            VideoFrame frame = picture.Frame;

            // After a time without pictures the one before says nothing about this one.
            first |= (frame.Flags & VideoFrameFlags.Discontinuity) != 0;
            ReadOnlySpan<byte> luma = frame.Y.Data.Span;
            int changed = 0;
            for (int i = 0; i < current.Length; i++)
            {
                int x = (i % Across) * frame.Format.Width / Across;
                int y = (i / Across) * frame.Format.Height / Down;
                current[i] = luma[(y * frame.Y.Stride) + x];
                changed += Math.Abs(current[i] - previous[i]) > 16 ? 1 : 0;
            }

            string seen = first ? "a new picture" : changed == 0 ? "unchanged" : $"{100 * changed / current.Length} % changed";
            Console.WriteLine($"{who}'s screen {frame.Format.Width}x{frame.Format.Height}: {seen}");
            (previous, current) = (current, previous);
            first = false;
        }
    }
}

// Reads the shared screen's sound, which is stereo, until the call ends, and prints its peak once a second.
static async Task ListenAsync(CallAudio sound, string who, CancellationToken ct)
{
    int samples = 0;
    int peak = 0;
    await foreach (AudioFrame frame in sound.ReadAsync(ct))
    {
        foreach (short sample in MemoryMarshal.Cast<byte, short>(frame.Data.Span))
        {
            peak = Math.Max(peak, Math.Abs((int)sample));
        }

        samples += frame.SamplesPerChannel;
        if (samples >= frame.Format.SampleRate)
        {
            Console.WriteLine($"{who}'s screen sound: peak {100 * peak / 32768} %");
            (samples, peak) = (0, 0);
        }
    }
}

record Join(string Url, string Token);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Join))]
partial class ExampleJson : JsonSerializerContext;

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>LiveKit watch screen</title>
        <button id="join">Join</button>
        <button id="share" disabled>Share screen</button>
        <pre id="log"></pre>
        <script src="https://cdn.jsdelivr.net/npm/livekit-client@2.25.0/dist/livekit-client.umd.js"></script>
        <script>
        const log = text => document.getElementById('log').textContent += text + '\n';
        const room = new LivekitClient.Room();

        document.getElementById('join').onclick = async () => {
          const { url, token } = await (await fetch('/token')).json();
          await room.connect(url, token);
          document.getElementById('share').disabled = false;
          log(`joined ${room.name} as ${room.localParticipant.identity}`);
        };
        document.getElementById('share').onclick = async () => {
          const share = !room.localParticipant.isScreenShareEnabled;
          await room.localParticipant.setScreenShareEnabled(share, { audio: true });
          log(share ? 'sharing' : 'stopped sharing');
        };
        </script>
        """;
}
