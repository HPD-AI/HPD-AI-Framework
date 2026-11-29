# HPD-RealtimeMedia

HPD-RealtimeMedia is a WebRTC audio stack for .NET with no native WebRTC dependency.
It answers and places browser-compatible audio calls (ICE with STUN and TURN, DTLS-SRTP,
RTP and RTCP, SDP offer/answer, ICE restart) and hands your code PCM frames in and out.
The layers below the call (codecs, RTP, RTCP, SRTP, SDP, ICE) are separate packages you
can use on their own. Everything is Native AOT-compatible.

## Getting started

Install the convenience package and the ASP.NET Core mapping:

```bash
dotnet add package HPD-RealtimeMedia
dotnet add package HPD-RealtimeMedia.AspNetCore
```

Answer browser calls. This server echoes what the caller says:

```csharp
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddWebRtcAudioCallOpenApi();
var app = builder.Build();

await using var calls = new AudioCallHost(async (call, ct) =>
{
    await call.WaitForConnectedAsync(ct);
    while (true)
    {
        AudioReadResult frame = await call.InboundAudio!.ReadAsync(ct);
        if (!frame.HasFrame)
        {
            return; // The call ended.
        }

        call.OutboundAudio!.TryWrite(frame.Frame);
    }
});
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc);

app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.MapOpenApi();                // /openapi/hpd-realtime-media-v2.json
app.Run();
```

And call it from the browser with the client package:

```bash
npm install @hpd/realtime-media-client
```

```ts
import { RealtimeAudioCall, RealtimeMediaError } from '@hpd/realtime-media-client';

const call = await RealtimeAudioCall.connect({ endpoint: '/offer' }); // asks for the microphone
call.on('state', state => console.log(state));
// later: await call.close();
```

The client keeps the call id, trickles late candidates, restarts ICE with the same call when
the connection drops, plays the remote audio, and reads stats. Refusals are
`RealtimeMediaError`s whose `reason` is the server's. `close()` first sends the hang-up
(`DELETE /offer` with the call id, with `keepalive` so it outlives the page), so the server's
call ends at once with `AudioCallEnd.RemoteHungUp`; then it closes the peer connection and
stops the microphone. The hang-up is best effort: a call the server no longer has or a
request that cannot be sent does not stop the close, and `close()` never rejects because of it.

`AudioCallHost` runs the handler once per call; the endpoint admits calls into it. Return
from the handler to hang up. A call that fails or closes ends on its own: the handler's token
is cancelled and `InboundAudio` reports no more frames. A handler that throws before its call
ends is reported through `AudioCallHostOptions.HandlerFailed` (by default `Trace.TraceError`)
and the call ends. Frames written to `OutboundAudio` before the call connects are dropped, not
queued. Handlers receive an `AudioCall`; cast to `WebRtcAudioCall` only for WebRTC members.

`AudioCallHostOptions.MaxCalls` caps concurrent calls; past it, offers are refused with
`busy`. For one call at a time:

```csharp
await using var calls = new AudioCallHost(handler, new AudioCallHostOptions { MaxCalls = 1 });
```

Several endpoints, for example `/offer` and `/gcm/offer` with different options, share one
host and map side by side with `app.MapWebRtcAudioCalls(gcm, "/gcm/offer")`. Disposing an
endpoint ends the calls it admitted; disposing the host ends every call.

### Signaling

`MapWebRtcAudioCalls` serves signaling contract 2.3.0. Offers and candidates use pipecat's
SmallWebRTC JSON, so its clients also work unchanged:

- `POST /offer` with `{sdp, type, pc_id, restart_pc}` answers a new call, or renegotiates the
  call named by `pc_id` (an ICE restart included). `restart_pc` replaces a call the server lost.
- `PATCH /offer` with `{pc_id, candidates: [{candidate, sdp_mid, sdp_mline_index}]}` adds
  trickled candidates; an empty `candidate` marks the end.
