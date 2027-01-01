# HPD-Calls

The call model shared by every HPD realtime media call kind: `Call`, `CallState`,
`CallFailure`, `CallEnd`, and `CallHost`, which runs one handler per call whatever
signaling admitted it. Every call says who it is between and how it arrived: `From` and `To`
(`CallParty`: an E.164 number, a URI, a display name, or an application user id) and `Route`
(`webrtc`, a carrier name, `sip:<trunk>`, or `sip`). `Direction` (`CallDirection`) says which
side placed the call. `Media` (`CallMediaKinds`) says what the call carries: every call dialed by
a route of this version carries `Audio` only, and a dial request for a kind the route does not carry is refused with
`CallFailure.MediaNotSupported`. `Audio` (`CallAudio`) holds the call's audio and `Dtmf` (`CallDtmf`)
its DTMF (`Dtmf.ReadAsync`, `Dtmf.SendAsync` when `Dtmf.CanSend`, with `DtmfDigit`, `DtmfEvent`, and
`DtmfDigits`). A call can drop outbound audio written but not yet played (`Audio.ClearAsync`,
which returns where the cut fell). `Audio.Statistics` (`AudioStatistics`) counts the audio packets it
received, dropped, and lost. `Statistics` (`CallStatistics`) is what the call measures for all its media:
`RoundTripTime`, the transport's `AvailableBitrate` (null until congestion feedback has arrived, and on
routes that negotiate none) and `TargetBitrate` (null without an RTP transport; a LiveKit call reports its
room's one peer connection), and `RefusedPackets`, which the transport refused before it knew their media.

`Audio.Inbound` and `Audio.Outbound` exist before the call is admitted, stay the same for the whole
call and are completed only when it ends; outbound frames are dropped until the call kind opens its outbound
path (on connect, or for early media it starts on purpose). `Audio.State` (`CallAudioState`) says which
directions carry audio now, and `Audio.ReadStatesAsync` follows it: a direction can go off and come back.
While the call does not receive, a reader waits; while it does not send, writes are dropped, `PlayAsync`
refuses to start, and a playback already running goes on unheard. `Audio.ReadAsync` reads the caller's audio
until the call ends, and `Audio.PlayAsync` plays an `IAudioSource` or PCM samples in real time: resampled and mixed to the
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

## Video

`Video` (the camera) and `Screen` (a shared screen) are each a `CallVideo`, never null. `IsSupported` says
whether the call's route and configuration carry it: a WebRTC call given `WebRtcCallOptions.Video` and a
LiveKit call given `LiveKitCallOptions.Video` do; SIP calls do not yet. `State` (`CallVideoState`:
`CanReceive`, `CanSend`, `ReceivePause`, `SendPause`, `PeerRequest`) and `ReadStatesAsync` follow what can go through, and why
a picture stands still (`VideoPause`: the first that holds of `Off`, `Requested`, `NotRead`, `NotWatched` and
`Bandwidth`).

A video that nobody reads is paused (`NotRead`): until the first read, and once no read has been pending or
made for `RtpVideoOptions.UnreadTimeout` (60 seconds; null never pauses). `ReceiveRequest`
(`VideoReceiveRequest`) says what the application wants: `Paused`, the largest width and height, and the highest
frame rate. It can be set at any time, and starts from `RtpVideoOptions.Receive` or `ScreenReceive`. A video that
this side pauses is not decoded, no keyframe is asked for, and no frame from before the pause is read afterwards;
the next one is marked `Discontinuity`. A WebRTC call sends the wish to the page: one with HPD's client sends no
larger and no faster than asked, and nothing while the video is paused or unread. A page without it sends as it
decides. A LiveKit call tells the server. Frames above the frame rate that still arrive are dropped after decoding.

`ReadAsync` and `Inbound` give the decoded frames to one reader, which disposes each frame. `Outbound` takes
frames to send at any time before the call ends: while the call cannot send it keeps only the newest and sends
it, as a keyframe, once it can. `RequestKeyFrame` asks the sender for a keyframe, and `Statistics`
(`VideoStatistics`) reports both directions.

`State.PeerRequest` (a `VideoReceiveRequest`) is what the other side asks of the picture it is sent: for a browser what
its page's receive request says, for a LiveKit room the largest size the server asks for. `Full` where nothing is asked.
A call follows it by itself; a pause also shows as `SendPause = Requested`.

`EndPicture()` says that there is no picture for now: what waits to be sent is dropped, and nothing is repeated. The
next frame written starts a picture, with a keyframe. A browser page with HPD's client is told, and shows none until
then; in a LiveKit room the track is muted. A page without the data channel keeps the last picture. It does nothing on
a call without video, one that has ended, and twice in a row. While a playback sends a picture the playback goes first:
the picture ends when the playback does, unless the application has written a frame meanwhile. A paused playback holds
nothing back.

## The sound of a shared screen

`ScreenAudio` is a second `CallAudio`, never null, apart from `Audio`: what a shared screen plays (stereo music, as a
rule) never reaches `Audio`, its sink or its phone-key detector. `IsSupported` says whether the call's route and
configuration carry it: a LiveKit call given `LiveKitCallOptions.Video` with `ScreenAudio` does (the default); SIP and
WebRTC calls do not. An unsupported audio has an ended `Inbound`, an `Outbound` that refuses writes, and a
`ReadStatesAsync` that ends. It has its own format, playback position and `ClearAsync`.

`call.PlayScreenAsync(audio, video)` plays a sound to `ScreenAudio` and its picture to `Screen`, in step, as
`PlayAsync(audio, video)` does for the voice.

How the two audios are encoded is `CallAudioOptions.Encoding` and `ScreenAudioOptions.Encoding`
(`AudioEncodingOptions`): `Content` (`Speech` or `Music`) and `Bitrate` (32 and 96 kbit/s when unset). Music uses the
codec's mode for music and is never sent discontinuously.

## A voice with its picture

`call.PlayAsync(audio, video)` plays a voice to `Audio` and its picture, such as an avatar's, to `Video`, in step.
A frame's `CaptureTime` counts from the first audio sample of that call to `PlayAsync`, so every utterance starts
at zero; the frame leaves when that sample does, stamped with the time it leaves. "Leaves" is as
`Audio.Playback.Accuracy` says: on RTP (`Sent`) it is when the packet goes to the network. A path that only counts
audio as played once handed over, or confirms it late, gives an estimate, and the lips are off by what it queues
or lags.

A call that cannot send video plays the audio and disposes the frames in step; one that sends video but no audio
plays the picture by the machine's clock and reports nothing played. A late frame is skipped when a newer one that
is due already waits. The audio never waits for the video. Clear, cancellation and the call's end stop both, and a
pause holds both. While it runs, writes to `Video.Outbound` are taken and dropped. Every frame read is disposed;
neither source is. Play one at a time. A renderer faster than real time writes to a `BoundedVideoFramePipe` with
`WriteAsync`.

## What a bridge uses

`CallBridgeLeg.TryClaim(call)` takes a call for one bridge; a second one gets null until the first is disposed. Through it
the bridge sets its own wish to receive beside the application's `ReceiveRequest` (the smaller counts), says that it asks
a source for less, so that nothing is published again for it, sees whether a playback is sending on an audio or a video,
and writes pictures that only such a playback drops. `PairClock` holds a picture until the sound of its moment has left:
at most 500 ms, and not at all while no sound is sent or it has paused for more than 100 ms.

## Install

```bash
dotnet add package HPD-Calls
```

## Use When

Use this package to write call handlers and hosts that work with any call kind.
