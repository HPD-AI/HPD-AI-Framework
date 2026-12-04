# Contracts

- `hpd-realtime-media-v2.json` is the OpenAPI 3.1 contract of the WebRTC signaling routes that
  `MapAudioCalls` serves for each `AddWebRtc` route (published in the OpenAPI document with
  `OpenApi = true`). The HPD realtime media clients are generated from it.
- `conformance/signaling.json` holds the signaling fixtures every client runs; the server's tests
  check the same fixtures against its own types and endpoint.
- `conformance/carriers/` holds one fixture file per carrier, such as `twilio.json`: media-stream
  messages in and out, webhook and media-socket signatures, and webhook responses. Carrier fixtures
  are server side only. They describe what a carrier sends and expects, not an HPD API, so no client
  is generated from them or runs them; the carrier package's tests run every fixture.
- `livekit/` holds the LiveKit protocol `HPD-Media.LiveKit` speaks: the `.proto` files of
  livekit/protocol at commit `36e1b27375d9` (`livekit_rtc.proto`, `livekit_models.proto`,
  `livekit_room.proto`, `livekit_sip.proto`, `livekit_agent_dispatch.proto`, copied unchanged with
  their Apache 2.0 `LICENSE`), `messages.txt` (the root messages the generator in
  `tools/HPD-RealtimeMedia.ProtobufGenerator` emits code for, with their transitive closure), and
  `vectors/` (golden vectors written by `@livekit/protocol` 1.54.2 through `tools/livekit-vectors`,
  which the tests decode and encode back to the same bytes). Its own `README.md` says how to
  regenerate the code and the vectors.
