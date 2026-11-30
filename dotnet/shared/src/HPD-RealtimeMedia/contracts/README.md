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
