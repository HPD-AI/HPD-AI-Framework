# HPD-Media.Congestion

Congestion control for HPD realtime media, as pure computation over time-stamped events: the Google congestion controller, the bitrate allocator, and the RFC 8083 RTP circuit breaker.

## Install

```bash
dotnet add package HPD-Media.Congestion
```

## What it holds

- `CongestionController`: libwebrtc's delay-based send-side estimate (inter-arrival groups, trendline filter, adaptive-threshold overuse detector, AIMD rate control, link-capacity estimate, acknowledged-rate estimator), the draining of a queue that a drop of the path left standing, its loss model over the packets of the congestion feedback (which tells loss that the rate causes from loss that the path has anyway), the report rule of 2% and 10% loss for a peer that sends only RTCP reports, probe clusters, including a periodic one while the estimate is below what the senders can use (a cluster that arrived as fast as it was sent never lowers the estimate, unlike in libwebrtc), and the application-limited detector, a remote bitrate limit (REMB) and the feedback-loss rules. It accepts transport-cc and RFC 8888 feedback as per-packet observations.
- `BitrateAllocator`: divides the target among senders and their encodings (enforced minimums, priority bitrate, priority weights, elastic surplus, hysteresis; a sender's encodings get their target from the smallest up, the rest goes to the largest that is on, and a larger one is turned on only after the rate has covered 1.2 times its minimum (a screen: 1.35), or its target, for 2 s (one that was on when it was made inactive is on at once when its minimum fits within 2 s of its return); when the target does not cover the minimums, every sender of a higher priority, running or paused, comes before any of a lower one) and reports the limits the controller and prober need. A sender that is `Idle` leaves its share to the others, and its maximum still counts in those limits: what it does not send says nothing of the network.
- `RtcpCircuitBreaker`: the RTCP timeout, media timeout and congestion breakers of RFC 8083, with the RFC's formulas implemented exactly. Given what the congestion feedback says of the path (`OnTransportFeedback`), it confirms a congestion trip before it acts and ends a cut sooner. `OnSendingHeld` and `OnSendingReleased` stop its clocks while the sender stops on purpose; `CongestionController.OnSendingReleased` returns the estimate to what it was before feedback stopped.

## How it runs

The package has no timers and no threads. Every input is stamped with a `TimeProvider` timestamp, so the same inputs give the same outputs and tests run on a fake clock. Each public class holds one leaf lock and never calls out while holding it. Per-packet and per-report paths allocate nothing; the send history grows in steps (512 up to 32,768 entries, 10 s) and only then allocates.

All rates are bit/s over RTP header plus payload plus SRTP tag, excluding IP, UDP and TURN.

The package references only `HPD-Media.Diagnostics`. It reaches no RTP, RTCP, SDP, WebRTC, transport, audio or call package; the RTP transport reaches it.

## Use When

Use this package when you need to estimate the bandwidth of a sending path, divide it among media streams, or stop a flow that RFC 8083 says to stop.
