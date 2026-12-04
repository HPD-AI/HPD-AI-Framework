#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// LiveKit data: data messages to one call's participant and to the whole room, reliable and lossy;
// DTMF from phone participants; and the room's own events: chat, data that is not a call's, and
// DTMF that is not a phone call's.
//
// Start a LiveKit server as livekit-agent.cs's header shows, then:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-data.cs
//
// Open http://localhost:5224/ in Chrome, click Join, and allow the microphone. For each person in
// the room the agent:
//   - tells the whole room "user-... joined" (reliable, topic room); the page shows it;
//   - sends the person their microphone level five times a second (lossy, topic level, only to
//     them); the page's level follows your voice;
//   - answers each message the person sends with "echo: <message>" (reliable, topic echo, only to
//     them). Type a message and click Send.
// Chat clicks send a LiveKit chat message: the console prints "Chat from user-...: <text>", a room
// event. Announce sends text through the server API (POST /announce): it has no sender, so the
// agent reads it as a room event ("Room data from the server API on announcement: ...") and the
// page shows it too. The page's keypad sends LiveKit SIP DTMF packets from a browser participant,
// which has no phone keys: the console prints "DTMF 1 from user-... (a room event: not a phone call)".
// A phone caller that LiveKit SIP puts into the room becomes a call whose keys arrive through
// ReadDtmfAsync: the console prints "Key 5 from +15551234567 (DataChannel)" and the agent sends
// the same key back to the phone.
//
// Settings are configuration, here from environment variables, with defaults for the server in
// livekit-agent.cs's header: LiveKit__Url (default ws://127.0.0.1:7880), LiveKit__ApiKey (default
// devkey), LiveKit__ApiSecret (default secret; keep a real one in the environment or a secret
// store), and LiveKit__Rooms__0 (default data).
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/livekit-rooms, /guides/livekit-sip, /guides/livekit-server-api, /reference/livekit

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Audio.Primitives;
using HPD.Media.LiveKit;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5224");

// Defaults for the development server; the configuration overrides each one.
IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
string roomName = livekit["Rooms:0"] ??= "data";

var watched = new ConcurrentDictionary<LiveKitRoom, bool>();
builder.Services.AddAudioCalls(async (call, ct) =>
{
    var person = (LiveKitAudioCall)call;
    LiveKitParticipant who = person.Participant;
    Console.WriteLine($"Call {call.Id}: a {who.Kind} participant; it can send DTMF: {call.CanSendDtmf}");
    if (watched.TryAdd(person.Room, true))
    {
        _ = WatchRoomAsync(person.Room, watched);
    }

    // To everyone in the room, reliably.
    await person.Room.SendDataAsync(Encoding.UTF8.GetBytes($"{who.Identity} joined"), topic: "room", cancellationToken: ct);

    Task keys = AnswerKeysAsync(call);
    Task levels = SendLevelsAsync(person);

    // To this participant only, reliably: one answer per message, in order.
    await foreach (LiveKitDataMessage message in person.ReadDataAsync())
    {
        string text = Encoding.UTF8.GetString(message.Payload.Span);
        Console.WriteLine($"{message.SenderIdentity} on {message.Topic ?? "no topic"} ({message.Channel}): {text}");
        await person.SendDataAsync(Encoding.UTF8.GetBytes($"echo: {text}"), topic: "echo", cancellationToken: ct);
    }

    await Task.WhenAll(keys, levels);
    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddLiveKit(livekit);

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));

// In your own app, authenticate the user first: a token lets whoever holds it into the room.
app.MapGet("/token", (LiveKitServerClient server) =>
{
    string identity = "user-" + Guid.NewGuid().ToString("N")[..6];
    string token = server.CreateToken(new LiveKitTokenRequest { Identity = identity, Room = roomName, TimeToLive = TimeSpan.FromMinutes(10) });
    return Results.Json(new Join(livekit["Url"]!, token), ExampleJson.Default.Join);
});

// The server API sends without a sender: every participant receives it, and the agent reads it as a room event.
app.MapPost("/announce", async (HttpRequest request, LiveKitServerClient server, CancellationToken ct) =>
{
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    byte[] text = Encoding.UTF8.GetBytes(await reader.ReadToEndAsync(ct));
    await server.SendDataAsync(new LiveKitSendData { Room = roomName, Data = text, Topic = "announcement" }, ct);
    return Results.NoContent();
});
app.Run();

