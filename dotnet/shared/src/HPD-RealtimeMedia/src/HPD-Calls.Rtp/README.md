# HPD-Calls.Rtp

The RTP call base of HPD realtime media. `RtpCall` is the base of every call whose audio runs on an `AudioPipeline`
(`HPD-Audio.Rtp`) over an `RtpTransport` (`HPD-Media.RtpTransport`): SIP, WebRTC and LiveKit calls derive from it.

`SetTransport` gives the call the transport its media runs on, with or without audio, and `CaptureTimeline` is the
one timeline every pipeline of the call maps received `CaptureTime` onto.

`RtpAudioChannel` runs one audio of the call: its sending and receiving pipelines, the conversion at the edge, and
its counters. `RtpCall.CreateAudioChannel` makes one for each audio, and `Voice` is the channel of `Call.Audio`, whose
pipeline also carries the phone keys. `GetPipeline` returns the sending pipeline of an audio. The audio's endpoints outlive
its pipelines: `SetPipeline` attaches a running pipeline to them, and a replacement pipeline re-attaches to the same ones. A
pipeline that decodes or encodes at another rate or channel count than the endpoints (a codec switch from 16 kHz to 8 kHz, or
stereo Opus on a mono call) is converted at the call's edge: resampled, and mixed between mono and stereo (stereo is averaged
to mono, mono is copied to both channels), so the endpoint format never changes during a call. `DetachPipeline` leaves the
endpoints with no pipeline. Directions, opening, pause and end are on the channel's `Route` (`CallAudioRoute`).

`RtpAudioCodec` is the codec set of a call: its payload mapping, SDP form, and factory, with `Pcmu`, `Pcma`, `L16` and `Opus` and
`RtpAudioCodec.Combine` for the factory a pipeline takes. `RtpCallOptions` holds the call's media options: send scheduling
(`Scheduling`), jitter buffer, packet time, idle fill, DTMF, and the resampler quality.

## Video

`RtpVideoOptions` is how a call carries video: the codec factory, how the camera (`Send`) and the screen
(`ScreenSend`) are sent, playout, how many decoded frames wait for a reader, and the most both are encoded at
together. `RtpVideoChannel` joins one `CallVideo` to the `VideoPipeline` of each direction: receiving starts with
the first negotiation that allows it, sending with the first frame written while the call can send, and a pipeline
that fails ends its direction only. `RtpVideoBudget` shares `MaxBitrate` between the screen and the camera, two to
one.

`RtpVideoOptions.ScreenAudio` (`ScreenAudioOptions`; on by default, null turns it off) is the sound of a shared
screen, `Call.ScreenAudio`: where it is received (`InboundAudioSink`), how many frames wait for a reader, and how it is
encoded. It is one more `RtpAudioChannel`. `HoldOutbound` keeps what is written to a channel before its sending
pipeline exists, up to a length of time, for a call kind that publishes a track with the first write. `Receive`, `ScreenReceive` and `UnreadTimeout` say what is wanted of
the peer's video and when an unread one is paused; a call kind that can ask its peer for less passes `RtpVideoChannel`
an `askPeer` callback, which is given each new `VideoReceiveWanted`. Audio is sent ahead of the screen and the screen ahead of the camera. The package brings no codec: the call
kind or the application supplies the factory.

`RtpCall` handles the transport's alerts (`TransportAlertHandler`): a media timeout fails the call with
`CallFailure.MediaTimeout`; the circuit breaker's stop (`RtpTransportAlert.CircuitBreaker`) fails it with `CallFailure.MediaCongested`;
a key expiry is left to the call kind that negotiates keys, which overrides `OnTransportAlert`. The alert reaches the call
when the call passes `TransportAlertHandler` as the `Alert` of a transport it creates, as a SIP call does; a `WebRtcCall`
gets the same failure from its peer connection's `CircuitBreakerStopped` event, and a LiveKit room rejoins.
`CallDtmf.SendAsync` goes to the voice's `AudioPipeline.SendDtmfAsync`, received RFC 4733 digits are published once each, and
`CallOptions.Audio.DetectInBandDtmf` adds an in-band detector on the inbound voice. `CallAudio.Statistics` counts the audio
packets of that audio's pipelines. What the transport refuses (failed authentication, unexpected sources, unknown SSRCs) is
`Call.Statistics.RefusedPackets`, beside the transport's target bitrate and, once congestion feedback has arrived, its
available bitrate.

## Install

```bash
dotnet add package HPD-Calls.Rtp
```

## Use When

Use this package to build a call kind on RTP audio.
