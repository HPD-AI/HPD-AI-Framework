# HPD-Audio.Calls

The call model shared by every HPD realtime media call kind: `AudioCall`, `AudioCallState`,
`AudioCallFailure`, `AudioCallEnd`, and `AudioCallHost`, which runs one handler per call whatever
signaling admitted it. Every call also carries DTMF (`ReadDtmfAsync`, `SendDtmfAsync` when
`CanSendDtmf`, with `DtmfDigit`, `DtmfEvent`, and `DtmfDigits`) and can drop outbound audio written
but not yet sent (`ClearOutboundAudioAsync`). `Direction` (`AudioCallDirection`) says which side placed
the call. `InboundAudio` and `OutboundAudio` exist before the call connects and stay the same for the
whole call; outbound frames are dropped until the call kind opens its outbound path (on connect, or
for early media it starts on purpose).

In-band DTMF works on decoded audio: `DtmfToneGenerator` renders digits as ITU-T Q.23 dual tones
(phase-continuous, raised-cosine ramps, levels from the G.711 overload point), and `DtmfToneDetector`
finds them in mono PCM and reports each digit once, when its tone ends, with its duration. With
`AudioCallOptions.DetectInBandDtmf`, a call kind that decodes audio runs the detector on its inbound
audio and delivers `DtmfSource.InBand` digits; `DtmfDeduplicator` drops an in-band digit when the
same digit also arrives out-of-band (RFC 4733 or the carrier's events) within 200 ms.

## Install

```bash
dotnet add package HPD-Audio.Calls
```

## Use When

Use this package to write call handlers and hosts that work with any call kind.
