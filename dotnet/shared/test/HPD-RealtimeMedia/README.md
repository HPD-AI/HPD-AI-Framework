# HPD-RealtimeMedia Tests

Realtime media test projects live here:

```text
HPD.Buffers.Tests.Ownership
HPD.Audio.Calls.Tests                 AudioCallHost admission, handler lifetime, call state
HPD.Audio.Codecs.Tests.Allocation
HPD.Audio.Codecs.Opus.Tests
HPD.Audio.Resampling.Tests            AudioResampler response, streaming, and the adapters
HPD.Audio.Pump.Tests.Allocation
HPD.Audio.Rtp.Tests.Pipeline          RtpAudioSession, the RTP audio pumps, RTCP
HPD.Media.Architecture.Tests
HPD.Media.Diagnostics.Tests.Telemetry
HPD.Media.Dtls.BouncyCastle.Tests     includes the WebRtcAudioCall end-to-end tests
HPD.Media.Rtp.Tests.Vectors
HPD.Media.Rtp.Audio.Tests.Vectors
HPD.Media.Rtp.Audio.Sdp.Tests.Vectors
HPD.Media.Rtp.Repair.Tests.Vectors
HPD.Media.Rtcp.Tests.Vectors
HPD.Media.Rtcp.Feedback.Tests.Vectors
HPD.Media.Rtcp.Twcc.Tests.Vectors
HPD.Media.Sdp.Tests.Vectors
HPD.Media.Sip.Tests                   the SIP signaling core (HPD.Media.Sip)
HPD.Media.Srtp.Tests.Vectors
HPD.Media.Stun.Tests.Vectors          the STUN codec against RFC 5769
HPD.Media.Transport.Tests.Datagrams
HPD.Media.WebRTC.Tests.AotSmoke
HPD.Media.AotSmoke.App
HPD.RealtimeMedia.AspNetCore.Tests    the HTTP mapping (POST, PATCH, DELETE) and contracts/hpd-realtime-media-v2.json
HPD.RealtimeMedia.Sdk.Tests           contract reader, client drift, server-side conformance (19 fixtures)
HPD.Media.WebRTC.BrowserHarness       manual interop with a real browser
```

`Shared/` holds sources compiled into several test projects as links: `RelayingTurnServer.cs` (a
relaying TURN server), `ManualTimeProvider.cs` (a clock whose timers fire only when advanced), and
`Sip/` (`ScriptedSipPeer` and `SipWireMessage`, the independent SIP oracle, which never references
`HPD.Media.Sip`).

The committed signaling contract is `dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v2.json`
(version 2.2.0: `SendOffer`, `SendCandidates`, and `HangUp` on one path). The conformance
fixtures in `contracts/conformance/signaling.json` (19) run in the TypeScript client
(`npm test` in `typescript/hpd-realtime-media-client`) and in `HPD.RealtimeMedia.Sdk.Tests`.
After an intended change to the signaling surface, rewrite it from the served document, then
regenerate the TypeScript client from it:

```bash
HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.AspNetCore.Tests -f net11.0
dotnet run --project dotnet/shared/src/HPD-RealtimeMedia/tools/HPD-RealtimeMedia.SDK.Generator -- --target typescript --input dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v2.json --output typescript/hpd-realtime-media-client
```

Build and test output should filter warning lines when possible so failures
remain easy to read during implementation.

The AOT smoke app is intentionally separate from xUnit. Use it when validating
Native AOT publishability:

```bash
dotnet publish './dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.AotSmoke.App/HPD.Media.AotSmoke.App.csproj' --framework net10.0 -c Release -r osx-arm64 /p:PublishAot=true --nologo -m:1 2>&1 | awk 'tolower($0) !~ /warning/ { print }'; exit ${pipestatus[1]}
```
