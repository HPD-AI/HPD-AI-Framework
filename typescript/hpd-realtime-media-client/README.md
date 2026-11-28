# @hpd/realtime-media-client

Browser client for HPD realtime media audio calls. It talks to a `WebRtcAudioCallEndpoint`
(mapped in ASP.NET Core with `MapWebRtcAudioCalls`) and handles everything after the first
offer: the call id, trickled candidates, ICE restart with the same call, reconnection,
microphone and playback, stats, and typed errors.

```ts
import { RealtimeAudioCall, RealtimeMediaError } from '@hpd/realtime-media-client';

try {
  const call = await RealtimeAudioCall.connect({ endpoint: '/offer' });
  call.on('state', state => console.log(state)); // new, connecting, connected, disconnected, failed, closed
  const stats = await call.stats();              // roundTripTime, packetsLost, jitter, ...
  await call.close();                            // tells the server (DELETE), then closes
} catch (error) {
  if (error instanceof RealtimeMediaError && error.reason === 'busy') {
    // The server is at its call limit.
  }
}
```

`close()` first sends the hang-up (`DELETE` with the call id, `keepalive` so it outlives the
page), so the server ends the call at once; the hang-up is best effort and never makes
`close()` reject. The signaling operations (`sendOffer`, `sendCandidates`, `hangUp`) and models
are generated from the `2.1.0` contract; `RealtimeAudioCall` is the
hand-written runtime.

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:fdbb1a81700c78c86fe55c2cb81918d8ec140eb37234218ac9e41ac0cb53f82b`
- IR SHA-256: `sha256:4460a5f3a762a142e74899ad2c1a43201cf09e8387c477f475c8a6b80e37db03`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`
