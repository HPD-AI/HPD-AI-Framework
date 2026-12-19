# @hpd/realtime-media-client

Browser client for HPD realtime media audio calls. It talks to a `WebRtcCallEndpoint`
(mapped in ASP.NET Core with `AddWebRtc` and `MapCalls`) and handles everything after
the first offer: the call id, trickled candidates, ICE restart with the same call,
reconnection, microphone and playback, stats, DTMF, and typed errors.

```ts
import { RealtimeCall, RealtimeMediaError } from '@hpd/realtime-media-client';

try {
  const call = await RealtimeCall.connect({ endpoint: '/offer' });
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
`call.Dtmf.ReadAsync`; it throws a `RealtimeMediaError` with reason `dtmf_unavailable` when the call
is closed, only receives, or negotiated no telephone-event. The signaling operations
(`sendOffer`, `sendCandidates`, `hangUp`) and models
are generated from the `3.0.0` contract; `RealtimeCall` is the
hand-written runtime.

- Generator: `0.2.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:7b2c31a6252d7c750a6f0b546fd7c3acbffa5dc23bff40223027e72b1a2e11df`
- IR SHA-256: `sha256:f68bec11875eb35bce41820d79baf932e289db4744f71a650d2886fe19d705db`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`, `media_timeout`, `remote_busy`, `no_answer`, `declined`, `not_found`, `unreachable`, `authentication_failed`, `not_acceptable`, `connection_lost`, `media_not_supported`
