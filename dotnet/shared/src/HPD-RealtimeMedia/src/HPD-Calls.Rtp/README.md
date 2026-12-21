# HPD-Calls.Rtp

The RTP call base of HPD realtime media. `RtpCall` is the base of every call whose audio runs on an `AudioPipeline`
(`HPD-Audio.Rtp`) over an `RtpTransport` (`HPD-Media.RtpTransport`): SIP, WebRTC and LiveKit calls derive from it.

A call's audio endpoints outlive its pipelines: `SetPipeline` attaches a running pipeline (and the transport it runs on) to the
endpoints, and a replacement pipeline re-attaches to the same ones. A pipeline that decodes or encodes at another rate or channel
count than the endpoints (a codec switch from 16 kHz to 8 kHz, or stereo Opus on a mono call) is converted at the call's edge:
resampled, and mixed between mono and stereo (stereo is averaged to mono, mono is copied to both channels), so the endpoint format
never changes during a call. `DetachPipeline` leaves the endpoints with no pipeline.

`RtpAudioCodec` is the codec set of a call: its payload mapping, SDP form, and factory, with `Pcmu`, `Pcma`, `L16` and `Opus` and
`RtpAudioCodec.Combine` for the factory a pipeline takes. `RtpCallOptions` holds the call's media options: send scheduling
(`Scheduling`), jitter buffer, packet time, idle fill, DTMF, and the resampler quality.

`RtpCall` handles the transport's alerts (`TransportAlertHandler`): a media timeout fails the call with
`CallFailure.MediaTimeout`; the circuit breaker's stop (`RtpTransportAlert.CircuitBreaker`) fails it with `CallFailure.MediaCongested`;
a key expiry is left to the call kind that negotiates keys, which overrides `OnTransportAlert`. The alert reaches the call
when the call passes `TransportAlertHandler` as the `Alert` of a transport it creates, as a SIP call does; a `WebRtcCall`
gets the same failure from its peer connection's `CircuitBreakerStopped` event, and a LiveKit room rejoins.
`CallDtmf.SendAsync` goes to `AudioPipeline.SendDtmfAsync`, received RFC 4733 digits are published once each, and
`CallOptions.Audio.DetectInBandDtmf` adds an in-band detector on the inbound audio. Audio statistics add the transport's drops
(failed authentication, unexpected sources, unknown SSRCs) to the pipeline's, and report the transport's target bitrate and,
once congestion feedback has arrived, its available bitrate.

## Install

```bash
dotnet add package HPD-Calls.Rtp
```

## Use When

Use this package to build a call kind on RTP audio.
