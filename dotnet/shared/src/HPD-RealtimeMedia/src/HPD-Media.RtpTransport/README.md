# HPD-Media.RtpTransport

The media-neutral RTP transport for HPD realtime media infrastructure.

One `RtpTransport` serves one media path: a BUNDLE group, or one SIP media section. It owns what both WebRTC and SIP need
and nothing that belongs to one codec or one signaling protocol:

- **Senders and receivers.** `RtpSender` writes the RTP header around each payload and owns the SSRC and the per-SSRC
  sequence numbers; `RtpReceiver` queues the packets routed to it as leases. The model follows W3C WebRTC (`getParameters`,
  `setParameters`, encodings) and refuses what this release does not carry: video, simulcast, scalability modes. A sender says
  whether it sends the audio level (`SendsAudioLevel`) and which codec it was applied with (`NegotiatedCodec`).
- **Header extensions** (RFC 8285): one identifier space for the bundle, the one-byte form by default, the two-byte form
  only with `extmap-allow-mixed`. A registry (`RtpHeaderExtensionKind`) resolves each URI to a kind and holds the identifier
  and direction of each: the audio level (RFC 6464), the media identifier (RFC 9143 section 15), the transport-wide sequence
  number (draft-01, or `transport-wide-cc-02` when it is the only one), the absolute send time, and the RTP stream identifiers
  (RFC 8852). An unknown URI is held and never written or read.
- **The pacer.** Audio is released at once, ahead of everything else. Retransmissions, video, and padding go through a
  leaky bucket, in that order, each queue bounded by bytes.
- **Retransmission.** A generic NACK (RFC 4585) is answered from a store of plaintext packets, sized by time and count,
  which are written and protected again on the way out, at most once per 100 ms each.
- **Demultiplexing** (RFC 9143 section 9.2): the media identifier, the SSRC table, the payload type, and a bounded hold for
  packets nothing names yet.
- **RTCP** (RFC 3550 sections 6.2 and 6.3): randomized, reconsidered intervals; one compound for every sender and receiver
  of the transport with one CNAME; reduced-size RTCP; BYE for every SSRC when the transport ends. A sender's report takes
  its RTP timestamp from the clock its owner gives it (`RtpSender.SetClock`, `IRtpSenderClock`), which the transport asks
  outside every lock of the sender. A receiver's `Statistics.PacketsLost` counts the losses of the sources it received, and
  keeps counting what it had when its sources go (BYE, removal, disposal).
- **SRTP keying and latching.** DTLS-SRTP keys from a peer connection, SDES keys from signaling, or none; rekeying with a
  grace period; symmetric-RTP latching and a media timeout for SIP.

The transport references no SDP, WebRTC, audio, or DTLS project. Negotiated parameters arrive as typed values
(`RtpTransportParameters`), and keys as `RtpKeying`.

## Install

```bash
dotnet add package HPD-Media.RtpTransport
```

## Use When

Use this package to send and receive RTP over a datagram path with SRTP, RTCP, and retransmission handled for you.
