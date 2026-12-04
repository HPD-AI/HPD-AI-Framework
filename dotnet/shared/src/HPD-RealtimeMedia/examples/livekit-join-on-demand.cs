#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit join on demand: an endpoint asks the agent into a room with ILiveKitRooms.JoinAsync; the
// agent answers each data message a person sends it, and leaves the room when the last call ends.
//
// Start a LiveKit server as livekit-agent.cs's header shows, then:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-join-on-demand.cs
//
// Open http://localhost:5222/ in Chrome and click Join: the page joins the room demo with LiveKit's
// browser SDK, then calls POST /rooms/demo/agent, and shows "agent joined demo (RM_...)" and the
// agent's "hello from the agent". Type a message and click Send: the console prints
// "user-... on chat: <message>" and the page shows "agent: you said <message>". Close the tab: the
// console prints "Call ended: RemoteHungUp", and the agent leaves the room (logged as
// "LiveKit room demo left"). Without a server, POST /rooms/demo/agent answers 502 with the reason,
// such as "Unreachable: ...".
//
// Settings are configuration, here from environment variables, with defaults for the server in
// livekit-agent.cs's header: LiveKit__Url (default ws://127.0.0.1:7880), LiveKit__ApiKey (default
// devkey), and LiveKit__ApiSecret (default secret; keep a real one in the environment or a secret
// store). No room is joined at start.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/livekit-rooms, /guides/livekit-server-api, /reference/livekit

using System.Text;
using System.Text.Json.Serialization;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Media.LiveKit;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5222");

// Defaults for the development server; the configuration overrides each one.
IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";

builder.Services.AddAudioCalls(async (call, ct) =>
{
    // Data messages are LiveKit members: cast for them.
    var person = (LiveKitAudioCall)call;
    Console.WriteLine($"Call {call.Id} from {person.Participant.Identity} in {person.Room.Name}");
    await person.SendDataAsync("hello from the agent"u8.ToArray(), topic: "agent", cancellationToken: ct);

    // Reads what this participant sends, to the agent or to the whole room, until the call ends.
    await foreach (LiveKitDataMessage message in person.ReadDataAsync())
    {
        string text = Encoding.UTF8.GetString(message.Payload.Span);
        Console.WriteLine($"{message.SenderIdentity} on {message.Topic ?? "no topic"}: {text}");
        await person.SendDataAsync(Encoding.UTF8.GetBytes($"you said {text}"), topic: "agent", cancellationToken: ct);
    }

    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddLiveKit(livekit);

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));

// In your own app, authenticate the user first: a token lets whoever holds it into the room.
app.MapGet("/token", (string room, LiveKitServerClient server) =>
{
    string identity = "user-" + Guid.NewGuid().ToString("N")[..6];
    string token = server.CreateToken(new LiveKitTokenRequest { Identity = identity, Room = room, TimeToLive = TimeSpan.FromMinutes(10) });
    return Results.Json(new Join(livekit["Url"]!, token), ExampleJson.Default.Join);
});

app.MapPost("/rooms/{room}/agent", async (string room, ILiveKitRooms rooms, CancellationToken ct) =>
{
    try
    {
        // Returns the room once joined, or the room the agent is already in. LeaveWhenEmpty (the
        // default for rooms joined on demand) leaves it when its last call ends.
        LiveKitRoom joined = await rooms.JoinAsync(room, new LiveKitJoinOptions { LeaveWhenEmpty = true }, ct);
        return Results.Text($"agent joined {joined.Name} ({joined.Sid})");
    }
    catch (LiveKitJoinException exception)
    {
        return Results.Text($"{exception.Failure}: {exception.Message}", statusCode: StatusCodes.Status502BadGateway);
    }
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
        <title>LiveKit join on demand</title>
        <input id="room" value="demo"> <button id="join">Join</button>
        <p><input id="text" placeholder="a message for the agent"> <button id="send" disabled>Send</button></p>
        <pre id="log"></pre>
        <script src="https://cdn.jsdelivr.net/npm/livekit-client@2.25.0/dist/livekit-client.umd.js"></script>
        <script>
        const log = text => document.getElementById('log').textContent += text + '\n';
        const decoder = new TextDecoder();
        let room;

        document.getElementById('join').onclick = async () => {
          const name = document.getElementById('room').value;
          const { url, token } = await (await fetch('/token?room=' + encodeURIComponent(name))).json();
          room = new LivekitClient.Room();
          room.on(LivekitClient.RoomEvent.DataReceived, (payload, participant, kind, topic) => {
            log(`${topic === 'agent' ? 'agent' : participant?.identity ?? 'server'}: ${decoder.decode(payload)}`);
          });
          room.on(LivekitClient.RoomEvent.Disconnected, reason => log(`left: ${reason}`));
          await room.connect(url, token);
          log(`joined ${room.name} as ${room.localParticipant.identity}`);

          // Only now ask the agent in: a room joined on demand is left when its last call ends.
          const response = await fetch(`/rooms/${encodeURIComponent(name)}/agent`, { method: 'POST' });
          log(response.ok ? await response.text() : `agent refused (${response.status}): ${await response.text()}`);
          document.getElementById('send').disabled = false;
        };

        document.getElementById('send').onclick = async () => {
          const text = document.getElementById('text').value;
          await room.localParticipant.publishData(new TextEncoder().encode(text), { reliable: true, topic: 'chat' });
          log(`me: ${text}`);
        };
        </script>
        """;
}
