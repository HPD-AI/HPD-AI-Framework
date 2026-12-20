# HPD-Calls

The call model shared by every HPD realtime media call kind: `Call`, `CallState`,
`CallFailure`, `CallEnd`, and `CallHost`, which runs one handler per call whatever
signaling admitted it. Every call says who it is between and how it arrived: `From` and `To`
(`CallParty`: an E.164 number, a URI, a display name, or an application user id) and `Route`
(`webrtc`, a carrier name, `sip:<trunk>`, or `sip`). `Direction` (`CallDirection`) says which
side placed the call. `Media` (`CallMediaKinds`) says what the call carries: every route of this
version carries `Audio`, and a dial request for a kind the route does not carry is refused with
`CallFailure.MediaNotSupported`. `Audio` (`CallAudio`) holds the call's audio and `Dtmf` (`CallDtmf`)
its DTMF (`Dtmf.ReadAsync`, `Dtmf.SendAsync` when `Dtmf.CanSend`, with `DtmfDigit`, `DtmfEvent`, and
`DtmfDigits`). A call can drop outbound audio written but not yet played (`Audio.ClearAsync`,
which returns where the cut fell), and `Audio.Statistics` (`AudioStatistics`) counts the packets it
received, dropped, and lost, and reports the call's transport's `AvailableBitrate` (null until congestion
feedback has arrived, and on routes that negotiate none) and `TargetBitrate` (null without an RTP transport;
a LiveKit call reports its room's one peer connection).

`Audio.Inbound` and `Audio.Outbound` exist before the call is admitted and stay the same for the whole
call; outbound frames are dropped until the call kind opens its outbound path (on connect, or for
early media it starts on purpose). A direction the call does not carry (`Audio.CanReceive`,
`Audio.CanSend`) has a completed endpoint. `Audio.ReadAsync` reads the caller's audio until the call
ends, and `Audio.PlayAsync` plays an `IAudioSource` or PCM samples in real time: resampled and mixed to the
call's format, written as 20 ms frames 100 ms ahead of real time (a jitter margin for carriers and networks),
with at most 200 ms queued so barge-in takes effect at once,
and returns how far it got (`AudioPlaybackResult`). `Audio.Playback` (`AudioPlayback`) says what the
listener has heard: `Played` and `Queued` on a timeline that starts when the outbound path opens,
`Mark` to learn when a point in the audio has played (`AudioPlaybackMark`), and `ReadEventsAsync`
for audio starting, marks reached, clears, and the queue draining. Its `Accuracy` is
`CarrierConfirmed` on carriers that echo marks and `Sent` on RTP; outbound sinks report it through
`IAudioPlaybackTracker`.

`CallHost` starts each handler once its call connects (`CallHandlerStart.Connected`, the
default) or as soon as it is admitted (`Admitted`), reports every closed call through `CallEnded`,
and admits calls without holding a lock across their creation. Handlers are `CallHandler`
delegates or `ICallHandler` types; a handler factory gives each call its own scope.
`ICallDialer` and `CallDialRequest` place calls the same way on every route that can dial.
`PhoneNumber` parses, compares, and formats telephone numbers (RFC 3966, E.164).

The host logs through `Microsoft.Extensions.Logging` (`CallHostOptions.LoggerFactory`, category
`HPD.Calls.CallHost`, with a `CallId`/`Route`/`Direction` scope around each handler),
records metrics on the `HPD.RealtimeMedia` meter (`CallMetrics`: `hpd.calls.active`,
`hpd.calls.admitted`, `hpd.calls.refused`, `hpd.calls.ended`, `hpd.call.setup.duration`,
`hpd.call.duration`, `hpd.call.audio.packets.lost`), and starts a `call.setup` span on the
`HPD.RealtimeMedia` activity source (`CallDiagnostics`) for each call.

In-band DTMF works on decoded audio: `DtmfToneGenerator` renders digits as ITU-T Q.23 dual tones
(phase-continuous, raised-cosine ramps, levels from the G.711 overload point), and `DtmfToneDetector`
finds them in mono PCM and reports each digit once, when its tone ends, with its duration. With
`CallOptions.Audio.DetectInBandDtmf`, a call kind that decodes audio runs the detector on its inbound
audio and delivers `DtmfSource.InBand` digits; `DtmfDeduplicator` drops an in-band digit when the
same digit also arrives out-of-band (RFC 4733 or the carrier's events) within 200 ms.

## Install

```bash
dotnet add package HPD-Calls
```

## Use When

Use this package to write call handlers and hosts that work with any call kind.
