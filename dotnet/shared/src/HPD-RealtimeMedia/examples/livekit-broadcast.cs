#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit broadcast: one voice and one picture for everyone in a room. However many people watch, the
// agent encodes each size once: the server gives each viewer the size that fits their window and their
// connection.
//
// You need a LiveKit server; the header of livekit-agent.cs shows how to run one in Docker. Video also
// needs libvpx (HPD-Video.Codecs.Vpx.Native ships it). Then run:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-broadcast.cs
//
// Open http://localhost:5225/ in two Chrome tabs and click Watch in each. Both show a moving bar and
// play a tone every two seconds. The page takes the broadcast's tracks by their name: the agent also
// publishes tracks for each person it has a call with, and those are not the broadcast's.
//
// Settings: LiveKit__Url, LiveKit__ApiKey and LiveKit__ApiSecret, with the development server's defaults,
// and LiveKit__Rooms__0 (default stage).

using System.Text.Json.Serialization;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5225");

IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
string room = livekit["Rooms:0"] ??= "stage";

// Each viewer is also a call; this one only waits. The broadcast is what they watch.
builder.Services.AddCalls((call, ct) => call.WaitForEndAsync(ct))
    .AddLiveKit(livekit, options => options with { Calls = options.Calls with { Video = RealtimeMediaDefaults.Video } });
builder.Services.AddHostedService<Show>();

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));

// In your own app, authenticate the user first: a token lets whoever holds it into the room.
app.MapGet("/token", (LiveKitServerClient server) =>
{
    string identity = "viewer-" + Guid.NewGuid().ToString("N")[..6];
    string token = server.CreateToken(new LiveKitTokenRequest { Identity = identity, Room = room, TimeToLive = TimeSpan.FromMinutes(10) });
    return Results.Json(new Join(livekit["Url"]!, token), ExampleJson.Default.Join);
});
app.Run();

// Sends the show while the application runs. The route joins the configured room as the application starts.
sealed class Show(ILiveKitRooms rooms, IConfiguration configuration) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        LiveKitRoom stage = await rooms.JoinAsync(configuration["LiveKit:Rooms:0"] ?? "stage", cancellationToken: stopping);
        await using LiveKitRoomBroadcast everyone = await stage.OpenBroadcastAsync(stopping);

        const int Width = 1280;
        const int Height = 720;
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = Width, Height = Height };
        var tone = new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        for (int frame = 0; await timer.WaitForNextTickAsync(stopping) && everyone.End is null; frame++)
        {
            byte[] picture = new byte[format.ByteLength];
            picture.AsSpan().Fill(128);
            for (int line = 0; line < Height; line++)
            {
                picture.AsSpan((line * Width) + (frame * 16 % (Width - 64)), 64).Fill(235);
            }

            // The first picture publishes the track, in the sizes of this one.
            everyone.Video.Outbound.TryWrite(VideoFrame.CreateContiguous(format, picture));

            if (frame % 50 == 0 && everyone.Audio.State.CanSend)
            {
                await using IAudioSource beep = AudioSources.Tone(660, tone, TimeSpan.FromMilliseconds(200));
                await everyone.Audio.PlayAsync(beep, stopping);
            }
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
        <title>LiveKit broadcast</title>
        <button id="watch">Watch</button>
        <pre id="log"></pre>
        <script src="https://cdn.jsdelivr.net/npm/livekit-client@2.25.0/dist/livekit-client.umd.js"></script>
        <script>
        const log = text => document.getElementById('log').textContent += text + '\n';

        document.getElementById('watch').onclick = async () => {
          const { url, token } = await (await fetch('/token')).json();
          // adaptiveStream asks the server for the size the element shows.
          const room = new LivekitClient.Room({ adaptiveStream: true });
          room.on(LivekitClient.RoomEvent.TrackSubscribed, (track, publication) => {
            // The broadcast's tracks all have this name; publication.source says which is the screen.
            if (publication.trackName !== 'hpd-broadcast') return;
            const element = track.attach();
            element.style.width = '640px';
            document.body.appendChild(element);
            log(`watching the broadcast's ${publication.source}`);
          });
          // A picture that changes its size a lot is published again, as a new track: take that one too.
          room.on(LivekitClient.RoomEvent.TrackUnsubscribed, track => track.detach().forEach(element => element.remove()));
          await room.connect(url, token);
          await room.startAudio();
          log(`joined ${room.name}`);
        };
        </script>
        """;
}
