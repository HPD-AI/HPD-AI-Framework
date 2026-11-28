# HPD-RealtimeMedia

HPD-RealtimeMedia is a WebRTC audio stack for .NET with no native WebRTC dependency.
It answers and places browser-compatible audio calls (ICE with STUN and TURN, DTLS-SRTP,
RTP and RTCP, SDP offer/answer, ICE restart) and hands your code PCM frames in and out.
The layers below the call (codecs, RTP, RTCP, SRTP, SDP, ICE) are separate packages you
can use on their own. Everything is Native AOT-compatible.

## Getting started

Install the convenience package:

```bash
dotnet add package HPD-RealtimeMedia
```

Answer browser calls from an ASP.NET Core app. This one echoes what the caller says:

```csharp
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(json =>
    json.SerializerOptions.TypeInfoResolverChain.Insert(0, WebRtcAudioCallJsonContext.Default));
var app = builder.Build();

await using var calls = new WebRtcAudioCallEndpoint(WebRtcAudioCallDefaults.Options, async call =>
{
    await call.WaitForConnectedAsync();
    while (true)
    {
        AudioReadResult frame = await call.InboundAudio!.ReadAsync();
        if (!frame.HasFrame)
        {
            return; // The call ended.
        }

        call.OutboundAudio!.TryWrite(frame.Frame);
    }
});

app.MapPost("/offer", (WebRtcOfferRequest offer) => calls.HandleOfferAsync(offer));
app.MapPatch("/offer", (WebRtcCandidateRequest candidates) => calls.HandleCandidatesAsync(candidates));
app.Run();
```

The browser side is a plain `RTCPeerConnection`: create an offer, POST
`{sdp, type, pc_id}` to `/offer`, and apply the answer it returns. Keep the `pc_id` from
the answer and send it with later offers, such as the one after `pc.restartIce()`, to
renegotiate the same call. The JSON matches pipecat's SmallWebRTC, so its clients work
unchanged.

The handler runs once per call. Return from it to hang up. A call that fails or closes
ends on its own, and `InboundAudio` then reports no more frames. Frames written to
`OutboundAudio` before the call connects are dropped, not queued.

### Settings

`WebRtcAudioCallDefaults.Options` gives BouncyCastle DTLS and PCMU. Change it with `with`
(`IceServerOptions` and `IceGatheringPolicy` are in `HPD.Media.WebRTC`):

```csharp
WebRtcAudioCallOptions options = WebRtcAudioCallDefaults.Options with
{
    Codecs = [WebRtcAudioCodec.Opus(opusFactory), WebRtcAudioCodec.Pcmu()],
    IceServers = new[] { new IceServerOptions { Uri = new Uri("turn:turn.example.com:3478"), Username = "u", Credential = "p" } },
    IcePolicy = IceGatheringPolicy.RelayOnly,     // TURN only
    AdvertisedAddress = IPAddress.Parse("203.0.113.7")
};
```

Codecs are listed in preference order. Opus needs `HPD-Audio.Codecs.Opus` and a libopus
binary; PCMU and PCMA are built in.

### Placing a call

To make HPD the offering side, use `WebRtcAudioCall` directly:

```csharp
await using WebRtcAudioCall call = await WebRtcAudioCall.OfferAsync(options);
string answer = await SendOfferToPeerAsync(call.LocalDescription); // your signaling
await call.AcceptAnswerAsync(answer);
await call.WaitForConnectedAsync();
```

`WebRtcAudioCall.AnswerAsync(offerSdp, options)` is the answering counterpart when you
run your own signaling instead of `WebRtcAudioCallEndpoint`.

### Failures

Every failure is a `WebRtcAudioCallException` whose `Reason` says what went wrong:
`OfferRejected`, `AnswerRejected`, `NoCommonCodec`, `IceFailed`, `DtlsFailed`,
`RenegotiationRejected`, `InvalidState`, `UnknownCall` or `Busy`. A call that fails after
it started reports the same reason on `call.Failure` and moves `call.State` to `Failed`.

## Packages

`HPD-RealtimeMedia` references `HPD-Audio.WebRTC` and `HPD-Media.Dtls.BouncyCastle`.
Reference `HPD-Audio.WebRTC` alone to supply your own DTLS implementation through
`WebRtcAudioCallOptions.Dtls`.