- `DELETE /offer` with `{pc_id}` hangs up: the call ends with `AudioCallEnd.RemoteHungUp`, and
  the 204 comes back once the host has removed it. An id the endpoint does not run is
  `unknown_call` (404).
- Refusals are `application/problem+json` with a `reason`: `offer_rejected`,
  `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`,
  `renegotiation_rejected`, `invalid_state`, `unknown_call` (404), `busy` (409), or
  `invalid_request`.

Without ASP.NET Core, call `WebRtcAudioCallEndpoint.HandleOfferAsync`,
`HandleCandidatesAsync`, and `HandleHangUpAsync` from any web framework;
`WebRtcAudioCallJsonContext` has the JSON.

### Settings

`RealtimeMediaDefaults.WebRtc` gives BouncyCastle DTLS and the codecs Opus, then PCMU. Opus
comes from the libopus that `HPD-Audio.Codecs.Opus.Native` bundles, so nothing needs
installing. Change the options with `with` (`IceServerOptions` and `IceGatheringPolicy` are in
`HPD.Media.WebRTC`):

```csharp
WebRtcAudioCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()], // G.711 only (RtpAudioCodec is in HPD.Audio.Rtp)
    IceServers = new[] { new IceServerOptions { Uri = new Uri("turn:turn.example.com:3478"), Username = "u", Credential = "p" } },
    IcePolicy = IceGatheringPolicy.RelayOnly,     // TURN only
    AdvertisedAddress = IPAddress.Parse("203.0.113.7")
};
```

Codecs are listed in preference order. On a platform without a bundled libopus, the defaults
fall back to PCMU; `RealtimeMediaDefaults.OpusVersion` says which libopus loaded, if any. To
use another libopus build, create the factory with `LibOpusOptions.LibraryPath` and pass
`RtpAudioCodec.Opus(new OpusCodecFactory(factory))`.

`RealtimeMediaDefaults.Sip` gives `SipAudioCallOptions` with the codecs SIP trunks and PBXs
carry: PCMU, then PCMA. Opus is not in the SIP default, since providers do not carry it end
to end; set it on a trunk that does. A call keeps one audio format for its whole life, so a
stereo codec may sit beside G.711: the call converts between mono and stereo at its edge.

```csharp
SipAudioCallOptions sip = RealtimeMediaDefaults.Sip with
{
    Encryption = SipMediaEncryption.BestEffort,                 // SDES-SRTP where the trunk offers it (HPD.Audio.Sip)
    AdvertisedAddress = IPAddress.Parse("203.0.113.7")
};
```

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

Every failure is an `AudioCallException` (in `HPD.Audio.Calls`) whose `Reason`, an `AudioCallFailure`, says what went wrong:
`OfferRejected`, `AnswerRejected`, `NoCommonCodec`, `IceFailed`, `DtlsFailed`,
`RenegotiationRejected`, `InvalidState`, `UnknownCall`, `Busy` or `InvalidRequest`. A call that fails after
it started reports the same reason on `call.Failure` and moves `call.State` to `Failed`.

### Phone calls

`MapCarrierCalls` answers phone calls from a carrier's media streams into the same
`AudioCallHost`. Provider packages add their carrier to the builder, for example `AddTwilio`
from `HPD-Audio.Carriers.Twilio`; the ASP.NET Core package names no provider:

```csharp
app.UseWebSockets(); // media streams arrive over WebSockets

app.MapCarrierCalls(calls, "/phone", carriers =>
{
    carriers.PublicBaseUrl = "https://example.ngrok.app"; // the URL the carrier calls
    carriers.AddTwilio(new TwilioCarrierOptions { AccountSid = sid, AuthToken = token });
});
```

For each carrier, `MapCarrierCalls` maps:

- `POST /phone/{carrier}`: the call webhook. A signed webhook gets the carrier's answer, which
  points the media stream at `wss://{public host}/phone/{carrier}/media/{token}` with a
  single-use token bound to the call. A host at `MaxCalls` answers with the carrier's busy reject.
