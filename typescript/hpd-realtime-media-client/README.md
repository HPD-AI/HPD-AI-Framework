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
  await call.close();
} catch (error) {
  if (error instanceof RealtimeMediaError && error.reason === 'busy') {
    // The server is at its call limit.
  }
}
```

The signaling operations (`sendOffer`, `sendCandidates`) and models are generated from the
`2.0.0` contract; `RealtimeAudioCall` is the hand-written runtime.

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:488bcbc37ddf3bd7d31d1548ee72e8e0aa8ab0964424bd6b9be02be698a94ac5`
- IR SHA-256: `sha256:9e8b1ba704a20f32170080ea476e96ef98ae1458a9a168e48b818322dafafb7d`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`
