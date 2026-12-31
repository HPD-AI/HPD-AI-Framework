# HPD-Calls.WebRTC

WebRTC audio and video calls for HPD realtime media: `WebRtcCall`, its media pipelines on the transceivers of a
`WebRtcPeerConnection` (`PeerConnection` exposes it, with the DTLS result in `Handshake`), and
`WebRtcCallEndpoint`, the HTTP signaling front end that admits calls into a `CallHost`.

Descriptions offer RFC 4733 telephone events with Chrome's numbers (`telephone-event/48000` on
110 beside Opus, `telephone-event/8000` on 126 beside G.711, events `0-15`; turn off with
`TelephoneEvents = false`), and answers keep only the event types whose clock matches a chosen
codec, so `Dtmf.SendAsync` and `Dtmf.ReadAsync` work with browsers' `RTCDTMFSender` and NetEq.

WebRTC signaling carries no identity, so the application passes the caller to
`WebRtcCallEndpoint.HandleOfferAsync` (for example the authenticated user as `CallParty.UserId`); it
becomes the call's `From`, and `To` is null. A `restart_pc` offer keeps the old call's caller unless the request
names one. `WebRtcCall.AnswerAsync` and `OfferAsync` take `from` and `to` directly. Disposing the endpoint
cancels offers still being answered, ends the calls it admitted with `HostStopped`, and refuses later offers.

Calls, the endpoint, their audio pipelines, and candidate gathering log through
`WebRtcCallOptions.LoggerFactory` with `[LoggerMessage]` events: ids 5000-5149 in this package
(`HPD.Calls.WebRTC.WebRtcCallEndpoint` and `HPD.Calls.WebRTC.WebRtcCall`), 5150-5199 for candidate
gathering, 5200-5399 for the audio pipeline, 7200-7299 for the video pipelines, 5700-5799 for the call's peer connection and TURN over TCP and TLS, and 5800-5899 for the RTP transport. Nothing is logged per packet, and callers appear only at Debug.

## Video

Off unless `WebRtcCallOptions.Video` names a codec factory that reports a codec
(`RealtimeMediaDefaults.Video` in `HPD-RealtimeMedia` is VP8 through libvpx). The call then carries a camera
(`call.Video`) and a screen share (`call.Screen`) both ways. The first video section of a call is the camera and
the second the screen; more are inactive, as is a second audio section beyond the one reserved for shared audio.
A section keeps its role for life, and a stopped one gives it back. The camera shares the voice's `MediaStream`;
the screen has its own. An offer without audio (`OfferAudio = false`, or a browser that asks for none) makes a
video call, and audio can be added by renegotiation. Renegotiation works from the first exchange, before the call
connects. A video direction that is off has no packets, and a section that sends no frames sends none either.

## A browser without a network

A call whose peer stops answering is `Disconnected` after 8 s and fails with `IceFailed` after
`WebRtcCallOptions.ReconnectTimeout` (30 s by default and at most, RFC 7675). While the path is silent it sends no RTP,
whatever its state, also while an ICE restart runs; RTCP and consent checks go on. Playbacks of every audio pause as on a
held SIP call and go on where they were, audio written live is dropped and counted as suppressed, pictures start with a
keyframe on return, the circuit breaker's clocks start over, and the bandwidth estimate returns to its value from before
the silence on the same addresses (on others it starts as for a new call). A newer restart offer replaces a running one and
is answered at once. The state stays `Disconnected` until a path works.

## Receive requests

A call with video has one data channel, `hpd` (negotiated, stream id 100), which both sides open; the data channel
section comes with whichever offer first has video, and an audio call is unchanged. One message goes in both
directions, the receive request:

```json
{"type":"video-request","source":"camera","maxWidth":640,"maxHeight":360,"maxFrameRate":15,"paused":false}
```

It is the whole wish for its source (`camera` or `screen`): what it leaves out is not limited. Unknown types and members
are ignored, a message over 1 KB is ignored, a value out of bounds (sizes 16 to 8192, frame rates 0.1 to 120) counts as
not set, and more than 20 messages a second close the channel.

- The call sends what `CallVideo.ReceiveRequest` says and whether the video is read, first as the channel opens. A page
  with HPD's client then sends no more than is wanted, and nothing while nobody reads.
- What the page asks (`call.setVideoRequest` in the client) is applied to what this side sends: a smaller size, a lower
  frame rate, or nothing, with `SendPause = Requested`.

The call also says when a picture it sends is over (`CallVideo.EndPicture()`) and when the next one starts:

```json
{"type":"video-picture","source":"camera","number":1,"ended":true}
```

The numbers of a source rise, and a page acts only on one higher than the last, so that a late end cannot blank a new
picture. The newest of each source is sent again when a channel opens. A page's `call.Video.State.PeerRequest` is what
its last receive request said.

A page without the channel is asked nothing: it sends as it decides, and a pause or a lower frame rate still spare this
side the decoding. The page's own data channels get no answer: a call has no data API.

## Install

```bash
dotnet add package HPD-Calls.WebRTC
```

## Use When

Use this package to answer or place WebRTC calls with your own signaling.
