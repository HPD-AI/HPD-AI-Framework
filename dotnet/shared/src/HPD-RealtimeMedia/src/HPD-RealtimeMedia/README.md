# HPD-RealtimeMedia

One install for HPD realtime media calls: every call kind and route with working defaults.
It brings in the call model and host (`Call`, `CallHost`, `ICallHandler`,
`ICallDialer`), WebRTC calls with BouncyCastle DTLS, LiveKit rooms as calls, SIP calls and trunks with the Twilio and
Telnyx presets, carrier calls with Twilio, Opus (bundled libopus) and G.711, VP8 (bundled libvpx) for browser
and LiveKit calls with video, and `AudioBridge` for
connecting two calls. `RealtimeMediaDefaults` holds the options each call kind starts from.

## Install

```bash
dotnet add package HPD-RealtimeMedia
```

To host calls, add `HPD-RealtimeMedia.Hosting` (the generic host, SIP without a web server) or
`HPD-RealtimeMedia.AspNetCore` (browser and carrier routes in ASP.NET Core). Both bring in this
package.

## Use

`RealtimeMediaDefaults.WebRtc` gives `WebRtcCallOptions` with BouncyCastle DTLS and the codecs
Opus, then PCMU. `RealtimeMediaDefaults.Sip` gives `SipCallOptions` with PCMU, then PCMA, the
codecs trunks and PBXs carry. `RealtimeMediaDefaults.LiveKit` gives `LiveKitCallOptions` (the
calls of LiveKit rooms) with BouncyCastle DTLS and, for audio, Opus alone, since LiveKit forwards audio without
transcoding; `RealtimeMediaDefaults.OpusCodec` is that codec. Its bitrate is not the codec's but each audio's
(`CallAudioOptions.Encoding`, such as `new AudioEncodingOptions { Bitrate = 24000 }`). Each read of the options
returns a new instance; change it with `with`:

```csharp
WebRtcCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()] // G.711 only
};
```

Opus loads the libopus that `HPD-Audio.Codecs.Opus.Native` bundles the first time a call writes
its description. Where it does not load, calls offer and accept PCMU alone, and
`RealtimeMediaDefaults.OpusVersion` is null.

Video is off by default. `RealtimeMediaDefaults.Video` turns it on for a browser call or a LiveKit room:

```csharp
WebRtcCallOptions browser = RealtimeMediaDefaults.WebRtc with { Video = RealtimeMediaDefaults.Video };
LiveKitCallOptions rooms = RealtimeMediaDefaults.LiveKit with { Video = RealtimeMediaDefaults.Video };
```

Reading it loads nothing: libvpx loads when the first such call is made, and where it does not load, calls reject
video.

## Use When

Use this package for calls without a host integration, such as a call placed with
`WebRtcCall.OfferAsync` or your own signaling over `WebRtcCallEndpoint`, or as the
dependency every HPD realtime media application has. Reference `HPD-Calls.WebRTC` alone instead
to supply your own DTLS implementation through `WebRtcCallOptions.Dtls`.
