# HPD-RealtimeMedia.AspNetCore

Browser and carrier calls for HPD realtime media in ASP.NET Core. On the builder `AddCalls`
returns, `AddWebRtc` adds a WebRTC signaling route, `AddTwilio` adds Twilio calls from
configuration, and `AddCarriers` adds other carriers and the carrier endpoint's settings. One
`MapCalls` maps them all. Refusals are ProblemDetails (`CallProblem`), and the signaling
routes publish the OpenAPI document the HPD realtime media clients are generated from. It builds on
`HPD-RealtimeMedia.Hosting`, so `AddSip`, `ICallDialer`, and the health checks work here too.

## Install

```bash
dotnet add package HPD-RealtimeMedia.AspNetCore
```

## Use

```csharp
using HPD.Calls;
using HPD.Audio.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCalls(async (call, ct) =>
{
    // Runs once each call connects, whatever its route.
    Console.WriteLine($"Call from {call.From} to {call.To} via {call.Route}");
    await foreach (AudioFrame frame in call.Audio.ReadAsync(ct))
    {
        call.Audio.Outbound.TryWrite(frame);
    }
})
    .AddWebRtc(webrtc => webrtc with
    {
        OpenApi = true,
        IdentifyCaller = context => new CallParty { UserId = context.User.Identity?.Name }
    })
    .AddTwilio(builder.Configuration.GetSection("Twilio"));

var app = builder.Build();
app.UseWebSockets();                         // carrier media streams are WebSockets
app.MapCalls().RequireAuthorization();  // the WebRTC routes only; carrier routes check signatures
app.MapOpenApi();                            // /openapi/hpd-realtime-media-v3.json
app.Run();
```

`MapCalls` maps:

| Route | What it is |
| --- | --- |
| `POST`, `PATCH`, `DELETE /offer` | WebRTC signaling: offer/answer, trickled candidates, hang-up (one pattern per `AddWebRtc`). |
| `POST /phone/{carrier}` | A carrier's call webhook, such as `/phone/twilio`. |
| `GET /phone/{carrier}/media/{token}` | The carrier's media WebSocket, with a single-use token bound to the call. |
| `POST /phone/{carrier}/{path}` | The carrier's extra webhooks, such as Twilio's `/phone/twilio/status`. |

It returns the conventions of the WebRTC routes. Carrier routes allow anonymous callers and check
every request's signature: a bad signature or token is a 403 with an empty body. Without
`app.UseWebSockets()`, each media socket is refused with a 400 problem naming `UseWebSockets`.
Carriers sign the public URL they call, so behind a proxy or tunnel set `Twilio:PublicBaseUrl`
(or `CarrierCallsBuilder.PublicBaseUrl` in `AddCarriers`), or restore the forwarded scheme and host
with `UseForwardedHeaders`.

Browser calls carry audio only unless their route turns video on, in code
(`Calls = webrtc.Calls with { Video = RealtimeMediaDefaults.Video }`) or in the section
`AddWebRtc(configuration.GetSection("WebRtc"))` reads:

| Key | What it is |
| --- | --- |
| `Video:Enabled` | `true` for a camera and a screen share with its sound both ways (VP8; a page names its screen sections in the offer's `sections`). Default `false`. |
| `Video:MaxFrameRate` | The most frames a second each is encoded at, 1 to 120. Default 30. |
| `Video:MaxBitrate` | The most both are encoded at together, in bit/s, at least 30000. |

Every route starts and stops with the application: stopping refuses new calls and ends the running
ones with `CallEnd.HostStopped`. Invalid configuration stops the application at startup with
a message naming the key, such as `Twilio:AuthToken`.

## Use When

Use this package to answer browser calls or carrier phone calls in an ASP.NET Core application,
alone or beside SIP. For SIP without a web server, use `HPD-RealtimeMedia.Hosting`. For another
web framework, call `WebRtcCallEndpoint` and `CarrierCallEndpoint` from `HPD-RealtimeMedia`
directly.
