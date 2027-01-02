# HPD-Media.RtpTransport

The media-neutral RTP transport for HPD realtime media infrastructure.

One `RtpTransport` serves one media path: a BUNDLE group, or one SIP media section. It owns what both WebRTC and SIP need
and nothing that belongs to one codec or one signaling protocol:

- **Senders and receivers.** `RtpSender` writes the RTP header around each payload. Each of its encodings has its own SSRC and
  sequence numbers, which a packet gets when it leaves the pacer; `RtpReceiver` queues the packets routed to it as leases. The model follows W3C WebRTC (`getParameters`,
  `setParameters`, encodings) and refuses what this release does not carry: scalability modes. A sender says
  whether it sends the audio level (`SendsAudioLevel`) and which codec it was applied with (`NegotiatedCodec`).
- **Simulcast** (RFC 8853). A video sender takes one to three encodings, each with its own SSRC, RTX stream, history, reports,
  statistics and key frame requests; they share the sender's timestamp line and one turn in the pacer, where the first encoding
  leaves first, its new video also ahead of resends of the others. What the allocator turns off leaves the pacer and is not
  resent, and the resend budget's window starts anew. With several, each packet names its stream by `mid` and `rid` (RFC 8852) until a report block about its SSRC
  arrives. `SetSuspended` turns an encoding off for a reason, `MaxTotalBitrate` limits them together. Receiving simulcast is not
  negotiated.
- **Sending.** `RtpSender.Send(encoding, payload)` never waits. It returns `Queued`, which does not promise delivery, or `Suppressed` when
  the encoding cannot be sent: no send direction, an inactive or suspended encoding, the circuit breaker, or no keys yet. A suppressed payload takes no
  sequence number.
- **Holding the media.** `SetMediaHeld(true)`, for an owner that knows the peer is not there, suppresses every RTP packet,
  resends, probes and padding included; RTCP goes on. The circuit breaker's clocks stand still, and on release they start over
  without the reports from before, the estimate goes back to what it was before the silence, and video senders' observers are
  told (`SendingReleased`) so that a keyframe goes first. `KeepEstimateOnSameAddresses` keeps the estimate across a
  `ReplacePathAsync` between the same two addresses.
- **Video senders.** Set `IsKeyFrame` on every packet of a keyframe. `DiscardQueued` removes what the sender has waiting,
  resends included, without skipping numbers, and does nothing while a keyframe is queued; the next frame sent must then be a
  keyframe. A PLI is dropped while a keyframe is queued and for 500 ms or one round trip after a whole one left; a FIR with a new
  sequence number (per requester) that arrives in that time is served once, at its end. `MaxPayloadSize` leaves room for the extensions of the sender's kind and,
  with RTX, for the 2-byte original sequence number. `RetransmittedBitrate` is what an encoder takes from its allocation.
- **Header extensions** (RFC 8285): one identifier space for the bundle, the one-byte form by default, the two-byte form
  only with `extmap-allow-mixed`. A registry (`RtpHeaderExtensionKind`) resolves each URI to a kind and holds the identifier
  and direction of each: the audio level (RFC 6464), the media identifier (RFC 9143 section 15), the transport-wide sequence
  number (draft-01, or `transport-wide-cc-02` when it is the only one), the absolute send time, and the RTP stream identifiers
  (RFC 8852), the video orientation (3GPP TS 26.114) and the playout delay. An unknown URI is held and never written or read.
- **Congestion control** (`HPD-Media.Congestion`). With transport-wide feedback or RFC 8888 negotiated, the transport numbers
  every packet it sends, sends and reads feedback every 50 to 100 ms, and keeps a bandwidth estimate (`Bandwidth`,
  `BandwidthChanged`): a delay and loss based send-side controller with probing, a bitrate allocator that gives each sender
  (`RtpSenderInit.Allocation`) a share (one that is given nothing to send for 2 s leaves its share to the others until its
  next packet), and the RFC 8083 circuit breaker, which checks its congestion trips against that feedback and stops the transport's RTP
  (`RtpTransportAlert.CircuitBreaker`, `CircuitBreakerTrip`). `RtpTransportOptions.Congestion` sets the start, minimum, and
  maximum bitrate and when the breaker arms.
