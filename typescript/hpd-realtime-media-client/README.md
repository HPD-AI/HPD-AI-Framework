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
    // The server takes one call at a time.
  }
}
```

The signaling operations (`sendOffer`, `sendCandidates`) and models are generated from the
`1.0.0` contract; `RealtimeAudioCall` is the hand-written runtime.

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:03aae9f59c3597578566768896173ada4a4ec0859c3f654deabaabaa918284d7`
- IR SHA-256: `sha256:74cd82b06f4d97888872e7c818a44018bb0edf6474b915046c954b0012464994`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`
