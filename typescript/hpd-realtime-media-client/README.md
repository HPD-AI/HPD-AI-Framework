# @hpd/realtime-media-client

Browser client for HPD realtime media calls: voice, camera and screen. It talks to a
`WebRtcCallEndpoint` (mapped in ASP.NET Core with `AddWebRtc` and `MapCalls`) and handles
everything after the first offer: the call id, trickled candidates, renegotiation, ICE restart with
the same call, reconnection, capture, playback, statistics, DTMF, and typed errors.

```ts
import { RealtimeCall, RealtimeMediaError } from '@hpd/realtime-media-client';

try {
  const call = await RealtimeCall.connect({
    endpoint: '/offer',
    camera: true,                  // false by default
    receiveVideo: true,            // false by default
    videoElement,                  // plays the server's voice and camera or avatar
    screenElement,                 // plays the server's screen
    on: {
      error: error => console.warn(error.reason),
      local: ({ kind, stream }) => { if (kind === 'video') selfView.srcObject = stream; },
      playback: state => { playButton.hidden = state !== 'blocked'; },
    },
  });
  playButton.onclick = () => call.startPlayback();
  cameraButton.onclick = () => call.setCamera(!call.localCamera);
  shareButton.onclick = () => call.localScreen ? call.stopScreenShare() : call.shareScreen();
  // later: await call.close();
} catch (error) {
  if (error instanceof RealtimeMediaError && error.reason === 'busy') {
    // The server is at its call limit.
  }
}
```

The server accepts video only when it enables it. Without `camera`, `receiveVideo` or a screen share
the client offers audio only.

## Options

| Option | Default | |
|---|---|---|
| `microphone` | `true` | `true`, `getUserMedia` constraints, a `MediaStream`, or `false` |
| `camera` | `false` | the same |
| `receiveAudio` | `true` | `false`: no audio section unless there is a microphone, and elements play muted |
| `receiveVideo` | `false` | receive the server's camera or avatar, and its screen |
| `videoElement` | | plays the voice and the camera; no audio element is made, and a `playback` element is not used |
| `screenElement` | | plays the server's screen |
| `playback` | `true` | a hidden audio element, or your own; `false`: the client plays nothing, in no element |
| `on` | | handlers subscribed before `connect` does anything |

`connect` rejects at once when nothing would be offered. `iceServers`, `headers`, `fetch`, `gatheringTimeoutMs`, `reconnect`, `closeOnPageHide`,
`createPeerConnection`, `getUserMedia` and `getDisplayMedia` are there as well.

## Turning things on and off

`setCamera(value)` and `setMicrophone(value)` take what the option takes. `shareScreen()` must be
called from a click; `stopScreenShare()` ends it, as does the browser's own "Stop sharing".

- Capture starts in the call that asks for it. Negotiations run one after another, and each promise
  resolves when the server has the newest state.
- Off stops the track, so the camera light goes out. A stream you passed in is detached, never stopped.
- `true` opens what was used last, on the same device.
- If turning something on fails, its track is stopped and the promise rejects.
- `localCamera` and `localScreen` are for a self view; `local` events (`{ kind, stream | null }`, kind
  `audio`, `video` or `screen`) report every change, also a camera that was unplugged.

`setReceiveVideo(true)` and `setReceiveAudio(false)` change during the call what `receiveVideo` and
`receiveAudio` set at `connect`. Sections are added or change direction and are offered; ICE is not
restarted and the voice goes on.

## Asking for less

```ts
call.setVideoRequest('camera', { maxWidth: 640, maxHeight: 360 });
call.setVideoRequest('screen', { paused: true });
call.setVideoRequest('screen', {});   // everything again
```

A request is the whole wish for one of the server's pictures (`maxWidth`, `maxHeight`, `maxFrameRate`,
`paused`): the newest one wins, it is kept before there is a picture, and it is sent again when the
call starts over. Nothing is measured from the page's elements.

The server asks in the same way, and the client follows with `setParameters`: it sends a smaller
picture or fewer frames, or nothing while the server's application does not read the picture. This
goes over the data channel `hpd` (negotiated, id 100), which the client opens on calls with video.
A size is the most that is sent: a browser that has made its picture smaller by itself, for its link or
its processor, scales down from there and can send fewer pixels for a while.

## The server's media

`track` events are `{ kind, stream | null }`: `audio`, `video` or `screen`. They fire when media of
that kind first arrives, and with `null` when the server stops sending on it. A server that only
stops writing changes nothing: the last picture stays. `remoteAudio`, `remoteVideo` and
`remoteScreen` hold the same streams. The voice and the camera are in step because the server sends
them as one stream; the screen is its own.

A browser may refuse to play without a click. `playback` then says `blocked`; call
`call.startPlayback()` from a click, and it says `playing`.

## Refusals and restarts

