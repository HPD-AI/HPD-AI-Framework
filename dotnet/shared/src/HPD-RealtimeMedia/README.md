# HPD-RealtimeMedia

HPD-RealtimeMedia is a realtime audio and video call stack for .NET with no native WebRTC or SIP
dependency. It answers and places browser calls over WebRTC (ICE with STUN and TURN, DTLS-SRTP, RTP
and RTCP, SDP offer/answer, ICE restart), joins LiveKit rooms, answers and places phone calls through
a carrier's media streams (Twilio), and SIP calls from trunks, PBXs, and softphones, and hands your
code PCM frames in and out. One handler runs every call, whatever route it arrives on. Browser and
LiveKit calls can also carry a camera and a shared screen (`call.Video`, `call.Screen`), off by
default; SIP calls carry no video. The layers below the call (codecs, RTP, RTCP, SRTP, SDP, ICE, SIP
signaling) are separate packages you can use on their own. Everything is Native AOT-compatible.

## Getting started

Install the ASP.NET Core package, which brings in every call kind and route:

```bash
dotnet add package HPD-RealtimeMedia.AspNetCore
```

Answer browser calls. This server echoes what the caller says:

```csharp
using HPD.Audio.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCalls(async (call, ct) =>
{
    // The call is connected here; returning hangs up.
    await foreach (AudioFrame frame in call.Audio.ReadAsync(ct))
    {
        call.Audio.Outbound.TryWrite(frame);
    }
})
    .AddWebRtc(webrtc => webrtc with { OpenApi = true });

var app = builder.Build();
app.MapCalls(); // POST, PATCH, and DELETE /offer
app.MapOpenApi();    // /openapi/hpd-realtime-media-v3.json
app.Run();
```

And call it from the browser with the client package:

```bash
npm install @hpd/realtime-media-client
```

```ts
import { RealtimeCall, RealtimeMediaError } from '@hpd/realtime-media-client';

const call = await RealtimeCall.connect({ endpoint: '/offer' }); // asks for the microphone
call.on('state', state => console.log(state));
// later: await call.close();
```

The client keeps the call id, trickles late candidates, restarts ICE with the same call when
the connection drops, plays the remote audio, and reads stats. Refusals are
`RealtimeMediaError`s whose `reason` is the server's. `close()` first sends the hang-up
(`DELETE /offer` with the call id, with `keepalive` so it outlives the page), so the server's
call ends at once with `CallEnd.RemoteHungUp`; then it closes the peer connection and
stops the microphone. The hang-up is best effort: a call the server no longer has or a
request that cannot be sent does not stop the close, and `close()` never rejects because of it.

## The handler

`AddCalls` registers one handler for every call. It runs once the call connects (a call that
fails or hangs up first never reaches it), and the call hangs up when it returns. A call that ends
on its own cancels the handler's token and ends `Audio.ReadAsync`. A handler that throws while its
call is up is logged as an error, and its call ends with `CallEnd.HandlerFaulted`.

- `call.From`, `call.To`, and `call.Route` say who called whom and how, on every route: the
  numbers of a phone call, the URIs of a SIP call, and the user `IdentifyCaller` returns for a
  browser call. `Route` is `webrtc`, `twilio`, `sip`, or `sip:` and a trunk name.
- `Audio.ReadAsync` reads the caller's frames; `Audio.Outbound` takes yours, paced by the call.
- `Audio.PlayAsync` plays an `IAudioSource` in real time, converted to the call's format: a
  `WavAudioSource`, `AudioSources.Tone`, `AudioSources.Silence`, or your own. It returns how much
  played and how it ended. `call.Audio.Playback` reports what the far end has been sent or, on carriers
  with marks, has played, and `Audio.ClearAsync` cuts playback off for barge-in.
- `Dtmf.ReadAsync` and `Dtmf.SendAsync` carry DTMF on every call kind.

A handler class gets services from a dependency injection scope created for each call:

