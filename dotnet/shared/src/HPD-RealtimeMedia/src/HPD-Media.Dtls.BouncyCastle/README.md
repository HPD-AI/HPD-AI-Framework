# HPD-Media.Dtls.BouncyCastle

The DTLS 1.2 handshake with the use_srtp extension (RFC 5764) that keys WebRTC calls, backed by
BouncyCastle. `BouncyCastleDtlsSrtpHandshake` runs it over a selected datagram path with mutual
certificate authentication, as WebRTC requires (RFC 8827 section 6.5), and exports the SRTP keying
material. Peer certificates are self-signed: identity is checked against the SDP fingerprint, not a
certificate chain. Handshake messages are fragmented to `BouncyCastleDtlsOptions.MaximumDatagramSize`
(1200 bytes by default), and the whole handshake, retransmissions included, is bounded by
`HandshakeTimeout` (10 seconds by default).

## Install

```bash
dotnet add package HPD-Media.Dtls.BouncyCastle
```

`HPD-RealtimeMedia` references it, and `RealtimeMediaDefaults.WebRtc` already uses it.

## Use

`BouncyCastleDtlsSrtpHandshake.ForCalls()` creates a handshake per call for its DTLS role. As the
server it keeps answering a client that retransmits its final flight, for at least the handshake
timeout; as the client it does not linger:

```csharp
WebRtcAudioCallOptions options = new()
{
    Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(new BouncyCastleDtlsOptions { HandshakeTimeout = TimeSpan.FromSeconds(5) }),
    Codecs = [RtpAudioCodec.Pcmu()]
};
```

## Application Data

A handshake run with `SecureHandshakeOptions.ApplicationData = true` keeps the DTLS association
open: `SecureHandshakeResult.ApplicationData` sends and receives DTLS application data records,
which is how SCTP data channels travel (RFC 8261). Disposing it sends `close_notify`; the peer's
`close_notify` or a fatal alert ends it with that reason. Without the option nothing changes.

## Use When

Use this package when you build `WebRtcAudioCallOptions` yourself instead of starting from
`RealtimeMediaDefaults.WebRtc`, or when you run a DTLS-SRTP handshake on your own datagram path.