- `GET /phone/{carrier}/media/{token}`: the media WebSocket. The token and the upgrade signature
  are checked before the upgrade; the call then runs in the host until it ends.
- `POST /phone/{carrier}/{path}` for each of the carrier's `ExtraWebhookPaths`, such as a call
  status callback.

A bad signature or token is a 403 with an empty body. A webhook that is not an
`application/x-www-form-urlencoded` form of at most 64 KB, and a media request without a
WebSocket upgrade, are `invalid_request` problems (400). The routes are tagged `CarrierCalls`
and stay out of the OpenAPI contract. When the application stops, the endpoint ends its calls
with `AudioCallEnd.HostStopped` and disposes the carriers. To own the endpoint yourself, build a
`CarrierCallEndpoint` and map it with `app.MapCarrierCalls(endpoint, "/phone")`.

Carriers sign the public URL they call, byte for byte. Behind a TLS-terminating proxy or tunnel,
set `PublicBaseUrl`. Without it the URL is rebuilt from the request (scheme, host, path base,
path, and the raw query), which matches only when `UseForwardedHeaders` restores
`X-Forwarded-Proto` and `X-Forwarded-Host` from known proxies.

Without ASP.NET Core, call `CarrierCallEndpoint.HandleWebhookAsync`,
`HandleExtraWebhookAsync`, `AuthorizeMediaSocket`, and `RunMediaSocketAsync` from any web
framework, passing each request's URL as received.

## Clients

Clients are generated from one contract, so every language gets the same API:

```text
MapWebRtcAudioCalls  ->  contracts/hpd-realtime-media-v2.json  (OpenAPI 3.1, committed)
                     ->  tools/HPD-RealtimeMedia.SDK.Contract  (reader, validator, IR: sdk-ir.json)
                     ->  hpd-realtime-media-sdk --target <language>
                     ->  generated models and operations + that language's hand-written runtime
```

- TypeScript (`typescript/hpd-realtime-media-client`, `@hpd/realtime-media-client`) is the
  first target. Python, Go, and C# are planned targets over the same IR.
- The contract has three operations on one path: `SendOffer` (POST), `SendCandidates`
  (PATCH), and `HangUp` (DELETE); the reader refuses a document that differs.
- `contracts/conformance/signaling.json` holds 19 fixtures every client runs, and the server's
  tests check the same fixtures against its own types and endpoint.
- Tests keep the chain honest: the served document must equal the committed contract, and the
  committed client must equal a fresh generation.

After changing the signaling surface, regenerate in order:

```bash
HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.AspNetCore.Tests -f net11.0
```

```bash
dotnet run --project dotnet/shared/src/HPD-RealtimeMedia/tools/HPD-RealtimeMedia.SDK.Generator -- --target typescript --input dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v2.json --output typescript/hpd-realtime-media-client
```

## Packages

`HPD-RealtimeMedia` references `HPD-Audio.WebRTC`, `HPD-Media.Dtls.BouncyCastle`,
`HPD-Audio.Codecs.Opus`, and `HPD-Audio.Codecs.Opus.Native`.
Reference `HPD-Audio.WebRTC` alone to supply your own DTLS implementation through
`WebRtcAudioCallOptions.Dtls`.