```csharp
builder.Services.AddCalls<Agent>();

sealed class Agent(ILogger<Agent> log) : ICallHandler
{
    public async Task HandleAsync(Call call, CancellationToken ct)
    {
        log.LogInformation("Call {Id} from {From} via {Route}", call.Id, call.From, call.Route);
        await call.Audio.PlayAsync(new WavAudioSource("greeting.wav"), ct);
    }
}
```

The `configure` argument of `AddCalls` sets `CallHostOptions`: `MaxCalls` caps
concurrent calls (past it, offers are refused with `busy` and phone calls with the route's busy
answer), `HandlerStart = CallHandlerStart.Admitted` runs the handler before the call
connects, and `CallEnded` reports every call once it closes:

```csharp
builder.Services.AddCalls<Agent>(options => options with { MaxCalls = 50 });
```

## Video

A browser call or a LiveKit call carries video only when its route is given `RtpVideoOptions`.
`RealtimeMediaDefaults.Video` is VP8 through the bundled libvpx:

```csharp
builder.Services.AddCalls<Agent>()
    .AddWebRtc(webrtc => webrtc with { Calls = webrtc.Calls with { Video = RealtimeMediaDefaults.Video } })
    .AddLiveKit(builder.Configuration.GetSection("LiveKit"),
        livekit => livekit with { Calls = livekit.Calls with { Video = RealtimeMediaDefaults.Video } });
```

The handler reads and writes frames. Each frame it reads is its own to dispose:

```csharp
call.Screen.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 1280, MaxHeight = 720, MaxFrameRate = 1 };
await foreach (OwnedVideoFrame picture in call.Screen.ReadAsync(ct))
{
    using (picture)
    {
        Console.WriteLine($"{picture.Frame.Format.Width}x{picture.Frame.Format.Height}");
    }
}
```

**Asking for a size and rate.** `ReceiveRequest` is the whole wish for one video: the largest width and
height, the highest frame rate, or `VideoReceiveRequest.Paused`. Set it at any time; the newest one
wins. The sender gives the nearest size it has, which can be larger: a LiveKit participant that shares a
screen in 960x540 and 1920x1080 sends the second to one who asks for 1280x720. `Statistics` says what comes. A page with HPD's
client follows it, and a LiveKit server is told it. Where the sender does not leave frames out, those
above the rate are dropped here, after decoding.

**A picture that nobody reads is not asked for.** Until the first read, and after no read for
`RtpVideoOptions.UnreadTimeout` (60 s), the sender is told to send nothing and nothing is decoded. A
read that waits counts as reading. The next picture then takes a request, a keyframe and a round trip.
For a picture that must be there at once, start reading early and set `UnreadTimeout = null`.

**Why a picture stands still.** `State.ReceivePause` and `State.SendPause` say it (`VideoPause`). When
several reasons hold, the first in this table shows:

| `VideoPause` | Receiving | Sending |
| --- | --- | --- |
| `Off` | the peer sends nothing, or muted | the peer takes nothing, or the call is not connected |
| `Requested` | this side paused it | the peer paused it |
| `NotRead` | nobody reads it here | |
| `NotWatched` | | nobody in the LiveKit room watches it |
| `Bandwidth` | the LiveKit server holds it back | the link carries none of the wanted sizes |

**Several sizes.** A LiveKit camera is published in up to three sizes and a screen in up to two, by
the size of its first frame, so that each viewer gets the one that fits. `VideoSendOptions.MaxEncodings`
limits them. They cost processor time and upload: measured once at 720p with VP8, three sizes took
17 ms of processor time a frame and one size at 2.5 Mbit/s took 11 ms, and the three targets add up to
about 3.2 Mbit/s where one size takes 2.5. The largest size is turned off first when the link or the
processor cannot carry it. Browser calls send one size.

When HPD stops a size, its viewers in a LiveKit room see a still picture until the server notices and
moves them to a smaller one: about a second for a camera, 2 to 4 seconds for a screen. The same holds when
the link to HPD gets slow: at 300 kbit/s the received picture stood still for 6 to 9 seconds, until the
server had lowered its size, while the voice went on with a gap of up to 0.3 seconds.