- **What this side can receive** (REMB, draft-alvestrand-rmcat-remb-03). Where a received codec negotiated `goog-remb` and
  the absolute send time is negotiated, packets without a transport-wide sequence number feed a receive-side estimate
  (`ReceiveSideEstimator`, `RembPolicy`): 50 Mbit/s is repeated until an overload lasts, then the estimate, and for 7 s
  nothing goes above the level reached. When the overload is judged to last, fifteen values go out every 100 ms, each half a
  percent under the one before, so that a LiveKit server commits the fall in about 1 s (a flat one takes about 5 s). When the
  media then stops (no packet of a named stream for 500 ms; probe padding is not one), twelve values go out by turns a little
  under the level and at it, so that the server stops judging the path congested: one that may pause video would otherwise
  start its estimate over, and send the largest size again, while the video is paused. The
  estimate itself is not altered. The REMB names the media streams heard lately, and all of them while none is, as when
  only probe padding arrives for a paused video. `Statistics.ReceiveBandwidthEstimate` and `IsReceiveBandwidthLimited`
  report the estimate. Nothing is sent beside RFC 8888.
- **The pacer.** Audio is released at once, ahead of everything else, and its bytes count against the budget.
  Retransmissions, video, and padding go through a leaky bucket at the estimate's rate, in that order, round-robin by SSRC,
  each queue bounded by bytes; `MaxQueueTime` bounds how long the queue may take to drain. A media packet dropped from a
  full queue leaves a gap in its stream's numbers, so the peer sees the loss; a replaced SSRC or a removed sender discards
  what it has queued. A video sender carries padding and probes only once it has sent media, so the first probes wait for its
  first frame; without RTX they go on the media SSRC, between frames. A transport with audio senders only sends none.
- **Retransmission and repair.** A generic NACK (RFC 4585) is answered from a store of the plaintext packets that were sent,
  sized by time (counted from sending) and count, written and protected again on the way out, at most once per round trip each and within a budget of the target rate
  times 500 ms; with RTX negotiated the resend is an RTX packet (RFC 4588). A receiver whose codec negotiated `nack` asks for
  what it misses (`RepairHorizon`, `StopRepairBefore`, `RoundTripTime`). `RequestKeyFrame` sends one PLI, at most every 200 ms or
  one round trip, and is not repeated; `RequestDecoderRefresh` sends a FIR that stands until `KeyFrameReceived`, for at most 10 s
  (`KeyFrameNeeded` says when repair gave up). Video senders keep 3 s for resending; video receivers buffer 2048 packets
  (`VideoReceiveCapacity`), audio receivers 256 (`AudioReceiveCapacity`).
- **Demultiplexing** (RFC 9143 section 9.2): the media identifier, the SSRC table, the payload type, and a bounded hold for
  packets nothing names yet.
- **RTCP** (RFC 3550 sections 6.2 and 6.3): randomized, reconsidered intervals; one compound for every sender and receiver
  of the transport with one CNAME, one rate account shared by reports and early feedback (RFC 4585 section 3.5.2), reduced-size
  early feedback (RFC 5506) with a fall back to compound packets, RFC 3611 RRTR and DLRR on receive-only legs; BYE for every
  SSRC when the transport ends. A sender's report takes
  its RTP timestamp from the clock its owner gives it (`RtpSender.SetClock`, `IRtpSenderClock`), which the transport asks
  outside every lock of the sender, with a timestamp of its `TimeProvider` (`RtpSender.TimeProvider`). Only the scheduler turns
  that instant into NTP time, from one anchor taken when the transport was made, so a corrected host clock does not move the
  reports. `RtpRtcpOptions.ReducedMinimum` lets every stream report within its first second. A receiver's `Statistics.PacketsLost` counts the losses of the sources it received, and
  keeps counting what it had when its sources go (BYE, removal, disposal).
- **Capture times.** `RtpCaptureTimeline`, one object per call, maps what the call receives onto time since it connected, by
  the sender's clock, from the sender reports of each stream (`RtpReceiver.TryGetRemoteSenderReport`); a reset of the sender's
  clock is taken when two reports agree on it.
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
