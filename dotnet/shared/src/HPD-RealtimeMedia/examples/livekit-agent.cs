#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit agent: join a configured LiveKit room as an agent, greet each person in it with a tone,
// and echo their voice. A page joins the same room as a person with LiveKit's browser SDK.
//
// You need a LiveKit server. To run one on this machine in Docker, save this as livekit.yaml. It
// makes the server advertise 127.0.0.1 on fixed UDP ports, published one to one, and turns on its
// TURN server, which Docker Desktop on macOS needs for media to reach the container:
//
//   port: 7880
//   rtc:
//     udp_port: 50000-50003
//     use_external_ip: false
//     node_ip: 127.0.0.1
//     enable_loopback_candidate: true
//   turn:
//     enabled: true
//     udp_port: 3478
//     relay_range_start: 50010
//     relay_range_end: 50019
//     allow_restricted_peer_cidrs: [127.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 10.0.0.0/8]
//
// and start it in development mode, which creates the API key devkey with the secret secret:
//
//   docker run --rm --name livekit -p 127.0.0.1:7880:7880/tcp \
//     -p 127.0.0.1:50000-50003:50000-50003/udp -p 127.0.0.1:3478:3478/udp \
//     -p 127.0.0.1:50010-50019:50010-50019/udp \
//     -e LIVEKIT_CONFIG="$(cat livekit.yaml)" \
//     livekit/livekit-server:v1.14.1 --dev --bind 0.0.0.0
//
// Then run the agent:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-agent.cs
//
// It logs "LiveKit room support (RM_...) joined as hpd-agent-... on route livekit". Open
// http://localhost:5221/ in Chrome, click Join, and allow the microphone. The console prints
// "Call lk:support:user-... from user-... via livekit"; the page shows "joined support" and
// "hearing hpd-agent-...", and you hear a short tone, then your own voice. Closing the tab prints
// "Call ended: RemoteHungUp"; the agent stays in the room for the next person.
//
// Settings are configuration, here from environment variables, with defaults for the server above:
// LiveKit__Url (default ws://127.0.0.1:7880), LiveKit__ApiKey (default devkey), LiveKit__ApiSecret
// (default secret; keep a real one in the environment or a secret store), and LiveKit__Rooms__0
// (default support). The page gets its token from GET /token, which this server mints with the API
// secret; the secret never reaches the browser.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /getting-started/join-a-livekit-room, /guides/livekit-rooms, /guides/livekit-server-api

using System.Text.Json.Serialization;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Media.LiveKit;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5221");

// Defaults for the development server above; the configuration overrides each one.
IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
string room = livekit["Rooms:0"] ??= "support";

builder.Services.AddCalls(async (call, ct) =>
{
    // From.UserId is the participant's identity; every call of the route is on "livekit".
    Console.WriteLine($"Call {call.Id} from {call.From?.UserId} via {call.Route}");

    // LiveKit calls carry 48 kHz mono frames; Audio.PlayAsync converts the tone to the call's format.
    await using (IAudioSource tone = AudioSources.Tone(660, new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 }, TimeSpan.FromMilliseconds(400)))
    {
        await call.Audio.PlayAsync(tone, ct);
    }

    // Nothing arrives until the person publishes a microphone, and nothing while they are muted. The
    // loop ends when the call does (no token: the host cancels it when the call ends).
    await foreach (AudioFrame frame in call.Audio.ReadAsync())
    {
        call.Audio.Outbound.TryWrite(frame);
    }

    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddLiveKit(livekit);

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));

// A token for one person to join the agent's room. In your own app, authenticate the user first: a
// token lets whoever holds it into the room.
app.MapGet("/token", (LiveKitServerClient server) =>
{
    string identity = "user-" + Guid.NewGuid().ToString("N")[..6];
    string token = server.CreateToken(new LiveKitTokenRequest { Identity = identity, Room = room, TimeToLive = TimeSpan.FromMinutes(10) });
    return Results.Json(new Join(livekit["Url"]!, token), ExampleJson.Default.Join);
});
app.Run();

record Join(string Url, string Token);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Join))]
partial class ExampleJson : JsonSerializerContext;

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>LiveKit agent</title>
        <button id="join">Join</button>
        <pre id="log"></pre>
        <script src="https://cdn.jsdelivr.net/npm/livekit-client@2.25.0/dist/livekit-client.umd.js"></script>
        <script>
        const log = text => document.getElementById('log').textContent += text + '\n';

        document.getElementById('join').onclick = async () => {
          const { url, token } = await (await fetch('/token')).json();
          const room = new LivekitClient.Room();
          room.on(LivekitClient.RoomEvent.TrackSubscribed, (track, publication, participant) => {
            if (track.kind === 'audio') {
              document.body.appendChild(track.attach());
              log(`hearing ${participant.identity}`);
            }
          });
          room.on(LivekitClient.RoomEvent.Disconnected, reason => log(`left: ${reason}`));
          await room.connect(url, token);
          await room.localParticipant.setMicrophoneEnabled(true);
          log(`joined ${room.name} as ${room.localParticipant.identity}`);
        };
        </script>
        """;
}
