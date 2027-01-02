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
becomes the call's `From`, and `To` is null. A call waits `ReturnTimeout` (60 s) for a page that lost its connection.
The page comes back with `restart_pc` and the call's `resume_token`, and the same call goes on (`WebRtcCall.ReturnAsync`).
A `restart_pc` offer without a token gets a new call, which keeps the old call's caller unless the request
names one. `WebRtcCall.AnswerAsync` and `OfferAsync` take `from` and `to` directly. Disposing the endpoint
cancels offers still being answered, ends the calls it admitted with `HostStopped`, and refuses later offers.

Calls, the endpoint, their audio pipelines, and candidate gathering log through
`WebRtcCallOptions.LoggerFactory` with `[LoggerMessage]` events: ids 5000-5149 in this package
(`HPD.Calls.WebRTC.WebRtcCallEndpoint` and `HPD.Calls.WebRTC.WebRtcCall`), 5150-5199 for candidate
gathering, 5200-5399 for the audio pipeline, 7200-7299 for the video pipelines, 5700-5799 for the call's peer connection and TURN over TCP and TLS, and 5800-5899 for the RTP transport. Nothing is logged per packet, and callers appear only at Debug.

## Video

Off unless `WebRtcCallOptions.Video` names a codec factory that reports a codec
(`RealtimeMediaDefaults.Video` in `HPD-RealtimeMedia` is VP8 through libvpx). The call then carries a camera
(`call.Video`), a screen share (`call.Screen`) and its sound (`call.ScreenAudio`, `RtpVideoOptions.ScreenAudio`)
both ways. The camera shares the voice's `MediaStream`; the screen and its sound have their own. The screen's sound
asks for stereo Opus (`stereo=1`, `sprop-stereo=1` and `maxaveragebitrate`, 96 kbit/s by default) on its own section,
and the voice stays as it was. An offer without audio (`OfferAudio = false`, or a browser that asks for none) makes a
video call, and audio can be added by renegotiation. Renegotiation works from the first exchange, before the call
connects. A video direction that is off has no packets, and a section that sends no frames sends none either.

## Sections

An offer says what its sections are, by their `mid` (`WebRtcCallDescription.Sections`, `sections` in the signaling):
`voice`, `camera`, `screen` or `screenAudio`. The order of the sections says nothing.

- A name counts when its `mid` first appears and holds while the section lives. A later offer may repeat it or leave
  it out. A stopped section gives its name back.
- Refused as `invalid_request`, with nothing changed: another name for a living section, two living sections with
  one name, a name of the wrong kind of media, a name that is not one, and a `mid` the SDP does not have. An answer's
  names are checked the same way.
- What is not named is the voice if it is audio and no living section is the voice, and the camera if it is video
  and none is the camera. Anything else that is not named is answered inactive. So a page with a microphone and a
  camera names nothing, and one that shares a screen or its sound names them.
- A call that HPD offers names its sections.

A page asks for stereo of what it hears, and sends stereo when asked: put `stereo=1` in the Opus `a=fmtp` line of the
screen sound section of its own offer to hear both sides. The server's answer has it for what the page sends.

## A browser without a network

A call whose peer stops answering is `Disconnected` after 8 s. After `WebRtcCallOptions.ReconnectTimeout` (30 s by default
and at most, RFC 7675) its connection is over: nothing is sent to that address any more. The call waits on, until
`ReturnTimeout` after the last answer (60 s by default; null for not at all), and fails with `IceFailed` if nobody returns. `ReturnAsync` answers
an offer for a new connection and moves the call to it once it is connected; a fatal DTLS alert is waited out the same way.
Consent is checked about every 3 s, and every 0.5 s while an answer is missing, so that a few lost packets do not stop the
media. That is more often than the 4 s RFC 7675 section 5.1 allows. While the path is silent it sends no RTP,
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