**One picture for a whole LiveKit room.** A call's tracks are private, so an avatar written to ten calls
is encoded and sent ten times. A broadcast is encoded and sent once:

```csharp
await using LiveKitRoomBroadcast everyone = await room.OpenBroadcastAsync();
await everyone.PlayAsync(voice, picture);      // an IAudioSource and an IVideoSource, in step
```

See [`livekit-avatar.cs`](examples/livekit-avatar.cs),
[`livekit-watch-screen.cs`](examples/livekit-watch-screen.cs) and
[`HPD-Calls.LiveKit`](src/HPD-Calls.LiveKit/README.md).

**From a page.** With HPD's client, `call.setVideoRequest('camera', { maxWidth: 640 })` asks the server
for less, and `call.setReceiveVideo(true)` starts receiving video during a call. See the
[client's README](../../../../typescript/hpd-realtime-media-client/README.md), which also says where
browsers differ.

**What does not work**

- Receiving simulcast. HPD sends several sizes and receives one.
- A page's own data channels get no answer: a call has no data API.
- H.264 with a browser that has none, as some Firefox builds. HPD brings VP8, which every browser has;
  H.264 needs your own OpenH264 (`HPD-Video.Codecs.OpenH264`).
- A LiveKit size does not come back at once. After a size sent nothing for 500 ms, the server waits
  2 s before it forwards it again; a larger size that was turned off and on is used after 10 s.
- SIP calls carry no video. There is no scalable video coding.

## Phone calls

Each route is added to the builder from configuration and served by the same handler. A
carrier's webhooks and media sockets are mapped by `MapCalls` (under `/phone`), and SIP needs
no mapping:

```csharp
builder.Services.AddCalls<Agent>()
    .AddWebRtc()
    .AddTwilio(builder.Configuration.GetSection("Twilio"))
    .AddSip(builder.Configuration.GetSection("Sip"));

var app = builder.Build();
app.UseWebSockets(); // a carrier's media stream is a WebSocket
app.MapCalls(); // /offer; POST /phone/twilio, its media socket, and /phone/twilio/status
```

```json
{
  "Twilio": { "AccountSid": "AC...", "AuthToken": "...", "PublicBaseUrl": "https://example.ngrok.app" },
  "Sip": {
    "Listen": "0.0.0.0:5060",
    "PublicAddress": "198.51.100.7",
    "Media": { "Ports": "10000-20000" },
    "Trunks": [ { "Name": "telnyx", "Preset": "Telnyx", "UserName": "acme", "Password": "...", "Numbers": [ "+15557654321" ] } ]
  }
}
```

The `Twilio` and `Telnyx` presets fill in the provider's addresses, transports, number format,
and limits from its published documentation; every key you set overrides the preset. Invalid
configuration stops the application at startup with a message naming the key. A SIP-only service
needs no web server: `HPD-RealtimeMedia.Hosting` adds `AddCalls` and `AddSip` to the generic
host.

Carriers sign the public URL they call, byte for byte. Behind a TLS-terminating proxy or tunnel,
set `PublicBaseUrl`, or restore the forwarded scheme and host with `UseForwardedHeaders`. A bad
signature or stream token is a 403 with an empty body. `MapCalls` returns the conventions of
the WebRTC routes (`RequireAuthorization()`, `RequireRateLimiting(...)`); carrier routes stay
anonymous and check every signature.

## Placing calls

`ICallDialer` places a call the same way on every route that can dial. The returned call is
admitted and connecting; the handler runs for it once the far end answers, and a busy or
unanswered call ends with `CallFailure.RemoteBusy` or `NoAnswer`:

```csharp
app.MapPost("/call", async (ICallDialer dialer, DialBody body) =>
{
    // The number travels in the body, not the URL, so it stays out of request logs.
    Call call = await dialer.DialAsync(new CallDialRequest { To = body.To, Route = "sip:telnyx" });
    return Results.Ok(call.Id);
});
```

`CallBridge.RunAsync(browser, phone)` (`HPD-Calls.Bridging`) connects two calls of any kind: voice,
camera, shared screen and its sound pass wherever both calls carry them, converted and kept in step,
and DTMF is forwarded; it hangs up both when either leaves. A browser sees the other side's picture
only if its page asked to receive video.

## A browser without a network

A `WebRtcCall` whose browser stops answering is `Disconnected` after 8 s and waits for it
`WebRtcCallOptions.ReconnectTimeout`, 30 s by default and at most. Then the connection is over, and the call waits
for the page to return with a new one, until `ReturnTimeout` after the last answer (60 s by default), before it fails with
`ice_failed`. Meanwhile it sends no
RTP (RTCP and ICE consent checks go on): playbacks of every audio wait and go on where they were, audio written live is
dropped, pictures start again with a keyframe, and the circuit breaker and the bandwidth estimate do not count the gap. An
ICE restart brings the same call back, over the old network or a new one; a newer restart replaces one that still runs.
A page that closes still ends its call at once. LiveKit rooms have their own recovery and are unchanged.

## Signaling

`MapCalls` serves signaling contract 3.4.0 for each WebRTC route. Offers and candidates use
pipecat's SmallWebRTC JSON, so its clients also work unchanged:

- `POST /offer` with `{sdp, sections, type, pc_id, restart_pc, resume_token}` answers a new call, or renegotiates the
  call named by `pc_id` (an ICE restart included). The answer to a new call has a `resume_token`, which HPD's client sends
  with every request; the server then refuses one without it (`resume_denied`, 403). `restart_pc` with the token brings a
  page back to its call over a new connection. Without a token, or for a call that is gone, it gets a new call.
  `sections` says what the SDP's sections are by `mid` (`voice`, `camera`, `screen`, `screenAudio`), and the answer
  has it too; a page that shares a screen or its sound must send it
  ([HPD-Calls.WebRTC](src/HPD-Calls.WebRTC/README.md#sections)).
- `PATCH /offer` with `{pc_id, candidates: [{candidate, sdp_mid, sdp_mline_index}]}` adds
  trickled candidates; an empty `candidate` marks the end.
- `DELETE /offer` with `{pc_id}` hangs up: the call ends with `CallEnd.RemoteHungUp`, and
  the 204 comes back once the host has removed it. An id the endpoint does not run is
  `unknown_call` (404).
- Refusals are `application/problem+json` with a `reason`, such as `offer_rejected`,
  `no_common_codec`, `ice_failed`, `unknown_call` (404), `busy` (409), or `invalid_request`.

Without ASP.NET Core, call `WebRtcCallEndpoint.HandleOfferAsync`, `HandleCandidatesAsync`,
and `HandleHangUpAsync` from any web framework (`WebRtcCallJsonContext` has the JSON), and
`CarrierCallEndpoint.HandleWebhookAsync`, `AuthorizeMediaSocket`, and `RunMediaSocketAsync` for
carriers, passing each request's URL as received.

## Settings

`RealtimeMediaDefaults.WebRtc` gives BouncyCastle DTLS and the codecs Opus, then PCMU. Opus
comes from the libopus that `HPD-Audio.Codecs.Opus.Native` bundles, so nothing needs
installing. A WebRTC route's options come from `AddWebRtc(builder.Configuration.GetSection("WebRtc"))`
or from code (`IceServerOptions` and `IceGatheringPolicy` are in `HPD.Media.WebRTC`):

```csharp
builder.Services.AddCalls<Agent>()
    .AddWebRtc(webrtc => webrtc with
    {
        Calls = webrtc.Calls with
        {
            Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()], // G.711 only (RtpAudioCodec is in HPD.Audio.Rtp)
            IceServers = new[] { new IceServerOptions { Uri = new Uri("turn:turn.example.com:3478"), Username = "u", Credential = "p" } },
            IcePolicy = IceGatheringPolicy.RelayOnly                // TURN only
        }
    });
```

Codecs are listed in preference order. On a platform without a bundled libopus, the defaults
fall back to PCMU; `RealtimeMediaDefaults.OpusVersion` says which libopus loaded, if any.
`RealtimeMediaDefaults.Sip` gives the codecs SIP trunks and PBXs carry: PCMU, then PCMA. A call
keeps one audio format for its whole life and converts between mono and stereo at its edge.

## Failures

Every failure is a `CallException` (in `HPD.Calls`) whose `Reason`, an
`CallFailure`, says what went wrong: a refusal such as `OfferRejected`, `NoCommonCodec`,
`Busy`, or `InvalidRequest`; a transport failure such as `IceFailed` or `DtlsFailed`; or a call
outcome such as `RemoteBusy`, `NoAnswer`, `Declined`, `NotFound`, `Unreachable`, or
`AuthenticationFailed`. A call that fails after it started reports the same reason on
`call.Failure` and moves `call.State` to `Failed`.

## Observability

With `AddCalls`, the routes log through the application's logging (`[LoggerMessage]` events
with stable ids; phone numbers and URIs only at Debug unless `LogCallerIdentity` is set; secrets
never), record metrics on the meter `HPD.RealtimeMedia` (`hpd.calls.active`, `hpd.calls.admitted`,
`hpd.calls.ended`, `hpd.call.setup.duration`, and more, with bounded tags), and trace each call's
setup on the activity source `HPD.RealtimeMedia`. `AddHealthChecks().AddCalls()` adds the
`calls-host` and `sip-{name}` health checks. At startup each SIP endpoint logs a summary and
warns about configuration that loses audio, such as a wildcard listener with no `PublicAddress`.

```csharp
builder.Services.AddHealthChecks().AddCalls();
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter("HPD.RealtimeMedia"))
    .WithTracing(tracing => tracing.AddSource("HPD.RealtimeMedia"));
```

## Examples

`examples/` holds runnable file-based apps for each scenario: browser calls, a Twilio number, a
SIP trunk on the generic host, dialing and bridging, transfers, observability, and Native AOT.
`examples/README.md` lists them.

## Clients

Clients are generated from one contract, so every language gets the same API:

```text
MapCalls (AddWebRtc with OpenApi)
                     ->  contracts/hpd-realtime-media-v3.json  (OpenAPI 3.1, committed)
                     ->  tools/HPD-RealtimeMedia.SDK.Contract  (reader, validator, IR: sdk-ir.json)
                     ->  hpd-realtime-media-sdk --target <language>
                     ->  generated models and operations + that language's hand-written runtime
```

- TypeScript (`typescript/hpd-realtime-media-client`, `@hpd/realtime-media-client`) is the
  first target. Python, Go, and C# are planned targets over the same IR.
- The contract has three operations on one path: `SendOffer` (POST), `SendCandidates`
  (PATCH), and `HangUp` (DELETE); the reader refuses a document that differs.
- `contracts/conformance/signaling.json` holds 29 fixtures every client runs, and the server's
  tests check the same fixtures against its own types and endpoint.
- Tests keep the chain honest: the served document must equal the committed contract, and the
  committed client must equal a fresh generation.

After changing the signaling surface, regenerate in order:

```bash
HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.AspNetCore.Tests -f net11.0
```

```bash
dotnet run --project dotnet/shared/src/HPD-RealtimeMedia/tools/HPD-RealtimeMedia.SDK.Generator -- --target typescript --input dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v3.json --output typescript/hpd-realtime-media-client
```

## Packages

`HPD-RealtimeMedia` holds every call kind and route with working defaults: WebRTC with
BouncyCastle DTLS, Opus (bundled libopus), G.711 and VP8 (bundled libvpx), LiveKit rooms, SIP,
carriers with Twilio, and `CallBridge`.
`HPD-RealtimeMedia.Hosting` adds it to the generic host; `HPD-RealtimeMedia.AspNetCore` adds
browser and carrier routes in ASP.NET Core on top of that. Reference `HPD-Calls.WebRTC` alone to
supply your own DTLS implementation through `WebRtcCallOptions.Dtls`.

```text
dotnet/shared/src/HPD-RealtimeMedia/src/
  HPD.RealtimeMedia             the convenience package: every call kind and route, RealtimeMediaDefaults
  HPD.RealtimeMedia.Hosting     AddCalls, AddSip, ICallDialer, health checks, on the generic host
  HPD.RealtimeMedia.AspNetCore  AddWebRtc, AddTwilio, AddCarriers, MapCalls, CallProblem, the OpenAPI contract
  HPD.Calls                     Call, CallHost, ICallHandler, ICallDialer, CallAudio, CallDtmf
  HPD.Calls.WebRTC              WebRtcCall (on a WebRtcPeerConnection), WebRtcCallEndpoint
  HPD.Calls.LiveKit             LiveKitRooms, LiveKitRoom, LiveKitCall, LiveKitRoomBroadcast
  HPD.Calls.Sip                 SipEndpoint, SipCall, trunks and presets, the SIP SDP profile and media
  HPD.Calls.Carriers            CarrierCall, CarrierCallEndpoint, the Carrier base for providers
  HPD.Calls.Carriers.Twilio     TwilioCarrier and Twilio Media Streams
  HPD.Calls.Bridging            CallBridge
  HPD.Audio.Rtp                 AudioPipeline, RtpAudioMediaMap, the RTP audio decoders, jitter buffer and DTMF
  HPD.Calls.Rtp                 RtpCall, RtpAudioCodec, the base of calls whose audio runs on an AudioPipeline
  HPD.Media.RtpTransport        RtpTransport, RtpSender, RtpReceiver: SSRCs, keying, RTCP, NACK and RTX, congestion feedback, pacing and demultiplexing over one path
  HPD.Media.Congestion          CongestionController, BitrateAllocator, RtcpCircuitBreaker: the bandwidth estimate, its allocation, and RFC 8083
  HPD.Audio.Primitives          frames, sources and sinks, AudioSources, WavAudioSource
  HPD.Audio.Resampling          AudioResampler and the resampling sink, source, and view sink
  HPD.Audio.VoiceActivity       IVoiceActivityDetector, the energy detector, VoiceActivityEndpointer, VoiceActivityMonitor
  HPD.Audio.VoiceActivity.Silero  Silero VAD over ONNX Runtime
  HPD.Audio.TurnDetection       IEndOfTurnDetector, EndOfTurnRequest, EndOfTurnResult
  HPD.Audio.TurnDetection.SmartTurn  Smart Turn v3 over ONNX Runtime
  HPD.Audio.Codecs              codec contracts, L16, PcmLossConcealer
  HPD.Audio.Codecs.G711
  HPD.Audio.Codecs.Opus
  HPD.Audio.Codecs.Opus.Native  libopus 1.5.2 built from pinned upstream source, per RID
  HPD.Media.Sip                 SIP signaling: messages, transports, DNS, transactions, dialogs, digest
  HPD.Media.Dtls.BouncyCastle   DTLS-SRTP handshake
  HPD.Media.WebRTC              WebRtcPeerConnection (bundled transceivers, DTLS, SRTP per SSRC), SDP negotiation, ICE, STUN, TURN
  HPD.Media.Stun                the STUN message codec
  HPD.Media.LiveKit             the LiveKit room client and server API
  HPD.Media.Sctp                SCTP for data channels
  HPD.Media.Rtp.Video           the VP8 and H.264 payload formats
  HPD.Media.Rtp.Video.Sdp       their SDP
  HPD.Video.Primitives          video frames, frame pipes and pools
  HPD.Video.Codecs              video codec contracts
  HPD.Video.Codecs.Vpx          VP8 through libvpx
  HPD.Video.Codecs.Vpx.Native   libvpx, per RID
  HPD.Video.Codecs.OpenH264     H.264 through an OpenH264 library you supply
  HPD.Video.Pipeline            VideoPipeline: encoding, sizes, decoding, playout
  HPD.Media.Sdp
  HPD.Media.Sdes                a=crypto lines (SDES, RFC 4568): parse, format, and SRTP material
  HPD.Media.Srtp
  HPD.Media.Rtp
  HPD.Media.Rtp.Audio
  HPD.Media.Rtp.Audio.Sdp
  HPD.Media.Rtp.Repair
  HPD.Media.Rtcp
  HPD.Media.Rtcp.Feedback
  HPD.Media.Rtcp.Twcc
  HPD.Media.Transport
  HPD.Media.Diagnostics         per-packet telemetry as struct events
  HPD.Buffers
```

The test projects are listed in `dotnet/shared/test/HPD-RealtimeMedia/README.md`.

## Voice activity and end of turn

Four packages tell when a speaker starts, pauses and finishes, with no agent types. The two base
packages have no native dependencies; the two model packages add ONNX Runtime.

- `HPD-Audio.VoiceActivity`: `IVoiceActivityDetector` (fixed frames of 16 kHz mono float, a score
  from 0 to 1), `EnergyVoiceActivityDetector` (the fallback without a model),
  `VoiceActivityEndpointer` (speech started, stopped and resumed, the end-of-turn check after
  200 ms of silence, the silence-only timeout after 800 ms, and an optional maximum turn, all on the
  stream's own clock) and `VoiceActivityMonitor` (PCM16 `AudioFrame`s at any supported rate to
  events, keeping the last 8 s of 16 kHz audio).
- `HPD-Audio.VoiceActivity.Silero`: Silero VAD 6.2, 32 ms frames, one shared model and one detector
  per stream.
- `HPD-Audio.TurnDetection`: `IEndOfTurnDetector`, with `EndOfTurnRequest` (the last 8 s of 16 kHz
  audio, transcript, last assistant text, language) and `EndOfTurnResult` (probability, eager).
- `HPD-Audio.TurnDetection.SmartTurn`: Pipecat Smart Turn v3, on Whisper log-mel features of the last
  8 s.

```csharp
using var vad = new SileroVoiceActivityModel(new() { ModelPath = "models/silero_vad.onnx" });
using var monitor = new VoiceActivityMonitor(vad.CreateDetector());
using var smartTurn = new SmartTurnDetector(new() { ModelPath = "models/smart-turn-v3.2-cpu.onnx" });
var events = new List<VoiceActivityEvent>();

monitor.Write(frame, events);
foreach (VoiceActivityEvent e in events)
{
    if (e.Kind == VoiceActivityEventKind.EndOfTurnCheck)
    {
        EndOfTurnResult result = await smartTurn.DetectAsync(
            new EndOfTurnRequest { Audio = monitor.GetRecentAudio(EndOfTurnAudio.MaximumDuration) }, ct);
        if (result.Probability >= 0.5) monitor.Endpointer.EndTurn();          // the turn is over
        else monitor.Endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(1.5)); // wait through the hesitation
    }
    else if (e.Kind == VoiceActivityEventKind.SilenceTimeout)
    {
        // The turn ended on silence alone.
    }
}
events.Clear();
```

The packages never download a model: pass `ModelPath`, or place the file at
`hpd-models/<file>` beside the application. A missing model throws `FileNotFoundException` saying
which file to get and where. Shipping the model files in the packages is pending; each package README
says where they plug in.

## Browser harness

`HPD.Media.WebRTC.BrowserHarness` serves a page where the browser's own WebRTC stack calls
HPD through the TypeScript client and `MapCalls`. It covers the browser offering, HPD
offering, an ICE restart mid-call, and `?srtp=gcm` for AES-GCM only. Build the client first
(`npm install && npm run build` in `typescript/hpd-realtime-media-client`):

```bash
dotnet run --project dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness
```

## Native libopus

`HPD-Audio.Codecs.Opus.Native` carries libopus for macOS (arm64, x64), Linux (x64, arm64), and
Windows (x64), built by `pack/prepare-libopus.cs` from the pinned upstream release:

```bash
dotnet run --file dotnet/shared/src/HPD-RealtimeMedia/src/HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs -- --output-root dotnet/shared/src/HPD-RealtimeMedia/src/HPD-Audio.Codecs.Opus.Native/obj/OpusPack
```

The script checks the tarball's published SHA-256, compiles upstream's `Makefile.unix` sources
with the host's C compiler, loads each library it can run to check its version, and records
every digest in `libopus-manifest.json`. Run it on each platform into the same folder; packing
fails until every RID is staged. Builds and tests in this repository use whatever is staged,
and the Opus tests run on it.

## Contract rules

- Media hot paths use span, memory, caller-provided buffers, and sink APIs.
- Retained pooled memory crossing async, queue, reorder, or fanout boundaries
  carries explicit ownership.
- Per-packet and per-frame telemetry stays in `HPD-Media.Diagnostics`' struct events. Logs,
  metrics, and traces cover call lifecycle, never packet or frame movement.
- Public contracts must remain Native AOT-compatible.

## Native AOT smoke

`HPD.Media.AotSmoke.App` is a publishable console smoke artifact that exercises
the AOT-sensitive surfaces without xUnit or reflection-based test infrastructure.
It covers WebRTC signaling JSON, SDP parse/write and typed negotiation,
SDP-to-RTP-audio payload mapping, STUN and TURN messages, RTP/RTCP parse/write,
SRTP protect/unprotect, the DTLS-SRTP handshake and key schedule, WebRTC audio
SDP/ICE setup, two bundled `WebRtcPeerConnection`s with two audio
transceivers each and an `AudioPipeline` on every transceiver
(audio both ways on both m-lines), a peer connection refusing a mismatched fingerprint,
relay-only peer connections through TURN over TCP and TLS, media session pairs (an `RtpTransport` and an `AudioPipeline`) with
`RtpKeying.None`, L16 session pairs, a session pair with the jitter buffer and pacing on, `RtpKeying.Sdes` session
pairs for all eight SDES suites, a latching session behind a UDP relay, two `SipRtpMedia`
bindings negotiated by `SipSdpNegotiator` (with an RFC 4733 digit, hold, and resume), the DTMF
tone generator into the detector for all 16 keys, RFC 3389 comfort noise, the resampler, a
the energy voice activity detector and
endpointer through `VoiceActivityMonitor` with an `IEndOfTurnDetector` asked at the end-of-turn check, a
full `WebRtcCall` over loopback through `CallHost` and `WebRtcCallEndpoint`,
RFC 4733 digits between two `WebRtcCall`s, a Twilio carrier call through
`CarrierCallEndpoint` over a loopback WebSocket, a `CallBridge` between 8 kHz mono and 48 kHz
stereo legs, SIP signaling over UDP, TCP, and TLS with digest registration and RFC 3263 DNS, SIP
calls between `SipEndpoint`s (hold, resume, a blind transfer, and a 486), and the generic host
with `AddCalls` and two SIP endpoints from configuration placing one call, with its metrics
recorded.

Local macOS ARM64 validation. The command prints every warning, IL trim and AOT warnings
included, and hides only the linker's notice about the clang module cache (`clang/ModuleCache`
and "built with -gmodules"), which comes from the macOS SDK, not from this code. A clean publish
prints no `warning IL` line:

```bash
dotnet publish './dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.AotSmoke.App/HPD.Media.AotSmoke.App.csproj' --framework net10.0 -c Release -r osx-arm64 /p:PublishAot=true --nologo -m:1 2>&1 | grep -v -e 'clang/ModuleCache' -e 'built with -gmodules'; exit ${pipestatus[1]}
```
