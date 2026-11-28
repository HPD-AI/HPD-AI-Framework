# HPD-Audio.Rtp

RTP audio sessions for HPD realtime media: `RtpAudioSession` runs audio over any datagram path,
with pluggable keying (`IRtpKeying`), RTCP reports, and the inbound and outbound audio pumps.
Call kinds build on it; `RtpAudioCall` is their shared base.

## Install

```bash
dotnet add package HPD-Audio.Rtp
```

## Use When

Use this package to run RTP audio yourself, or to build a call kind on RTP.
