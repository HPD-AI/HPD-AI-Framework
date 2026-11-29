# HPD-Media.Sdp

AOT-safe SDP control-plane contracts for HPD realtime media infrastructure: `SdpParser` and
`SdpWriter` (RFC 8866), and `SdpAudioNegotiation` for RFC 3264 offer/answer of one audio m-line.

`SdpParser` is strict by default, which fits WebRTC. `new SdpParser(new SdpParserOptions { Tolerant = true })`
accepts what SIP equipment sends: indented lines, rtpmap/fmtp/rtcp-fb lines for payload types the
m-line does not list, duplicate fmtp lines, and media-level attributes at the session level.
A session-level direction attribute (`SdpSessionDescription.Direction`) applies to every media
section that states none of its own.

m-lines of kinds the model does not name (`m=image`, `m=text`, `m=message`, any RFC 8866 token) keep
their token in `SdpMediaSection.MediaToken`, with their transport and formats, so they round-trip
through the parser and writer unchanged. `SdpAudioNegotiation.CreateRejected` answers an m-line of any
kind with port 0 (RFC 3264 section 6), for example `m=image 0 udptl t38`.

`SdpAudioNegotiation.TryAnswer` answers with at least one real codec; telephone-event and comfort
noise follow the chosen codec's clock rate, and the telephone-event fmtp is the intersection of the
offered and local event sets. `SdpAudioOfferOptions.SingleCodec` answers with one codec and
`PreferRemoteOrder` follows the offer's preference. `SdpMediaAttributes` reads `a=ptime`,
`a=maxptime` (with session-level fallback), and `a=rtcp` (RFC 3605), and creates them for the writer.

## Install

```bash
dotnet add package HPD-Media.Sdp
```

## Use When

Use this package to parse, write, or negotiate SDP for WebRTC or SIP audio.