// A phone participant's keys arrive as LiveKit SIP packets (DtmfSource.DataChannel); each is sent
// back. A browser participant has no phone keys: its call reads none, and CanSendDtmf is false.
static async Task AnswerKeysAsync(AudioCall call)
{
    await foreach (DtmfEvent key in call.ReadDtmfAsync())
    {
        char digit = DtmfDigits.ToChar(key.Digit);
        Console.WriteLine($"Key {digit} from {call.From?.Number ?? call.From?.UserId} ({key.Source})");
        if (call.CanSendDtmf)
        {
            await call.SendDtmfAsync(digit.ToString());
        }
    }
}

// The participant's microphone level, five times a second, on the lossy channel: a late level is
// worth nothing, so a lost one is not resent.
static async Task SendLevelsAsync(LiveKitAudioCall call)
{
    double sum = 0;
    int samples = 0;
    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        foreach (short sample in MemoryMarshal.Cast<byte, short>(frame.Data.Span)) // PCM16, little-endian
        {
            sum += (double)sample * sample;
        }

        samples += frame.Data.Length / 2;
        if (samples >= frame.Format.SampleRate / 5)
        {
            double dbfs = 20 * Math.Log10(Math.Sqrt(sum / samples) / 32768 + 1e-9);
            try
            {
                await call.SendDataAsync(Encoding.UTF8.GetBytes($"{dbfs:F0}"), topic: "level", reliable: false);
            }
            catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.InvalidState)
            {
                return; // the call ended after this frame
            }

            sum = 0;
            samples = 0;
        }
    }
}

// What reaches the room rather than a call: chat, data from participants that are not calls or
// without a sender (the server API), and DTMF packets that are not a phone call's. The events end
// when the room is left; a configured room is then joined again as a new LiveKitRoom.
static async Task WatchRoomAsync(LiveKitRoom room, ConcurrentDictionary<LiveKitRoom, bool> watched)
{
    await foreach (LiveKitRoomEvent next in room.ReadEventsAsync())
    {
        switch (next)
        {
            case LiveKitChatMessageReceivedEvent chat:
                Console.WriteLine($"Chat from {chat.Message.SenderIdentity}: {chat.Message.Text}");
                break;
            case LiveKitDataReceivedEvent data:
                string from = data.Message.SenderIdentity ?? "the server API";
                Console.WriteLine($"Room data from {from} on {data.Message.Topic ?? "no topic"}: {Encoding.UTF8.GetString(data.Message.Payload.Span)}");
                break;
            case LiveKitSipDtmfReceivedEvent dtmf:
                Console.WriteLine($"DTMF {dtmf.Digit} from {dtmf.SenderIdentity} (a room event: not a phone call)");
                break;
        }
    }

    watched.TryRemove(room, out _);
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
        <title>LiveKit data</title>
        <button id="join">Join</button> level: <meter id="level" min="-90" max="0" value="-90"></meter>
        <p>
          <input id="text" placeholder="a message"> <button id="send">Send</button>
          <button id="chat">Chat</button> <button id="announce">Announce</button>
        </p>
        <p id="keypad"></p>
        <pre id="log"></pre>
        <script src="https://cdn.jsdelivr.net/npm/livekit-client@2.25.0/dist/livekit-client.umd.js"></script>
        <script>
        const log = text => document.getElementById('log').textContent += text + '\n';
        const text = () => document.getElementById('text').value;
        const decoder = new TextDecoder();
        let room;

        document.getElementById('join').onclick = async () => {
          const { url, token } = await (await fetch('/token')).json();
          room = new LivekitClient.Room();
          room.on(LivekitClient.RoomEvent.DataReceived, (payload, participant, kind, topic) => {
            const message = decoder.decode(payload);
            if (topic === 'level') {
              document.getElementById('level').value = Number(message);
            } else {
              log(`${topic} from ${participant?.identity ?? 'the server'}: ${message}`);
            }
          });
          await room.connect(url, token);
          await room.localParticipant.setMicrophoneEnabled(true);
          log(`joined ${room.name} as ${room.localParticipant.identity}`);
        };

        document.getElementById('send').onclick = () =>
          room.localParticipant.publishData(new TextEncoder().encode(text()), { reliable: true, topic: 'message' });
        document.getElementById('chat').onclick = () => room.localParticipant.sendChatMessage(text());
        document.getElementById('announce').onclick = () => fetch('/announce', { method: 'POST', body: text() });

        // RFC 4733 event codes: 0-9 are the digits, 10 is *, 11 is #.
        for (const [code, digit] of [[1, '1'], [2, '2'], [3, '3'], [10, '*'], [11, '#']]) {
          const key = document.createElement('button');
          key.textContent = digit;
          key.onclick = () => room.localParticipant.publishDtmf(code, digit);
          document.getElementById('keypad').appendChild(key);
        }
        </script>
        """;
}
