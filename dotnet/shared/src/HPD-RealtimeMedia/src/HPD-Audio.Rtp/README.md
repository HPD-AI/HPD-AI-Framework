# HPD-Audio.Rtp

RTP audio sessions for HPD realtime media: `RtpAudioSession` runs audio over any datagram path,
with pluggable keying (`IRtpKeying`), RTCP reports, and the inbound and outbound audio pumps.
Call kinds build on it; `RtpAudioCall` is their shared base. A call's audio endpoints outlive its
sessions: a replacement session re-attaches to the same endpoints, and one that decodes or encodes at
another rate or channel count (a codec switch from 16 kHz to 8 kHz, or stereo Opus on a mono call) is
converted at the call's edge: resampled, and mixed between mono and stereo (stereo is averaged to mono,
mono is copied to both channels, with `HPD-Audio.Primitives`' `ChannelMixingAudioSink`), so the endpoint
format never changes during a call.

`RtpAudioSessionOptions.JitterBuffer` buffers inbound packets and plays them out on a 10 ms loop,
recovering lost packets from forward error correction or concealing them; it is off by default.
`RtpAudioSessionOptions.Pacing` (`RtpPacingOptions`) sends outbound frames written ahead of real
time one frame duration apart, with backpressure, talkspurt markers, and an `IClearableAudioSink`
that drops the queue; it is off by default on a session and on by default for calls
(`RtpAudioCallOptions.Pacing`).

`RtpAudioMediaMap` is built from both SDP sections: inbound audio is decoded with the local
section's payload types plus the remote's numbers for the same codecs, outbound audio is sent with
the remote's. Inbound packets are unprotected once per remote SSRC and then classified: RFC 4733
telephone events go to `RtpAudioSessionOptions.TelephoneEventReceived`, RFC 3389 comfort noise
fills transmission gaps, a codec switch on one SSRC swaps decoders, and unknown payload types are
counted and dropped, all without interrupting the audio stream.

On a stream of a bundled transport (an `IRtpStreamPath`, such as a WebRTC peer connection's transceiver) the
session runs with `RtpKeying.ProtectedByPath`: it sends and receives plaintext while the path's owner applies SRTP,
and each audio packet carries its RFC 6464 level (`RtpAudioLevelMeter`, measured from the PCM before encoding) for
the path's `ssrc-audio-level` extension.

For SIP media the session also takes a separate RTCP path (`RtcpPath`, with a closing BYE),
symmetric RTP latching (`RtpLatchingOptions`), a media timeout (`RtpInactivityOptions`, reported
through `Alert`), new signaled remotes (`UpdateRemote`), and SDES rekeying (`UpdateKeyingAsync`).

Outbound audio is regrouped into packets of the negotiated packet time (`SendPacketTime`, else the
remote `a=ptime`, clamped to `a=maxptime`, the codec, and the datagram size), and `IdleFill` keeps
RTP flowing while the application is quiet (encoded silence, or RFC 3389 comfort noise when
negotiated). `RtpAudioSession.SendDtmfAsync` sends DTMF as RFC 4733 events on the audio stream
(start packet with the marker, growing durations, three end packets one packet time apart, long
events in 0xFFFF segments), or as in-band tones on G.711 and L16 when no telephone-event is
negotiated (`RtpDtmfOptions`); `RtpAudioCall.SendDtmfAsync` uses it, and
`AudioCallOptions.DetectInBandDtmf` adds an in-band detector on the inbound audio.

`RtpAudioSessionOptions.LoggerFactory` logs the session's start and stop, keying failures, path and remote
changes, renegotiated media, stream resynchronization after a sequence restart, and alerts under `HPD.Audio.Rtp.RtpAudioSession`, with event ids 5200-5399 and
never per packet.

## Install

```bash
dotnet add package HPD-Audio.Rtp
```

## Use When

Use this package to run RTP audio yourself, or to build a call kind on RTP.
