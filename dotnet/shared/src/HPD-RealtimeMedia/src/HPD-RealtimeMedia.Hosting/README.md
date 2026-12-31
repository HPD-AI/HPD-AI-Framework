# HPD-RealtimeMedia.Hosting

HPD realtime media calls on the .NET generic host, with no web server. `AddCalls` registers
one handler for every call, with a dependency injection scope per call. `AddSip` adds SIP endpoints
from configuration, with Twilio Elastic SIP Trunking and Telnyx trunk presets, and `AddLiveKit`
joins LiveKit rooms whose participants become calls. One
`ICallDialer` places calls on every route. The routes start and stop with the application,
health checks report their state, and logs and metrics go through the application's logging and
meter factories. Native AOT and trim safe: configuration binds through the source generator.

## Install

```bash
dotnet add package HPD-RealtimeMedia.Hosting
```

For browser and carrier calls in ASP.NET Core, add `HPD-RealtimeMedia.AspNetCore`, which builds on
this package.

## Use

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCalls<Agent>()
    .AddSip(builder.Configuration.GetSection("Sip"));
builder.Services.AddHealthChecks().AddCalls();
builder.Build().Run();

sealed class Agent(ILogger<Agent> log) : ICallHandler
{
    public async Task HandleAsync(Call call, CancellationToken ct)
    {
        log.LogInformation("Call {Id} from {From} via {Route}", call.Id, call.From, call.Route);
        await call.Audio.PlayAsync(new WavAudioSource("greeting.wav"), ct);
    }
}
```

```json
{
  "Sip": {
    "Listen": "0.0.0.0:5060",
    "Transports": [ "Udp", "Tcp" ],
    "PublicAddress": "198.51.100.7",
    "Media": { "Ports": "10000-20000" },
    "Trunks": [
      { "Name": "telnyx", "Preset": "Telnyx", "UserName": "acme", "Password": "...", "Numbers": [ "+15557654321" ] }
    ]
  }
}
```

Invalid configuration fails the application's start with a message naming the key, such as
`Sip:Trunks:0:AllowedSources:1: '10.0.0.300/24' is not an address range.` With a preset, every
trunk key you set overrides the preset's value. The `configure` argument of `AddSip` receives the
options built from configuration, for hooks and other values configuration does not hold:
`options => options with { IncomingCall = ... }`.

## LiveKit Rooms

`AddLiveKit` joins LiveKit rooms as a participant; every standard or SIP participant in them becomes a call
that runs through the same handler.

```csharp
builder.Services.AddCalls<Agent>()
    .AddLiveKit(builder.Configuration.GetSection("LiveKit"));
```

```json
{
  "LiveKit": {
    "Url": "wss://livekit.example.com",
    "ApiKey": "APIxxxxxxxxxxxx",
    "Rooms": [ "support" ]
  }
}
```

`LiveKit__ApiSecret` comes from the environment. The configured rooms are joined when the
application starts; a room that fails to join is retried in the background without stopping the
application, and every room is left when it stops (its calls end `HostStopped`). Resolve
`ILiveKitRooms` to join rooms on demand. The other keys are `RouteName`, `Identity`,
`IdentityPrefix`, `Name`, `Kind`, `Participants:Kinds`, `TrackVisibility`, `LeaveWhenEmpty`, `Data`
(true by default; off, phone calls have no DTMF, which is a startup warning while `Sip:TrunkId` is set),
`ReconnectTimeout`, `TokenTimeToLive`, `Audio:Dtx`, `Audio:Bitrate` (the voice's), and `Network:ForceRelay`,
`Network:IceServers`, `Network:Ports`, `Network:BindAddress`, `Network:AdvertisedAddress`,
`Network:GatheringTimeout`, `Network:IceTcp` (`Enabled` by default). `AddLiveKit` can be called once per LiveKit deployment, each with its
own `RouteName`.

Rooms carry audio only. No configuration key turns video on; the `configure` argument does:

```csharp
builder.Services.AddCalls<Agent>()
    .AddLiveKit(builder.Configuration.GetSection("LiveKit"),
        livekit => livekit with { Calls = livekit.Calls with { Video = RealtimeMediaDefaults.Video } });
```

## Use When

Use this package for a SIP-only service, such as an agent that answers a trunk, or as the base of
`HPD-RealtimeMedia.AspNetCore`. Health checks: `calls-host` is Degraded at 90% of
`MaxCalls`, and `sip-{name}` is Degraded while a registration trunk is not registered or a trunk
with `OptionsPing` stops answering. `livekit` is Healthy when every configured room is joined,
Degraded while one is joining, recovering or retrying, and Unhealthy when one failed for longer than
`ReconnectTimeout`.
