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

## Install

```bash
dotnet add package HPD-Calls.WebRTC
```

## Use When

Use this package to answer or place WebRTC calls with your own signaling.