```text
dotnet/shared/src/HPD-RealtimeMedia/src/
  HPD.RealtimeMedia            the convenience package: defaults with BouncyCastle DTLS
  HPD.Audio.WebRTC             WebRtcAudioCall, WebRtcAudioCallEndpoint, the media session
  HPD.Media.Dtls.BouncyCastle  DTLS-SRTP handshake
  HPD.Media.WebRTC             SDP negotiation, ICE, STUN, TURN
  HPD.Media.Sdp
  HPD.Media.Srtp
  HPD.Media.Rtp
  HPD.Media.Rtp.Audio
  HPD.Media.Rtp.Audio.Sdp
  HPD.Media.Rtp.Repair
  HPD.Media.Rtcp
  HPD.Media.Rtcp.Feedback
  HPD.Media.Rtcp.Twcc
  HPD.Media.Transport
  HPD.Media.Diagnostics
  HPD.Audio.Codecs
  HPD.Audio.Codecs.G711
  HPD.Audio.Codecs.Opus
  HPD.Audio.Connections
  HPD.Audio.Primitives
  HPD.Buffers
```

Test projects:

```text
dotnet/shared/test/HPD-RealtimeMedia/
  HPD.Buffers.Tests.Ownership
  HPD.Audio.Codecs.Tests.Allocation
  HPD.Audio.Codecs.Opus.Tests
  HPD.Audio.Pump.Tests.Allocation
  HPD.Audio.WebRTC.Tests.Pipeline
  HPD.Media.Architecture.Tests
  HPD.Media.Diagnostics.Tests.Telemetry
  HPD.Media.Dtls.BouncyCastle.Tests      includes the WebRtcAudioCall end-to-end tests
  HPD.Media.Rtp.Tests.Vectors
  HPD.Media.Rtp.Audio.Tests.Vectors
  HPD.Media.Rtp.Audio.Sdp.Tests.Vectors
  HPD.Media.Rtp.Repair.Tests.Vectors
  HPD.Media.Rtcp.Tests.Vectors
  HPD.Media.Rtcp.Feedback.Tests.Vectors
  HPD.Media.Rtcp.Twcc.Tests.Vectors
  HPD.Media.Sdp.Tests.Vectors
  HPD.Media.Srtp.Tests.Vectors
  HPD.Media.Transport.Tests.Datagrams
  HPD.Media.WebRTC.Tests.AotSmoke
  HPD.Media.AotSmoke.App
  HPD.Media.WebRTC.BrowserHarness        manual interop with a real browser
```

## Browser harness

`HPD.Media.WebRTC.BrowserHarness` serves a page where the browser's own WebRTC stack calls
HPD through `WebRtcAudioCallEndpoint`. It covers the browser offering, HPD offering, an ICE
restart mid-call, and `?srtp=gcm` for AES-GCM only:

```bash
dotnet run --project dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness -- --libopus /path/to/libopus.dylib
```

## Contract rules

- Media hot paths use span, memory, caller-provided buffers, and sink APIs.
- Retained pooled memory crossing async, queue, reorder, or fanout boundaries
  carries explicit ownership.
- `HPD.Events.Struct` is the realtime telemetry lane.
- Semantic `HPD.Events` is for lifecycle, integration, diagnostics summaries,
  replay, and tests, not packet or frame movement.
- Public contracts must remain Native AOT-compatible.

## Native AOT smoke

`HPD.Media.AotSmoke.App` is a publishable console smoke artifact that exercises
the AOT-sensitive surfaces without xUnit or reflection-based test infrastructure.
It covers WebRTC signaling JSON, SDP parse/write and typed negotiation,
SDP-to-RTP-audio payload mapping, STUN and TURN messages, RTP/RTCP parse/write,
SRTP protect/unprotect, the DTLS-SRTP handshake and key schedule, WebRTC audio
SDP/ICE setup, the RTP-audio pumps, and a full `WebRtcAudioCall` over loopback with
the endpoint JSON.

Warning-filtered local macOS ARM64 validation:

```bash
dotnet publish './dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.AotSmoke.App/HPD.Media.AotSmoke.App.csproj' --framework net10.0 -c Release -r osx-arm64 /p:PublishAot=true --nologo -m:1 2>&1 | awk 'tolower($0) !~ /warning/ { print }'; exit ${pipestatus[1]}
```
