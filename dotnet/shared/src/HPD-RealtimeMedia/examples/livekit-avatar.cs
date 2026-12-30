#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit avatar: a face and a voice, in step, for everyone in a room. The agent sends them once, as a
// broadcast, however many people watch, and the picture goes out in several sizes. The face is drawn in
// code and the voice is a row of tones, so the example needs no file.
//
// You need a LiveKit server; the header of livekit-agent.cs shows how to run one in Docker. Video also
// needs libvpx (HPD-Video.Codecs.Vpx.Native ships it). Then run:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-avatar.cs
//
// Open http://localhost:5226/ in Chrome and click Watch. A face speaks a short sentence every few seconds,
// and its mouth opens with each syllable. The console prints after each sentence how long it was, the
// sizes of the picture and which of them are off, and "nobody watches" while no page shows it. The server
// stops the sizes nobody shows; it takes a few seconds to say so.
//
// The agent creates the room with sync_streams, with which a browser keeps the voice and the picture in
// step (not Firefox). It holds for a room created with it: delete an older room of the same name, or
// choose another with Avatar__Room (default avatar).
//
// Settings: LiveKit__Url, LiveKit__ApiKey and LiveKit__ApiSecret, with the development server's defaults.

using System.Text;
using System.Text.Json.Serialization;
using HPD.Audio.Primitives;
using HPD.Buffers;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5226");

IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
string room = builder.Configuration["Avatar:Room"] ??= "avatar";

// Each viewer is also a call; this one only waits. The broadcast is what they watch.
builder.Services.AddCalls((call, ct) => call.WaitForEndAsync(ct))
    .AddLiveKit(livekit, options => options with { Calls = options.Calls with { Video = RealtimeMediaDefaults.Video } });
builder.Services.AddHostedService<Avatar>();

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

// The avatar of one room, while the application runs.
sealed class Avatar(ILiveKitRooms rooms, LiveKitServerClient server, IConfiguration configuration) : BackgroundService
{
    const int Width = 1280;
    const int Height = 720;
    const int FrameRate = 25;

    static readonly VideoFrameFormat Format = new() { PixelFormat = VideoPixelFormat.I420, Width = Width, Height = Height };

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        string name = configuration["Avatar:Room"]!;
        await server.CreateRoomAsync(new LiveKitCreateRoom { Name = name, SyncStreams = true }, stopping);

        // Stay when the last viewer leaves: the next one finds the avatar there.
        LiveKitRoom stage = await rooms.JoinAsync(name, new LiveKitJoinOptions { LeaveWhenEmpty = false }, stopping);
        await using LiveKitRoomBroadcast everyone = await stage.OpenBroadcastAsync(stopping);
        using var pictures = new RecyclingVideoFramePool();

        // The first picture publishes the video, in the sizes of this one. A still picture need not be written again:
        // the call repeats it.
        Show(everyone, pictures, mouth: 0);
        Console.WriteLine($"The avatar is in room {name}");

