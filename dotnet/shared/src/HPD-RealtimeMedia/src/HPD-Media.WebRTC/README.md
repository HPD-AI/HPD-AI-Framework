# HPD-Media.WebRTC

WebRTC for HPD realtime media: the bundled peer connection, signaling, and ICE with STUN and TURN.

`WebRtcPeerConnection` carries any number of audio and video transceivers over one ICE path, one DTLS association, and one
`RtpTransport` (`HPD-Media.RtpTransport`; BUNDLE, rtcp-mux, Unified Plan). Each transceiver has an `RtpSender` and an
`RtpReceiver` of that transport (`WebRtcTransceiver.Sender`, `Receiver`; `PeerConnection.Transport` is the transport), and the
transport owns what the media needs: SSRCs and sequence numbers, the RFC 6464 audio level and MID extensions, SRTP per SSRC with
a replay window of 1024 packets, the NACK resend from a plaintext store protected again at resend, the NACKs it asks
for, RTX, transport-wide congestion control feedback and the bandwidth estimate it feeds (`WebRtcTransportOptions.Congestion`
and `FeedbackMechanism`; `AvailableOutgoingBitrate`), one RTCP compound per transport, the demultiplexer (RFC 9143 section 9.2: the `sdes:mid` extension, the SSRC table, a payload type only one
receiver takes, unknown SSRCs held for a second and replayed or dropped) and the pacer. The connection reads its ICE path and
gives the transport the SRTP and SRTCP datagrams (`RtpTransport.ProcessDatagram`); keys arrive when DTLS completes.

Codecs are capabilities (`WebRtcPeerConnectionOptions.Codecs`, `RtpCodecCapabilities`, audio and video; a section lists the
codecs of its direction, `CanEncode` and `CanDecode`; payload types are numbered by the connection from 96-127 then 35-63, and
once agreed or used by the peer keep their meaning) and header extensions are registered once for the connection (`HeaderExtensions`, one identifier space, kept
across renegotiations). `WebRtcTransceiver.SetCodecPreferences` orders or narrows a transceiver's codecs. Descriptions follow
RFC 9429: a stopped transceiver's m-section is rejected by the next exchange and then recycled, an offered section is matched to
a transceiver the application added (`WebRtcTransceiver.SetStreams` sets its `a=msid`), video codecs are offered with RTX
(`a=ssrc-group:FID`), and a section with no codec in common is answered with port 0 (`WebRtcRejectionReason.NoCommonCodec`), as
is every video section of a connection without video codecs. Remote descriptions are checked (RFC 9429 sections 5.10 and 5.11, RFC 9143 sections 9.1.1 and 12) before they
apply. An offer carries `a=extmap-allow-mixed`; an answer carries it only when the offer did.

Offers and answers (`CreateOfferAsync`, `SetRemoteAnswerAsync`, `SetRemoteOfferAsync`, `CreateAnswerAsync`) run one at a time with
numbered offers, coalesced `NegotiationNeeded`, glare handling, trickle ICE, and ICE restart that keeps media on the old pair until
the new one is selected. A peer that loses its network can be waited for, with options that are all off unless set:
`ReconnectTimeout` (at most 30 s, RFC 7675) is how long a connected path may go without consent, apart from the 16 s that
connecting and restarting have; `HoldMediaWhilePathSilent` sends no RTP while the path in use is silent, also while a restart
runs, and `MediaHeldChanged` tells the owner of the media; `ReplaceRunningRestart` lets a newer restart replace one still
running. The DTLS handshake and SRTP are injected (`WebRtcPeerConnectionOptions.Dtls`, `Srtp`). Events 5710-5799
log under `HPD.Media.WebRTC.WebRtcPeerConnection`.

Connectivity checks start as soon as there are candidate pairs and never wait for gathering; gathering is not stopped by
connecting, so a server-reflexive or relay candidate found later (also after ICE connected) is trickled as a
`LocalCandidate` event, paired while checks run, and used by later restarts. `SetIceServers` replaces the STUN and TURN
servers (fresh short-lived TURN credentials): the next ICE restart gathers from them, and relays of the old servers are
released once it selects a pair. Remote candidate lines this side cannot pair (a transport other than UDP and TCP,
ICE-TCP `tcp active` and `tcp so` candidates, `tcp passive` ones with ICE-TCP off) or that do not parse are ignored
(RFC 8839 section 5.1; `WebRtcMediaDescription.IgnoredCandidateCount`, event 5737), in descriptions and when trickled. `CanonicalName` is the CNAME of the description's `a=ssrc` lines, and the transport writes it into the RTCP SDES of every
sender.

`FullIceDatagramPathFactory` hands out host candidates at once and queries every STUN and TURN server at once,
each within what is left of `IceDatagramPathOptions.GatheringTimeout` (5 s by default), so gathering ends by that
time however many servers there are. It then completes with every candidate found so far; a server that did not
answer costs its share of the time, not the call. With relay-only gathering and no TURN server answering, no
candidate is gathered. `IceDatagramPathOptions.LoggerFactory` reports gathering under
`HPD.Media.WebRTC.FullIceDatagramPathFactory` (event ids 5150-5199): one warning naming the servers that did not
answer, and warnings for servers that do not resolve, refuse a TURN allocation, or lack TURN credentials.

ICE server URLs follow RFC 7064 and RFC 7065 (`IceServerUri`): `stun:host[:port]`, `turn:host[:port]` with
`?transport=udp` or `?transport=tcp`, and `turns:host[:port]`, IPv6 addresses in brackets, default ports 3478 and
5349; any other form is refused at options validation with the reason. `TurnRelayAllocation` reaches its server over
UDP, TCP, or TLS (SNI and platform certificate validation, or `TurnTlsOptions.RemoteCertificateValidation`); the relayed
transport is UDP. Gathering keeps one relay per transport and ranks them UDP over TCP over TLS. A relay whose TCP or
TLS connection is lost, or that expires, is removed (`IceCandidateEventKind.LocalCandidateRemoved`, events 5700-5709).
`IceGatheringPolicy.RelayOnly` gathers and pairs only relay candidates. Facing an ICE-lite peer
(`IIceDatagramPathFactory.SetRemoteIceLiteAsync`, `WebRtcParsedSessionDescription.IceLite`), a full agent is
controlling and makes pairs valid from its own checks.

ICE-TCP (RFC 6544, active side; `WebRtcPeerConnectionOptions.IceTcp`, `IceDatagramPathOptions.TcpPolicy`, off by
default) offers a `tcp active` host candidate (port 9) and pairs remote `tcp passive` candidates with it: a check opens
the pair's TCP connection, STUN, DTLS and media travel over it with RFC 4571 framing (`IceTcpFraming`), and a closed
connection fails the pair (consent is lost on a selected one). UDP pairs rank above TCP pairs, and TCP pairs above
relays; relay-only excludes it. Outbound packets a stalled connection cannot take are dropped, not queued: the send queue
holds 256 KiB of RTP and RTCP packets, with 32 KiB of headroom kept for control traffic
(`WebRtcPeerConnection.IceTcpDroppedPackets`); `SelectedPairTransport` says how the selected pair travels. Events
5738-5749 and the metric `hpd.webrtc.ice_tcp.pairs` (by outcome) report it.

## Install

```bash
dotnet add package HPD-Media.WebRTC
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
