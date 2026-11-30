# HPD-RealtimeMedia

One install for HPD realtime media audio calls: every call kind and route with working defaults.
It brings in the call model and host (`AudioCall`, `AudioCallHost`, `IAudioCallHandler`,
`IAudioCallDialer`), WebRTC calls with BouncyCastle DTLS, LiveKit rooms as calls, SIP calls and trunks with the Twilio and
Telnyx presets, carrier calls with Twilio, Opus (bundled libopus) and G.711, and `AudioBridge` for
connecting two calls. `RealtimeMediaDefaults` holds the options each call kind starts from.

## Install

```bash
dotnet add package HPD-RealtimeMedia
```

To host calls, add `HPD-RealtimeMedia.Hosting` (the generic host, SIP without a web server) or
`HPD-RealtimeMedia.AspNetCore` (browser and carrier routes in ASP.NET Core). Both bring in this
package.

## Use

`RealtimeMediaDefaults.WebRtc` gives `WebRtcAudioCallOptions` with BouncyCastle DTLS and the codecs
Opus, then PCMU. `RealtimeMediaDefaults.Sip` gives `SipAudioCallOptions` with PCMU, then PCMA, the
codecs trunks and PBXs carry. `RealtimeMediaDefaults.LiveKit` gives `LiveKitAudioCallOptions` (the
calls of LiveKit rooms) with BouncyCastle DTLS and Opus alone, since LiveKit forwards audio without
transcoding; `RealtimeMediaDefaults.OpusCodec(bitrate)` gives Opus at another bitrate. Each read
returns a new instance; change it with `with`:

```csharp
WebRtcAudioCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()] // G.711 only
};
```

Opus loads the libopus that `HPD-Audio.Codecs.Opus.Native` bundles the first time a call writes
its description. Where it does not load, calls offer and accept PCMU alone, and
`RealtimeMediaDefaults.OpusVersion` is null.

## Use When

Use this package for calls without a host integration, such as a call placed with
`WebRtcAudioCall.OfferAsync` or your own signaling over `WebRtcAudioCallEndpoint`, or as the
dependency every HPD realtime media application has. Reference `HPD-Audio.WebRTC` alone instead
to supply your own DTLS implementation through `WebRtcAudioCallOptions.Dtls`.
