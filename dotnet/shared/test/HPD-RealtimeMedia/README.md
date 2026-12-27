# HPD-RealtimeMedia Tests

Realtime media test projects live here:

```text
HPD.Buffers.Tests.Ownership
HPD.Audio.Primitives.Tests            AudioSources, WavAudioSource
HPD.Calls.Tests                 CallHost admission and handler start, identity and phone numbers, Audio.PlayAsync, playback progress, DTMF
HPD.Audio.Codecs.Tests.Allocation
HPD.Audio.Codecs.Opus.Tests
HPD.Audio.Resampling.Tests            AudioResampler response, streaming, and the adapters
HPD.Audio.Pump.Tests.Allocation
HPD.Audio.Rtp.Tests.Pipeline          AudioPipeline, the RTP audio pumps, RtpCall
HPD.Calls.Carriers.Tests              CarrierCall, CarrierCallEndpoint, stream tokens, marks
HPD.Calls.Carriers.Twilio.Tests       TwilioCarrier, Twilio Media Streams, dialing, the Twilio conformance fixtures
HPD.Audio.Bridging.Tests              AudioBridge, ChannelMixingAudioSink
HPD.Calls.Sip.Tests                   SipEndpoint, SipCall, trunks and presets, SIP media, the PBX interop suites
HPD.Calls.LiveKit.Tests               LiveKitRooms, LiveKitCall, LiveKitDialer, LiveKitOptions: selection, ending, reconnection, SIP
HPD.Audio.VoiceActivity.Tests         the endpointing timers and scenarios, the energy detector, VoiceActivityMonitor, the Silero wrapper and the shipped model
HPD.Audio.TurnDetection.Tests         the end-of-turn contract, the Smart Turn window and features and the shipped model
HPD.Media.Architecture.Tests          the package dependency graph, the publish workflow, the event id ranges, the SIP oracle's independence
HPD.Media.Diagnostics.Tests.Telemetry
HPD.Media.Dtls.BouncyCastle.Tests     includes the WebRtcCall end-to-end tests
HPD.Media.LiveKit.Tests               the LiveKit protobuf codec and generator, golden vectors, tokens, the signal client, the room connection, reconnection, the server API client
HPD.Media.LiveKit.Interop.Tests       against livekit/livekit-server:v1.14.1 in Docker (skipped without Docker); the SIP tests add livekit/sip:v1.29.0, redis:7, and Asterisk 22
HPD.Media.Rtp.Tests.Vectors
HPD.Media.Rtp.Audio.Tests.Vectors
HPD.Media.Rtp.Audio.Sdp.Tests.Vectors
HPD.Media.Rtp.Video.Tests.Vectors     the VP8 and H.264 payload formats: descriptor and NAL vectors, packetiser limits, fuzzing, allocation gates
HPD.Media.Rtp.Video.Sdp.Tests.Vectors the VP8 and H.264 format rules: profile matching, levels, encoder limits from fmtp
HPD.Video.Primitives.Tests            frame layouts and strides, the recycling frame pool, frame sinks, allocation gates
HPD.Video.Codecs.Tests                H.264 NAL, SPS and PPS vectors, encoder limits, the codec set, allocation gates
HPD.Video.Codecs.Vpx.Tests            the libvpx binding: adapters over fake providers, ABI and layout checks, and native tests with HPD_LIBVPX_PATH
HPD.Video.Codecs.OpenH264.Tests       the OpenH264 binding: adapters over fake providers, decode limits, and native tests with HPD_OPENH264_PATH
HPD.Video.RoundTrip.Tests             encode, packetise, depacketise and decode for VP8 and H.264: PSNR, bitrate, keyframes, loss, allocation (needs both paths)
HPD.Video.Pipeline.Tests              the video media map, frame assembly and reference rules, H.264 parameter sets, a loss simulator, fuzzing, allocation gates
HPD.Media.Rtp.Repair.Tests.Vectors
HPD.Media.Rtcp.Tests.Vectors
HPD.Media.Rtcp.Feedback.Tests.Vectors
HPD.Media.Rtcp.Twcc.Tests.Vectors
HPD.Media.Sctp.Tests                  SCTP chunks, the association state machine, a loss and reorder simulator, fuzzing, telemetry, the DTLS transport
HPD.Media.Sdp.Tests.Vectors
HPD.Media.Sdes.Tests.Vectors          a=crypto lines against RFC 4568
HPD.Media.Sip.Tests                   the SIP signaling core (HPD.Media.Sip)
HPD.Media.Srtp.Tests.Vectors
HPD.Media.Stun.Tests.Vectors          the STUN codec against RFC 5769
HPD.Media.Transport.Tests.Datagrams
HPD.Media.WebRTC.Tests.AotSmoke
HPD.Media.AotSmoke.App
HPD.RealtimeMedia.Hosting.Tests       AddCalls and AddSip on the generic host, configuration, health checks
HPD.RealtimeMedia.AspNetCore.Tests    AddWebRtc, AddTwilio, MapCalls (POST, PATCH, DELETE, carrier routes) and contracts/hpd-realtime-media-v3.json
HPD.RealtimeMedia.Sdk.Tests           contract reader, client drift, server-side conformance (27 fixtures)
HPD.RealtimeMedia.Examples.Tests      builds every example with no warnings and runs the SIP examples (HPD_EXAMPLES_TESTS=1)
HPD.Media.WebRTC.BrowserHarness       manual interop with a real browser
```

