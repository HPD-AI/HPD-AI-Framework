# @hpd/realtime-media-client

Browser client for HPD realtime media calls: voice, camera, and a screen with its sound. It talks to a
`WebRtcCallEndpoint` (mapped in ASP.NET Core with `AddWebRtc` and `MapCalls`) and handles
everything after the first offer: the call id, trickled candidates, renegotiation, ICE restart with
the same call, recovery of lost devices and lost networks, capture, playback, statistics, DTMF, and
typed errors.

```ts
import { RealtimeCall, RealtimeMediaError } from '@hpd/realtime-media-client';

try {
  const call = await RealtimeCall.connect({
    endpoint: '/offer',
    camera: true,                  // false by default
    receiveVideo: true,            // false by default
    videoElement,                  // plays the server's voice and camera or avatar
    screenElement,                 // shows the server's screen, muted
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
| `receiveAudio` | `true` | the voice; `false`: no section for it unless there is a microphone, and elements play it muted |
| `receiveVideo` | `false` | receive the server's camera or avatar, and its screen with its sound |
| `videoElement` | | plays the voice and the camera; no audio element is made, and a `playback` element is not used |
| `screenElement` | | shows the server's screen; it stays muted |
| `playback` | `true` | a hidden audio element, or your own, for the voice; `false`: the client plays nothing, in no element |
| `pauseWhenHidden` | `true` | ask for no pictures while the page is hidden |
| `reconnect` | | `{ limitMs: 120000, delayMs: 500, disconnectedGraceMs: 2000 }`, or `false` |
| `on` | | handlers subscribed before `connect` does anything |

`connect` rejects at once when nothing would be offered. `iceServers`, `headers`, `fetch`, `gatheringTimeoutMs`, `closeOnPageHide`,
`createPeerConnection`, `getUserMedia`, `getDisplayMedia`, `enumerateDevices`, `queryPermission` and
`deviceChanges` (what raises `devicechange`) are there as well.

## Turning things on and off

`setCamera(value)` and `setMicrophone(value)` take what the option takes. `shareScreen()` must be
called from a click; `stopScreenShare()` ends it, as does the browser's own "Stop sharing".
[The screen's sound](#the-screens-sound) says what is shared with the picture.

- Capture starts in the call that asks for it. Negotiations run one after another, and each promise
  resolves when the server has the newest state.
- Off stops the track, so the camera light goes out. A stream you passed in is detached, never stopped.
- `true` opens what was used last, on the device the page had.
- If turning something on fails, its track is stopped and the promise rejects.
- `localCamera` and `localScreen` are for a self view; `local` events (`{ kind, stream | null, interrupted }`,
  kind `audio`, `video`, `screen` or `screenAudio`) report every change, also a camera that was unplugged.
- A `RealtimeMediaError` from a device or screen that could not be opened keeps the browser's own name for
  the reason in `browserError`, such as `NotReadableError`.

`setReceiveVideo(true)` and `setReceiveAudio(false)` change during the call what `receiveVideo` and
`receiveAudio` set at `connect`. Sections are added or change direction and are offered; ICE is not
restarted and the voice goes on.

## The screen's sound

```ts
await call.shareScreen();                  // the picture, and the sound if the browser gives one
await call.shareScreen({ audio: false });  // the picture alone
await call.shareScreen(stream);            // a stream of your own: its picture, and its sound if it has one
```

The sound is sent in a section of its own, in stereo, at most 128 kbit/s, and never mixed with the voice: a page needs
no microphone for it. The client asks `getDisplayMedia` for two channels without noise suppression or gain control.
Where the browser supports `restrictOwnAudio`, the capture leaves out what this page itself plays and echo cancellation
is off; elsewhere echo cancellation is on. A stream of your own is sent as it is and never stopped.

A browser may give no sound: none for a screen or a window on some systems, none at all in some browsers, or the user
chose not to share it. The share is then the picture alone, with no error. A server that does not take the sound
(it has none enabled) has the capture of it stopped and `local` say `screenAudio` is off; the picture goes on, and
`videoRefused` stays false.

The picture and its sound are one share: the end of either track, the browser's "Stop sharing" and
`stopScreenShare()` end both. `setCamera` and `setMicrophone` do not touch it.

The server's screen sound arrives where the client receives video. It plays in a hidden audio element of its own,
never in `screenElement`, so that the picture can start where a browser blocks sound; a blocked sound raises
`playback` with `blocked`, and `startPlayback()` starts it. With `playback: false` nothing is played and
`remoteScreenAudio` is there for the page to play.

## A lost or interrupted device

A camera or microphone the client opened that ends, or that leaves the list of devices, is opened again:
first the device used last, then any other. A page that named one device with `deviceId: { exact }` gets
that one or nothing.

- Back within 3 s, only the track is replaced: nothing is offered. After that the direction is given up
  until a device is back.
- When nothing can be opened, `error` says so once, and the client tries again when the devices change and
  when the page becomes visible. It does not poll.
- Nothing is opened on a hidden page: browsers allow it only for a page in view.
- A permission that was taken away is not asked for again: `error` raises `media_denied`, and the device is
  opened when the permission is granted. Where the browser cannot say what the permission is, or gave it for
  once only, opening the device again may show its question.
- `setCamera`, `setMicrophone` and `close` overtake a recovery.
- The client does not go back to the first device when that is plugged in again while another works;
  `setMicrophone(true)` or `setCamera(true)` does.
- A stream you passed in is reported and never replaced. A screen share needs a click and is never
  opened again.

A phone call or a switch on the device can mute a camera or microphone without ending it, and shared
video can be muted too. `local` then has `interrupted: true`, and `false` when it is back. A device still
interrupted when the page becomes visible is opened once more.

## A page in the background

The voice goes on both ways, and so do the screen's sound, the camera and the screen share, as far as the system lets
them. Only pictures are paused.
After the page has been hidden for 5 s the client asks the server for no pictures, and as soon as it is
visible for what was wanted before. Your own `setVideoRequest` is kept beside it, and the smaller wish wins.
This applies only to pictures the client plays in `videoElement` or `screenElement`, not to one in
picture-in-picture. `pauseWhenHidden: false` turns it off.

When the page becomes visible, every element that should play is told to play again; a browser that
refuses raises `playback` with `blocked`.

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

`track` events are `{ kind, stream | null }`: `audio`, `video`, `screen` or `screenAudio`. They fire when media of
that kind first arrives, and with `null` when the server stops sending on it. A server that only
stops writing changes nothing: the last picture stays. `remoteAudio`, `remoteVideo` and
`remoteScreen` and `remoteScreenAudio` hold the same streams. The voice and the camera are in step because the server
sends them as one stream; the screen and its sound are another.

A server can also say that a picture is over (`call.Video.EndPicture()` in .NET), so that none is
shown rather than the last one standing still. `track` then gives `null` for `video` or `screen`, and
the stream again when the next picture starts. It is said on the data channel `hpd`, in numbered
`video-picture` messages; if the channel closes, the last picture is shown again.

A browser may refuse to play without a click. `playback` then says `blocked`; call
`call.startPlayback()` from a click, and it says `playing`.

## Refusals and restarts

When the server rejects video, the call goes on as audio: the camera or screen is stopped,
`videoRefused` is true, `error` raises `media_not_supported`, and `setCamera(true)` and
`shareScreen()` reject with it. A server that refuses only the screen's sound refuses no video. `audioRefused` is the same for audio, and `setMicrophone(true)` offers
a new section. When the answer rejects everything, `connect` rejects with `media_not_supported`; a
server that can take nothing in an offer refuses it with its own reason, such as `no_common_codec`
for a video-only page at a server without video.

A dropped connection restarts ICE on the same call, with tries after 0.5, 1, 2 and then every 5 s for two
minutes (`reconnect.limitMs`); then `state` is `failed`. Each wait is drawn at random from half to one and a half times that. Every signaling request for a call that exists
has 5 s and is then aborted, except one that starts over (below), which has up to 15 s. When the browser says it is online, or the page wakes or becomes visible with
a broken connection, also one that `failed`, the client waits 2 to 2.5 s for ICE and then tries at once. A server that answers a try with
a refusal ends the tries. `restart()` gives up a try under way and starts its own.

When the connection is over for good, the client comes back with a new one, with the same sections and live tracks. The
server waits 60 s for it (`ReturnTimeout`): **the same call goes on**, with its handler, and the page hears only `state`.
The client proves that the call is its own with a token the server gave it, which it keeps in memory: a page that is
reloaded gets a new call. After that time the server answers with a new call, and the client raises `restarted`: the
first call ended, and its handler runs anew. To find the earlier conversation, send a key of your own with every
request (`headers`) and let the application look it up. What the page set on a sender of `peerConnection` (a bitrate
limit, `degradationPreference`) goes on with the new connection. A camera or microphone the client opened that ended meanwhile is opened again; a screen and its sound are
not, since sharing needs a click: if either ended meanwhile, neither is sent.

## Statistics, DTMF, closing

`stats()` returns `{ roundTripTime, audio, video, screen, screenAudio, reconnects }`. `reconnects` says what happened when the
connection dropped: each try, how it ended, and what the browser said of its network. `audio` and `screenAudio` have `receivedPackets`,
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
- Firefox: a network that is gone for half a minute often costs the connection for good, where Chrome's recovers. Its
  data channel sends a heartbeat about every 30 s, and Firefox 161 fails the connection's encryption when one falls in
  the time an ICE restart has no path. The call goes on over a new connection all the same.
- Firefox 161 gathers no candidates in the second and later pages opened at `localhost`, so a call does not
  connect there. Open the page at `127.0.0.1` while developing.

## What does not work

The server receives one size of each picture: the client sends no simulcast. Data channels of your own on
the same connection get no answer.

## A page with its own `RTCPeerConnection`

Each offer says what its sections are, by their `mid`, beside `sdp`:
`"sections": { "0": "voice", "1": "camera", "2": "screen", "3": "screenAudio" }`. A name counts when its
`mid` first appears and holds while the section lives. An audio section that is not named is the voice if
no living section is, a video section the camera; any other unnamed section is answered inactive. So a
page with a microphone and a camera sends no names, and one that shares a screen or its sound must. The
order of the sections says nothing. The answer names its sections in the same way. Without the data
channel `hpd` such a page is asked nothing and sends as it decides; the server still drops what it does
not want.

## Breaking changes from 0.2.2

- `shareScreen` takes `{ audio }` and shares the screen's sound unless told not to. `MediaKind` has `screenAudio`, so
  a `track` or `local` handler that takes every kind but `audio` for a picture must say which it means.

- `track` gives `{ kind, stream }` instead of a `MediaStream`, fires when media arrives rather than
  when the offer is answered, and also reports the end.
- `stats()` returns `{ roundTripTime, audio, video, screen, screenAudio }`; `packetsLost`, `jitter`,
  `packetsReceived`, `packetsSent` and `codec` are now in `audio` (`lostPackets`, `jitter`,
  `receivedPackets`, `sentPackets`, `codec`).
- `remoteAudio` is a stream of the voice's track alone, not the server's stream.
- A `microphone` stream sends its first audio track only, and a stream without one is refused.
- `ontrack` is no longer used: sections are offered with `addTransceiver` and read by the reference
  kept, so a custom `createPeerConnection` must provide transceivers.
- `reconnect.attempts` is gone; `reconnect.limitMs` says for how long to try.
- A camera or microphone that ends is opened again by the client.
- `local` events have `interrupted`.
- On a call with video the client opens the data channel `hpd`, so a custom `createPeerConnection`
  must provide `createDataChannel`, and `RTCRtpSender.getParameters` and `setParameters`.
- A camera or screen is sent only while the server's application reads it (contract 3.2.0).
- Every offer names its sections (`sections`, contract 3.3.0), and the server no longer goes by their
  order. A page that offers a screen section of its own must name it.
- A call that comes back after an outage is the same call at the server, and `restarted` is raised only for a new one
  (contract 3.4.0). A new one has an id of its own.

## Contract

The signaling operations (`sendOffer`, `sendCandidates`, `hangUp`) and models are generated from the
`3.4.0` contract; `RealtimeCall` is the hand-written runtime.

- Generator: `0.3.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:bf1a3b873adc6c03aca738bacc01fe3d43a7333402a9bc24087da7f67e1582ab`
- IR SHA-256: `sha256:76a5cb00e1aec562a7ce9e397da62be95e1d53d9882536471532a4e09f20f39f`
- Reasons: `offer_rejected`, `answer_rejected`, `no_common_codec`, `ice_failed`, `dtls_failed`, `renegotiation_rejected`, `invalid_state`, `unknown_call`, `busy`, `invalid_request`, `media_timeout`, `remote_busy`, `no_answer`, `declined`, `not_found`, `unreachable`, `authentication_failed`, `not_acceptable`, `connection_lost`, `media_not_supported`, `media_congested`, `resume_denied`

## Tests

`npm test` builds, runs the tests against a scripted peer connection, and runs the signaling fixtures.
The page-to-page test in real Chromium is separate and needs Playwright with its Chromium, which this
package does not depend on:

```bash
npm run build && node test/chromium.mjs
```