```text
dotnet/shared/src/HPD-RealtimeMedia/src/
  HPD.RealtimeMedia            the convenience package: defaults with BouncyCastle DTLS
  HPD.RealtimeMedia.AspNetCore MapWebRtcAudioCalls, MapCarrierCalls, AudioCallProblem, and the OpenAPI contract
  HPD.Audio.WebRTC             WebRtcAudioCall, WebRtcAudioCallEndpoint, DTLS-SRTP keying
  HPD.Audio.Rtp                RtpAudioCall, RtpAudioSession, RtpAudioCodec, the RTP audio pumps
  HPD.Audio.Sip                SipSdpNegotiator (the SIP SDP offer/answer profile) and SipRtpMedia
  HPD.Audio.Calls              AudioCall, AudioCallHost, AudioCallState, AudioCallException
  HPD.Media.Dtls.BouncyCastle  DTLS-SRTP handshake
  HPD.Media.WebRTC             SDP negotiation, ICE, STUN, TURN
  HPD.Media.Sdp
  HPD.Media.Sdes               a=crypto lines (SDES, RFC 4568): parse, format, and SRTP material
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
  HPD.Audio.Codecs             codec contracts, L16, PcmLossConcealer
  HPD.Audio.Codecs.G711
  HPD.Audio.Codecs.Opus
  HPD.Audio.Codecs.Opus.Native libopus 1.5.2 built from pinned upstream source, per RID
  HPD.Audio.Resampling         AudioResampler and the resampling sink, source, and view sink
  HPD.Audio.Primitives
  HPD.Buffers
```

Test projects:

```text
dotnet/shared/test/HPD-RealtimeMedia/
  HPD.Buffers.Tests.Ownership
  HPD.Audio.Codecs.Tests.Allocation
  HPD.Audio.Codecs.Opus.Tests
  HPD.Audio.Resampling.Tests
  HPD.Audio.Pump.Tests.Allocation
  HPD.Audio.Calls.Tests
  HPD.Audio.Rtp.Tests.Pipeline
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
  HPD.RealtimeMedia.AspNetCore.Tests    the HTTP mappings (signaling and carrier calls) and the committed contract
  HPD.RealtimeMedia.Sdk.Tests            contract reader, client drift, server-side conformance
  HPD.Media.WebRTC.BrowserHarness        manual interop with a real browser
```

## Browser harness

`HPD.Media.WebRTC.BrowserHarness` serves a page where the browser's own WebRTC stack calls
HPD through the TypeScript client and `MapWebRtcAudioCalls`. It covers the browser offering, HPD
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
SDP/ICE setup, the RTP-audio pumps, `RtpAudioSession` pairs keyed with
`DtlsSrtpKeying` (including a refused fingerprint) and with `RtpKeying.None`, L16
session pairs (16 kHz mono, and 48 kHz stereo split into several packets per frame), a
session pair with the jitter buffer and pacing on, `RtpKeying.Sdes` session pairs over
loopback UDP for all eight SDES suites (`a=crypto` lines formatted, parsed, and turned into
SRTP material, with an MKI in one direction), a latching session that follows a peer behind a
UDP relay with another source port, two `SipRtpMedia` bindings negotiated by
`SipSdpNegotiator` (PCMU with telephone-event and SDES, audio both ways, an RFC 4733 digit, a
`sendonly` hold, and resume), the DTMF tone generator through mu-law and A-law into the
detector for all 16 keys, RFC 3389 comfort noise (white and shaped) at its level, the
resampler (a 1 kHz tone 8 kHz to 48 kHz and back within 0.1 dB), and a
full `WebRtcAudioCall` over loopback through `AudioCallHost` and
`WebRtcAudioCallEndpoint` with the endpoint JSON, two `WebRtcAudioCall`s exchanging RFC 4733
digits read as `DtmfEvent`s, a Twilio carrier call through
`CarrierCallEndpoint` over a loopback WebSocket (signatures, TwiML, stream tokens,
media, DTMF both ways (digits to the caller as in-band tones), marks, clear, stop, and a
REST hang-up against a fake API), and an `AudioBridge` between 8 kHz mono and 48 kHz stereo
legs.

Warning-filtered local macOS ARM64 validation:

```bash
dotnet publish './dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.AotSmoke.App/HPD.Media.AotSmoke.App.csproj' --framework net10.0 -c Release -r osx-arm64 /p:PublishAot=true --nologo -m:1 2>&1 | awk 'tolower($0) !~ /warning/ { print }'; exit ${pipestatus[1]}
```