`Shared/` holds sources compiled into several test projects as links: `RelayingTurnServer.cs` (a
relaying TURN server), `LoopbackStunServer.cs` (a STUN server that answers with a mapped address it
chooses), `ManualTimeProvider.cs` (a clock whose timers fire only when advanced), and `Sip/`
(`ScriptedSipPeer`, `SipWireMessage`, and `StaticNonceDigestChallenger`, the independent SIP
oracle, which never references `HPD.Media.Sip`).

The committed signaling contract is `dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v3.json`
(version 3.0.0: `SendOffer`, `SendCandidates`, and `HangUp` on one path). The conformance
fixtures in `contracts/conformance/signaling.json` (27) run in the TypeScript client
(`npm test` in `typescript/hpd-realtime-media-client`) and in `HPD.RealtimeMedia.Sdk.Tests`. The
carrier fixtures in `contracts/conformance/carriers/twilio.json` (63) run in
`HPD.Calls.Carriers.Twilio.Tests`.
After an intended change to the signaling surface, rewrite it from the served document, then
regenerate the TypeScript client from it:

```bash
HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.AspNetCore.Tests -f net11.0
dotnet run --project dotnet/shared/src/HPD-RealtimeMedia/tools/HPD-RealtimeMedia.SDK.Generator -- --target typescript --input dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v3.json --output typescript/hpd-realtime-media-client
```

`HPD.RealtimeMedia.Examples.Tests` builds and runs the file-based apps in
`dotnet/shared/src/HPD-RealtimeMedia/examples` with the .NET SDK, one at a time, which takes a few
minutes; without `HPD_EXAMPLES_TESTS=1` its tests are skipped:

```bash
HPD_EXAMPLES_TESTS=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.Examples.Tests
```

Do not filter warning lines out of build, test, or publish output: the libraries build with 0
warnings, and an IL trim or AOT warning is a failure.

The AOT smoke app is intentionally separate from xUnit. Use it when validating
Native AOT publishability. The command hides only the linker's notice about the clang module cache
(`clang/ModuleCache` and "built with -gmodules"), which comes from the macOS SDK; every other
warning, IL trim and AOT warnings included, is printed, and a clean publish prints no `warning IL`
line:

```bash
dotnet publish './dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.AotSmoke.App/HPD.Media.AotSmoke.App.csproj' --framework net10.0 -c Release -r osx-arm64 /p:PublishAot=true --nologo -m:1 2>&1 | grep -v -e 'clang/ModuleCache' -e 'built with -gmodules'; exit ${pipestatus[1]}
```