When the server rejects video, the call goes on as audio: the camera or screen is stopped,
`videoRefused` is true, `error` raises `media_not_supported`, and `setCamera(true)` and
`shareScreen()` reject with it. `audioRefused` is the same for audio, and `setMicrophone(true)` offers
a new section. When the answer rejects everything, `connect` rejects with `media_not_supported`; a
server that can take nothing in an offer refuses it with its own reason, such as `no_common_codec`
for a video-only page at a server without video.

A dropped connection restarts ICE on the same call. If the server has lost the call, the client
starts over under the same id with the same sections and live tracks. A camera or microphone it
opened that ended meanwhile is opened again; a screen is not, since sharing needs a click.

## Statistics, DTMF, closing

`stats()` returns `{ roundTripTime, audio, video, screen }`. `audio` has `receivedPackets`,
`lostPackets`, `droppedPackets`, `sentPackets`, `jitter` and `codec`. `video` and `screen` each have
`inbound` (frames, dropped frames, keyframes, freezes, size, frame rate, bitrate, codec) and
`outbound`, with the captured `source` and an `encodings` list of one. Times are in seconds, counters
never go back during a call, and `bitrate` is measured between two `stats()` calls.

`sendDtmf(tones, durationMs = 100, gapMs = 70)` plays digits through the browser's `RTCDTMFSender` as
RFC 4733 telephone events, which the server reads with `call.Dtmf.ReadAsync`; it throws a
`RealtimeMediaError` with reason `dtmf_unavailable` when the call is closed, sends no audio, or
negotiated no telephone-event. `close()` first sends the hang-up (`DELETE` with the call id,
`keepalive` so it outlives the page), so the server ends the call at once; the hang-up is best effort
and never makes `close()` reject.

## Where browsers differ

The client decides by what a browser reports, not by its name.

- To scale down to the size the server asks for, it needs the size of the captured picture. It reads it from the
  `media-source` report of `getStats()`; a browser without that report is asked for the track's settings.
- Firefox: the build on the CI's Linux runner offers no H.264. Safari offers H.264 before VP8. A server
  with VP8, HPD's default, works with both; one with H.264 alone gets no video from a Firefox without it.
- Turning an encoding off (`active: false`), which a pause uses, stopped the picture in Chrome, Firefox 161
  and Safari 27.2, measured between two connections in one page.
- The CI has one call with Firefox and one with Safari. Nothing else is verified in them.

## What does not work

The server receives one size of each picture: the client sends no simulcast. Data channels of your own on
the same connection get no answer.

## A page with its own `RTCPeerConnection`

The server tells sections apart by kind and order: the first video section is the camera, the second
the screen. Such a page must add the camera section before the screen section, and turn a camera off
by changing the transceiver's `direction`, not by calling `stop()`. Lip sync, and turning video off
and on, are verified in Chromium only. Without the data channel `hpd` such a page is asked nothing and
sends as it decides; the server still drops what it does not want.

## Breaking changes from 0.2.2

- `track` gives `{ kind, stream }` instead of a `MediaStream`, fires when media arrives rather than
  when the offer is answered, and also reports the end.
- `stats()` returns `{ roundTripTime, audio, video, screen }`; `packetsLost`, `jitter`,
  `packetsReceived`, `packetsSent` and `codec` are now in `audio` (`lostPackets`, `jitter`,
  `receivedPackets`, `sentPackets`, `codec`).
- `remoteAudio` is a stream of the voice's track alone, not the server's stream.
- A `microphone` stream sends its first audio track only, and a stream without one is refused.
- `ontrack` is no longer used: sections are offered with `addTransceiver` and read by the reference
  kept, so a custom `createPeerConnection` must provide transceivers.
- On a call with video the client opens the data channel `hpd`, so a custom `createPeerConnection`
  must provide `createDataChannel`, and `RTCRtpSender.getParameters` and `setParameters`.
- A camera or screen is sent only while the server's application reads it (contract 3.2.0).

## Contract

The signaling operations (`sendOffer`, `sendCandidates`, `hangUp`) and models are generated from the
`3.2.0` contract; `RealtimeCall` is the hand-written runtime.

- Generator: `0.2.2`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:ff38d2a9013170623767e3d53273e6bc1a22f1b868b3b17abcac218232c52092`
- IR SHA-256: `sha256:13bd154016f366a677017ef20706caa37e30efb31de1935f1a1d4084d21a9ba8`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`, `media_timeout`, `remote_busy`, `no_answer`, `declined`, `not_found`, `unreachable`, `authentication_failed`, `not_acceptable`, `connection_lost`, `media_not_supported`, `media_congested`

## Tests

`npm test` builds, runs the tests against a scripted peer connection, and runs the signaling fixtures.
The page-to-page test in real Chromium is separate and needs Playwright with its Chromium, which this
package does not depend on:

```bash
npm run build && node test/chromium.mjs
```
