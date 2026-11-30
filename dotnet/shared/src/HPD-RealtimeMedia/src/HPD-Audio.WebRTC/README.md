# HPD-Audio.WebRTC

WebRTC audio calls for HPD realtime media: `WebRtcAudioCall`, an RTP audio session on one transceiver of a
`WebRtcPeerConnection` (`PeerConnection` exposes it, with the DTLS result in `Handshake`), and
`WebRtcAudioCallEndpoint`, the HTTP signaling front end that admits calls into an `AudioCallHost`.

Descriptions offer RFC 4733 telephone events with Chrome's numbers (`telephone-event/48000` on
110 beside Opus, `telephone-event/8000` on 126 beside G.711, events `0-15`; turn off with
`TelephoneEvents = false`), and answers keep only the event types whose clock matches a chosen
codec, so `SendDtmfAsync` and `ReadDtmfAsync` work with browsers' `RTCDTMFSender` and NetEq.

WebRTC signaling carries no identity, so the application passes the caller to
`WebRtcAudioCallEndpoint.HandleOfferAsync` (for example the authenticated user as `AudioCallParty.UserId`); it
becomes the call's `From`, and `To` is null. A `restart_pc` offer keeps the old call's caller unless the request
names one. `WebRtcAudioCall.AnswerAsync` and `OfferAsync` take `from` and `to` directly. Disposing the endpoint
cancels offers still being answered, ends the calls it admitted with `HostStopped`, and refuses later offers.

Calls, the endpoint, their media sessions, and candidate gathering log through
`WebRtcAudioCallOptions.LoggerFactory` with `[LoggerMessage]` events: ids 5000-5149 in this package
(`HPD.Audio.WebRTC.WebRtcAudioCallEndpoint` and `HPD.Audio.WebRTC.WebRtcAudioCall`), 5150-5199 for candidate
gathering, 5200-5399 for RTP sessions, and 5700-5799 for the call's peer connection and TURN over TCP and TLS. Nothing is logged per packet, and callers appear only at Debug.

## Install

```bash
dotnet add package HPD-Audio.WebRTC
```

## Use When

Use this package to answer or place WebRTC audio calls with your own signaling.