        while (!stopping.IsCancellationRequested && everyone.End is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stopping);
            (WavAudioSource voice, double[] mouth) = Speak(syllables: 8);
            await using (voice)
            {
                // PlayAsync takes the picture from a source and sends each frame as the sound of its CaptureTime leaves.
                // A pipe holds a few frames, and WriteAsync waits for room, so drawing keeps just ahead of the voice.
                await using var face = new BoundedVideoFramePipe(capacity: 5);
                Task<AudioPlaybackResult> speaking = everyone.PlayAsync(voice, face, stopping);
                Task drawing = DrawAsync(face, pictures, mouth, stopping);
                AudioPlaybackResult said = await speaking;

                // A writer still waiting for room gets false.
                await face.DisposeAsync();
                await drawing;
                Show(everyone, pictures, mouth: 0);

                string sizes = string.Join(", ", everyone.Video.Statistics.Outbound.Encodings.Select(
                    size => size.Active ? $"{size.Width}x{size.Height}" : $"{size.Width}x{size.Height} off"));
                string watched = everyone.Video.State.SendPause == VideoPause.NotWatched ? "; nobody watches" : "";
                Console.WriteLine($"Said a sentence of {said.Played.TotalSeconds:F1} s ({said.Outcome}); sizes: {sizes}{watched}");
            }
        }
    }

    static void Show(LiveKitRoomBroadcast everyone, RecyclingVideoFramePool pictures, double mouth)
    {
        using OwnedVideoFrame picture = pictures.Rent(Format);
        Draw(picture.Frame, mouth);

        // A borrowed frame is copied, so it goes back to the pool here.
        everyone.Video.Outbound.TryWrite(picture.Frame);
    }

    // One frame for every 40 ms of the voice. CaptureTime counts from the first audio sample of the sentence.
    static async Task DrawAsync(BoundedVideoFramePipe face, RecyclingVideoFramePool pictures, double[] mouth, CancellationToken stopping)
    {
        for (int i = 0; i < mouth.Length; i++)
        {
            OwnedVideoFrame picture = pictures.Rent(Format);
            Draw(picture.Frame, mouth[i]);
            picture = picture with { Frame = picture.Frame with { CaptureTime = TimeSpan.FromSeconds((double)i / FrameRate) } };
            if (!await face.WriteAsync(picture, stopping))
            {
                picture.Dispose();
                return;
            }
        }

        face.Complete();
    }

    // A grey head with two eyes and a mouth that is open as far as `mouth` says, from 0 to 1.
    static void Draw(VideoFrame picture, double mouth)
    {
        picture.U.Data.Span.Fill(128);
        picture.V.Data.Span.Fill(128);
        Span<byte> luma = picture.Y.Data.Span;
        for (int y = 0; y < Height; y++)
        {
            Span<byte> line = luma.Slice(y * picture.Y.Stride, Width);
            line.Fill(60);
            FillEllipse(line, y, x: 640, centre: 360, halfWidth: 260, halfHeight: 320, value: 190);
            FillEllipse(line, y, x: 540, centre: 260, halfWidth: 40, halfHeight: 25, value: 30);
            FillEllipse(line, y, x: 740, centre: 260, halfWidth: 40, halfHeight: 25, value: 30);
            FillEllipse(line, y, x: 640, centre: 500, halfWidth: 120, halfHeight: 8 + (int)(mouth * 80), value: 20);
        }
    }

    static void FillEllipse(Span<byte> line, int y, int x, int centre, int halfWidth, int halfHeight, byte value)
    {
        double from = (double)(y - centre) / halfHeight;
        if (from * from < 1)
        {
            int half = (int)(halfWidth * Math.Sqrt(1 - (from * from)));
            line.Slice(x - half, 2 * half).Fill(value);
        }
    }

    // A "sentence": tones of 200 ms with 80 ms between them, as WAV, and how loud each 40 ms of it is. A text to speech
    // engine would give the sound, and a renderer the faces.
    static (WavAudioSource Voice, double[] Mouth) Speak(int syllables)
    {
        const int SampleRate = 48000;
        const int Spoken = SampleRate / 5;
        const int Syllable = Spoken + (SampleRate * 2 / 25);
        const int PerFrame = SampleRate / FrameRate;
        int samples = syllables * Syllable;
        var wav = new MemoryStream();
        var mouth = new double[samples / PerFrame];
        using (var writer = new BinaryWriter(wav, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + (samples * 2));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1); // PCM
            writer.Write((short)1); // mono
            writer.Write(SampleRate);
            writer.Write(SampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(samples * 2);
            for (int i = 0; i < samples; i++)
            {
                int inSyllable = i % Syllable;
                double loudness = inSyllable < Spoken ? Math.Sin(Math.PI * inSyllable / Spoken) : 0;
                double pitch = 180 + (40 * (i / Syllable % 3));
                writer.Write((short)(8000 * loudness * Math.Sin(2 * Math.PI * pitch * i / SampleRate)));
                mouth[i / PerFrame] = Math.Max(mouth[i / PerFrame], loudness);
            }
        }

        wav.Position = 0;
        return (new WavAudioSource(wav), mouth);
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
        <title>LiveKit avatar</title>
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
            // The agent also publishes a track for each viewer's call; the avatar's have this name.
            if (publication.trackName !== 'hpd-broadcast') return;
            const element = track.attach();
            element.style.width = '640px';
            document.body.appendChild(element);
            log(`watching the avatar's ${publication.source}`);
          });
          room.on(LivekitClient.RoomEvent.TrackUnsubscribed, track => track.detach().forEach(element => element.remove()));
          await room.connect(url, token);
          await room.startAudio();
          log(`joined ${room.name}`);
        };
        </script>
        """;
}
