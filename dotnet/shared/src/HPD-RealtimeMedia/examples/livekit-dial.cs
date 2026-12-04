#:sdk Microsoft.NET.Sdk.Worker
#:property TargetFramework=net10.0
#:package Microsoft.Extensions.Hosting@10.0.13
#:project ../src/HPD-RealtimeMedia.Hosting/HPD-RealtimeMedia.Hosting.csproj

// LiveKit dial: place a phone call through LiveKit SIP with IAudioCallDialer, print its progress and
// how it ends, then talk.
//
// You need a LiveKit server with LiveKit SIP connected to it, and a LiveKit SIP outbound trunk
// (ST_...) that reaches the number; this example does not create trunks. Set the trunk and the
// number, then run it:
//
//   export LiveKit__Url=wss://<your-project>.livekit.cloud LiveKit__ApiKey=API... LiveKit__ApiSecret=...
//   export LiveKit__Sip__TrunkId=ST_... Dial__To=+15551234567
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/livekit-dial.cs
//
// It prints "Calling +15551234567 via livekit in room hpd-call-lk-...", then the phone leg's
// "Status: dialing" and "Status: ringing", and "Outcome: connected" when the phone answers, or the
// failure, such as "Outcome: NoAnswer" or "Outcome: RemoteBusy". Connected, the phone hears a short
// tone, then their own voice; each key pressed on the phone is printed ("Key 5 (DataChannel)") and
// sent back. After Dial__Seconds the call is hung up, which hangs up the phone leg, and it prints
// "Call ended: HungUp"; a phone that hangs up first prints "Call ended: RemoteHungUp".
//
// With --check it places no call: it checks that the server API answers with the key and secret
// and that the route dials (Sip:TrunkId is set), prints "Check passed" and exits with 0, or prints
// what failed and exits with 1. Against the development server in livekit-agent.cs's header, with
// no settings, it prints "Server API: ... room(s)" and "Check failed: LiveKit:Sip:TrunkId is not set".
//
// Settings are configuration, here from environment variables: LiveKit__Url (default
// ws://127.0.0.1:7880), LiveKit__ApiKey (default devkey), LiveKit__ApiSecret (default secret; keep a
// real one in the environment or a secret store), LiveKit__Sip__TrunkId (no default: without it the
// route does not dial), LiveKit__Sip__From (caller number; default the trunk's), Dial__To (the number
// to call, E.164), Dial__From (caller number for this call), Dial__Digits (DTMF LiveKit SIP sends once
// the phone answers, such as an extension), Dial__Room (the room to call into; default a new room
// per call), and Dial__Seconds (default 30).
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia.Hosting
//   dotnet add package Microsoft.Extensions.Hosting
// Docs: /guides/livekit-sip, /guides/livekit-rooms, /reference/audio-call-dialer

using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Audio.Primitives;
using HPD.Media.LiveKit;

bool check = args.Contains("--check");

// No args: --check is this example's switch, not configuration.
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning); // this console prints its own progress
IConfigurationSection livekit = builder.Configuration.GetSection("LiveKit");
livekit["Url"] ??= "ws://127.0.0.1:7880";
livekit["ApiKey"] ??= "devkey";
livekit["ApiSecret"] ??= "secret";
IConfigurationSection dial = builder.Configuration.GetSection("Dial");

// Runs once the phone answers: a tone, then an echo, with each key pressed sent back.
builder.Services.AddAudioCalls(async (call, ct) =>
{
    _ = Task.Run(async () =>
    {
        await foreach (DtmfEvent key in call.ReadDtmfAsync())
        {
            char digit = DtmfDigits.ToChar(key.Digit);
            Console.WriteLine($"Key {digit} ({key.Source})");
            await call.SendDtmfAsync(digit.ToString());
        }
    });

    await using (IAudioSource tone = AudioSources.Tone(440, new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 }, TimeSpan.FromMilliseconds(400)))
    {
        await call.PlayAsync(tone, ct);
    }

    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        call.OutboundAudio.TryWrite(frame);
    }
})
    .AddLiveKit(livekit);
using IHost host = builder.Build();
await host.StartAsync();

if (check)
{
    return await CheckAsync(host.Services.GetRequiredService<LiveKitServerClient>(), livekit["Sip:TrunkId"]) ? 0 : 1;
}

if (dial["To"] is not { } to)
{
    Console.WriteLine("Set Dial__To to the number to call, such as +15551234567.");
    return 1;
}

AudioCall call;
try
{
    var request = new AudioCallDialRequest
    {
        To = to,
        From = dial["From"],
        Route = "livekit",
        DigitsAfterAnswer = dial["Digits"],
        Parameters = dial["Room"] is { } room ? new Dictionary<string, string> { [LiveKitDialer.RoomParameter] = room } : new Dictionary<string, string>()
    };
    call = await host.Services.GetRequiredService<IAudioCallDialer>().DialAsync(request);
}
catch (ArgumentException exception)
{
    // A request the route cannot place: no Sip:TrunkId, or a SIP URI instead of a number.
    Console.WriteLine($"Not dialed: {exception.Message}");
    return 1;
}
catch (AudioCallException exception)
{
    // Refused before anything was dialed: the room could not be created or joined.
    Console.WriteLine($"Outcome: {exception.Reason} ({exception.Message})");
    return 1;
}

// The room and the phone leg's progress are LiveKit members: cast for them.
var placed = (LiveKitAudioCall)call;
Console.WriteLine($"Calling {call.To?.Number ?? to} via {call.Route} in room {placed.Room.Name}");
placed.ParticipantChanged += leg => Console.WriteLine($"Status: {leg.Attribute(LiveKitSipAttributes.CallStatus)}");

try
{
    await call.WaitForConnectedAsync();
}
catch (AudioCallException exception)
{
    Console.WriteLine($"Outcome: {exception.Reason} ({exception.Message})");
    return 1;
}

Console.WriteLine("Outcome: connected");
using (var done = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(dial["Seconds"] ?? "30"))))
{
    try
    {
        await call.WaitForEndAsync(done.Token);
    }
    catch (OperationCanceledException)
    {
    }
}

await call.HangUpAsync();
Console.WriteLine($"Call ended: {call.End} {call.Failure}");
await host.StopAsync();
return 0;

// The setup, without calling anyone: the server API answers with the key and secret, and the route dials.
static async Task<bool> CheckAsync(LiveKitServerClient server, string? trunkId)
{
    try
    {
        IReadOnlyList<LiveKitRoomInfo> rooms = await server.ListRoomsAsync();
        Console.WriteLine($"Server API: {rooms.Count} room(s)");
    }
    catch (LiveKitServerException exception)
    {
        Console.WriteLine($"Check failed: the server API did not answer ({exception.Message})");
        return false;
    }

    if (trunkId is null)
    {
        Console.WriteLine("Check failed: LiveKit:Sip:TrunkId is not set, so the route does not dial");
        return false;
    }

    Console.WriteLine($"Dialing through trunk {trunkId}\nCheck passed");
    return true;
}
