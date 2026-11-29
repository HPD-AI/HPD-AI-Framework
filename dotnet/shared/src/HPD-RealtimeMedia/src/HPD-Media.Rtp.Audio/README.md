# HPD-Media.Rtp.Audio

RTP audio packetization and depacketization contracts for HPD realtime media infrastructure, and
the auxiliary audio payloads:

- RFC 4733 telephone events: `RtpTelephoneEvent` reads and writes the four-byte payload (volume
  masked with `0x3F`); `RtpEventSet` holds the event codes a telephone-event `a=fmtp` lists;
  `RtpTelephoneEventSender` produces the packet sequence of a digit (start with marker, updates,
  long-event segments, three spaced end packets); `RtpTelephoneEventReceiver` turns received packets
  into one `RtpTelephoneEventObservation` per digit, with its duration, across loss, duplicates,
  reordering, and end timeouts.
- RFC 3389 comfort noise: `RtpComfortNoisePayload` reads and writes the level and reflection
  coefficients.

## Install

```bash
dotnet add package HPD-Media.Rtp.Audio
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
