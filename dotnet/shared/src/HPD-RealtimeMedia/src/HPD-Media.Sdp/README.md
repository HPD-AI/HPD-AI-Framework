# HPD-Media.Sdp

AOT-safe SDP control-plane contracts for HPD realtime media infrastructure: `SdpParser` and
`SdpWriter` (RFC 8866), and `SdpMediaNegotiator` for RFC 3264 offer/answer of one RTP m-line of any media kind.

`SdpParser` is strict by default, which fits WebRTC. `new SdpParser(new SdpParserOptions { Tolerant = true })`
accepts what SIP equipment sends: indented lines, rtpmap/fmtp/rtcp-fb lines for payload types the
m-line does not list, duplicate fmtp lines, and media-level attributes at the session level.
A session-level direction attribute (`SdpSessionDescription.Direction`) applies to every media
section that states none of its own.

m-lines of kinds the model does not name (`m=image`, `m=text`, `m=message`, any RFC 8866 token) keep
their token in `SdpMediaSection.MediaToken`, with their transport and formats, so they round-trip
through the parser and writer unchanged. `SdpMediaNegotiator.CreateRejected` answers an m-line of any
kind with port 0 (RFC 3264 section 6), for example `m=image 0 udptl t38`.

`SdpMediaNegotiator.CreateOffer` writes the section a `SdpMediaOfferOptions` describes: its kind, its
`SdpMediaFormat` list in preference order (payload type, rtpmap, fmtp and RTCP feedback), header
extensions, and, when set, `a=rid` and `a=simulcast` lines (RFC 8851, RFC 8853).

`SdpMediaNegotiator.TryAnswer(remote, local, protocol, policy, rules, out answer)` answers an offered section
(RFC 9429 section 5.3.1): formats in the local order, or the offer's with `SdpAnswerPolicy.PreferRemoteOrder`;
at least one offered primary format; auxiliary formats (RTX through `apt`, telephone-event, comfort noise) only
when offered and paired with an answered primary; RTCP feedback and header extensions only when both sides have
them, with the offer's extension IDs (RFC 8285 section 7, IDs 4096-4351 renumbered); the direction as the
offer's reversed and intersected with the local one; and `a=extmap-allow-mixed` only when offered (RFC 8285
section 6). `TryValidateRemote` and `TryValidateAnswer` report the errors of applying a description (RFC 9429
sections 5.10 and 5.11).

The per-format rules (`ISdpFormatRules`) come from an `SdpFormatRules` registry keyed by encoding name, which
the caller supplies because this package references no codec or RTP package: `HPD-Media.Rtp.Audio.Sdp`
provides `AudioSdpFormatRules.Default`, and `RtxSdpFormatRules` here handles RFC 4588 RTX.
`SdpMediaAttributes` reads `a=ptime`, `a=maxptime` (with session-level fallback), and `a=rtcp` (RFC 3605),
and creates them for the writer.

## Install

```bash
dotnet add package HPD-Media.Sdp
```

## Use When

Use this package to parse, write, or negotiate SDP for WebRTC or SIP media.
