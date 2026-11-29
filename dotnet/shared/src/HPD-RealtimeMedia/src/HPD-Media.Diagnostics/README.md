# HPD-Media.Diagnostics

Realtime struct-event telemetry samples for HPD realtime media infrastructure.

- `RealtimeMediaTelemetry.CreateEmitters` caches emitters for the media samples: RTP loss and
  reorder depth, RTCP jitter, SRTP rejects, codec timing, datagram queue depth, and audio pump cycles.
- `SipTelemetry.CreateEmitters` caches emitters for the SIP samples: transaction timeouts by timer,
  rejected or dropped messages, transport failures, digest authentication steps, retransmissions, and
  INVITE session ends with their cause and duration.

Every route uses `RealtimeMediaTelemetry.RouteOptions` (multi-producer, no statistics), and emitting
with no subscribers allocates nothing.

## Install

```bash
dotnet add package HPD-Media.Diagnostics
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
