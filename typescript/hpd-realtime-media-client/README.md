# @hpd/realtime-media-client

Browser client for HPD realtime media audio calls. It talks to a `WebRtcAudioCallEndpoint`
(mapped in ASP.NET Core with `MapWebRtcAudioCalls`) and handles everything after the first
offer: the call id, trickled candidates, ICE restart with the same call, reconnection,
microphone and playback, stats, DTMF, and typed errors.

```ts
import { RealtimeAudioCall, RealtimeMediaError } from '@hpd/realtime-media-client';

try {
  const call = await RealtimeAudioCall.connect({ endpoint: '/offer' });
  call.on('state', state => console.log(state)); // new, connecting, connected, disconnected, failed, closed
  const stats = await call.stats();              // roundTripTime, packetsLost, jitter, ...
  await call.sendDtmf('1234#');                  // RFC 4733 digits through RTCDTMFSender
  await call.close();                            // tells the server (DELETE), then closes
} catch (error) {
  if (error instanceof RealtimeMediaError && error.reason === 'busy') {
    // The server is at its call limit.
  }
}
```

`close()` first sends the hang-up (`DELETE` with the call id, `keepalive` so it outlives the
page), so the server ends the call at once; the hang-up is best effort and never makes
`close()` reject. `sendDtmf(tones, durationMs = 100, gapMs = 70)` plays digits through the
browser's `RTCDTMFSender` as RFC 4733 telephone events, which the server reads with
`ReadDtmfAsync`; it throws a `RealtimeMediaError` with reason `dtmf_unavailable` when the call
is closed, only receives, or negotiated no telephone-event. The signaling operations
(`sendOffer`, `sendCandidates`, `hangUp`) and models
are generated from the `2.2.0` contract; `RealtimeAudioCall` is the
hand-written runtime.

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:70c1211c8df6d05bbb6287185724e3ac2966846ca36f172c12c4dafdd5f50297`
- IR SHA-256: `sha256:a1cc161f84cffe7565623f4e47965523434fb23f8c85f65f58ede919bdb175c3`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`, `media_timeout`
