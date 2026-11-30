# HPD-Audio.Carriers.Twilio

Twilio for HPD carrier calls. `TwilioCarrier` answers Programmable Voice webhooks with TwiML that
connects the call to a Media Stream, checks webhook and media-socket signatures (HMAC-SHA1 with the
auth token, or a SharedKey with HMAC-SHA256), serves Twilio's call-status callback, and ends or
places calls through the REST API. `TwilioProtocol` reads and writes Twilio Media Streams messages
for `CarrierAudioCall`. Native AOT and trim safe; it does not depend on the Twilio SDK.

## Install

```bash
dotnet add package HPD-Audio.Carriers.Twilio
```

## Use

In ASP.NET Core, add Twilio to the application's audio calls from configuration
(`HPD-RealtimeMedia.AspNetCore`); `MapAudioCalls` maps the webhook, the media socket, and the
status callback:

```csharp
builder.Services.AddAudioCalls(handler)
    .AddTwilio(builder.Configuration.GetSection("Twilio")); // AccountSid, AuthToken, PublicBaseUrl, ...
```

With another web framework, build the carrier endpoint yourself and map its methods onto your
routes:

```csharp
var carriers = new CarrierCallsBuilder { PublicBaseUrl = "https://example.ngrok.app" };
TwilioCarrier twilio = carriers.AddTwilio(new TwilioCarrierOptions { AccountSid = accountSid, AuthToken = authToken });
await using var endpoint = new CarrierCallEndpoint(host, carriers.Build());
```

Set the number's voice webhook to `POST {PublicBaseUrl}/phone/twilio` (the path the endpoint is
mapped under, `CarrierCallEndpointOptions.Path`). Calls arrive in the `AudioCallHost` as
`CarrierAudioCall`s with the caller in `From` and the called number in `To`: E.164 numbers, or the
raw text in `Uri` when it is not a number.

## Use When

Use this package to take or place phone calls through Twilio. `TwilioCarrier.DialAsync` (or `IAudioCallDialer` on the `twilio` route) places a
call and returns it admitted to the host and still connecting; it connects when the answered call's
media stream starts, and fails with `RemoteBusy`, `NoAnswer`, `Unreachable`, or `Declined` when
Twilio reports so. Dialing needs `PublicBaseUrl`.
