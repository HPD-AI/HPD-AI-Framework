# HPD-Audio.Rtp

RTP audio sessions for HPD realtime media: `RtpAudioSession` runs audio over any datagram path,
with pluggable keying (`IRtpKeying`), RTCP reports, and the inbound and outbound audio pumps.
Call kinds build on it; `RtpAudioCall` is their shared base.

`RtpAudioSessionOptions.JitterBuffer` buffers inbound packets and plays them out on a 10 ms loop,
recovering lost packets from forward error correction or concealing them; it is off by default.
`RtpAudioSessionOptions.Pacing` (`RtpPacingOptions`) sends outbound frames written ahead of real
time one frame duration apart, with backpressure, talkspurt markers, and an `IClearableAudioSink`
that drops the queue; it is off by default on a session and on by default for calls
(`RtpAudioCallOptions.Pacing`).

## Install

```bash
dotnet add package HPD-Audio.Rtp
```

## Use When

Use this package to run RTP audio yourself, or to build a call kind on RTP.
