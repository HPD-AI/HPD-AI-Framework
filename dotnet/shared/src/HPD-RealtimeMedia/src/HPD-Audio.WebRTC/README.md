# HPD-Audio.WebRTC

WebRTC audio calls for HPD realtime media: `WebRtcAudioCall`, `DtlsSrtpKeying`, and
`WebRtcAudioCallEndpoint`, the HTTP signaling front end that admits calls into an `AudioCallHost`.

Descriptions offer RFC 4733 telephone events with Chrome's numbers (`telephone-event/48000` on
110 beside Opus, `telephone-event/8000` on 126 beside G.711, events `0-15`; turn off with
`TelephoneEvents = false`), and answers keep only the event types whose clock matches a chosen
codec, so `SendDtmfAsync` and `ReadDtmfAsync` work with browsers' `RTCDTMFSender` and NetEq.

## Install

```bash
dotnet add package HPD-Audio.WebRTC
```

## Use When

Use this package to answer or place WebRTC audio calls with your own signaling.
