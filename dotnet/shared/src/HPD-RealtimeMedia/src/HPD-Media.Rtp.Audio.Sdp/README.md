# HPD-Media.Rtp.Audio.Sdp

SDP-to-RTP audio payload-map adapters for HPD realtime media infrastructure.

`AudioSdpFormatRules.Default` holds the SDP rules of the audio formats (Opus, PCMU, PCMA, G722, L16, telephone-event,
comfort noise and RED, with the RFC 3551 static payload types) that `SdpMediaNegotiator` applies when it answers an
offer.

## Install

```bash
dotnet add package HPD-Media.Rtp.Audio.Sdp
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
