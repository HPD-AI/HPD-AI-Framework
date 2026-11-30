# HPD-Media.Sctp

SCTP over DTLS (RFC 8261) for WebRTC data channels (RFC 8831), written for HPD realtime media.
`SctpAssociation` runs one association on the application data of a completed DTLS handshake and
carries negotiated data channels: both sides open the same stream id with the same options out
of band (W3C `negotiated: true`); DCEP (RFC 8832) is not used.

## Install

```bash
dotnet add package HPD-Media.Sctp
```

`HPD-Media.WebRTC` references it: `WebRtcPeerConnection` starts the association when the data
channel section is negotiated, so most applications open channels on the peer connection.

## Use

```csharp
await using var association = new SctpAssociation(new SctpAssociationOptions { RemoteMaxMessageSize = 65536 });
DataChannel reliable = await association.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "reliable" });
association.Start(handshake.ApplicationData!); // the DTLS handshake ran with ApplicationData = true

await reliable.SendAsync("hello");
await foreach (DataChannelMessage message in reliable.ReadAsync())
{
    Console.WriteLine(message.GetText());
}
```

Open channels before the association is established to receive what the peer sends at once;
`OpenNegotiatedAsync` completes when the association is up.

## Behaviour

- **Protocol (RFC 9260).** Setup with an HMAC-SHA256 signed state cookie (either side may
  initiate; a collision resolves to one association), SACK with gap reports and duplicate TSNs,
  RFC 6298 retransmission timeout, fast retransmit and fast recovery, slow start and congestion
  avoidance, the receiver window, fragmentation and reassembly, ordered and unordered delivery,
  round robin across streams, SHUTDOWN, ABORT, ERROR, and CRC32c on every packet. No heartbeats:
  ICE consent watches the path, and `MaxRetransmissions` consecutive timeouts end the association.
- **Partial reliability (RFC 3758, RFC 7496).** `MaxRetransmits` (0 sends each message once) or
  `MaxPacketLifeTime`; abandoned messages are skipped with FORWARD TSN.
- **Closing a channel (RFC 6525).** Queued messages are sent, then the outgoing stream is reset;
  the peer resets its own and the id can be reused.
- **Back-pressure.** A reliable channel's `SendAsync` waits while `BufferedAmount` is above
  `BufferedAmountHighWater` (1 MiB); a lossy one drops its oldest unsent message. Received
  messages wait for the reader up to `ReceiveCapacity` (256): a reliable channel at the limit
  closes the receive window, a lossy one drops its oldest unread message.
- **Messages** up to the peer's `a=max-message-size` are sent; larger ones are refused. Received
  messages larger than `MaxMessageSize` are dropped and counted. Empty messages use PPIDs 56 and 57.
- **Timers** run on `TimeProvider`, so tests drive them with a manual clock.

## Observability

Logs under `HPD.Media.Sctp.SctpAssociation`, events 5600-5699: association up and down, aborts
with their cause, transport closure, channel open and close, and, at most once per five seconds,
retransmission and drop summaries. Payloads are never logged. Metrics on the `HPD.RealtimeMedia`
meter: `hpd.sctp.retransmissions` and `hpd.sctp.data.dropped` (by `reason`).

## Use When

Use this package directly when you run data channels over your own DTLS transport; otherwise use
the data channels of `WebRtcPeerConnection`.
