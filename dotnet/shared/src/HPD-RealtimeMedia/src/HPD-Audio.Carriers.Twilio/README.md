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

```csharp
var carriers = new CarrierCallsBuilder { PublicBaseUrl = "https://example.ngrok.app" };
TwilioCarrier twilio = carriers.AddTwilio(new TwilioCarrierOptions
{
    AccountSid = Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID")!,
    AuthToken = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN")!
});
await using var endpoint = new CarrierCallEndpoint(host, carriers.Build());
```

Set the number's voice webhook to `POST {PublicBaseUrl}/phone/twilio` (the path your framework maps
the endpoint under). Calls arrive in the `AudioCallHost` as `CarrierAudioCall`s with the caller's
number in `Info.From`.

## Use When

Use this package to take or place phone calls through Twilio. Map `CarrierCallEndpoint` with your
web framework; `TwilioCarrier.DialAsync` places a call that reaches the same host once answered.
