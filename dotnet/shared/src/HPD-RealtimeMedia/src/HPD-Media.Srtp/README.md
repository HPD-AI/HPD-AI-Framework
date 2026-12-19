# HPD-Media.Srtp

SRTP and SRTCP packet protection (RFC 3711) for HPD realtime media infrastructure.

`SrtpPacketProtectorFactoryBuilder` turns `SrtpProtectionMaterial` into per-SSRC packet protectors
for every `SrtpProtectionProfile`:

- AES-128, AES-192, and AES-256 counter mode with HMAC-SHA1 80- or 32-bit tags (RFC 3711,
  RFC 6188). The key derivation uses the AES-CM PRF of the master key length; the 32-bit
  profiles keep the 80-bit tag on SRTCP.
- AEAD AES-128-GCM and AES-256-GCM with 16-byte tags (RFC 7714).

Each direction has its own master key identifier: `OutboundMki` is written into every protected
packet and `InboundMki` must be present in every accepted one (`AllowMki` enables both). Each
factory counts the packets its master keys protect and accept, across all SSRCs, against the key
lifetime (`OutboundKeyLifetime`, `InboundKeyLifetime`; absent means the RFC 3711 maxima of 2^48
SRTP and 2^31 SRTCP packets). A key that reaches its lifetime yields
`PacketProtectionStatus.KeyExpired`. Replay protection uses a sliding window of 1 to 1024 packets (default 64, the RFC 3711 section 3.3.2 minimum).
Protecting and unprotecting allocate nothing after the first packet.

## Install

```bash
dotnet add package HPD-Media.Srtp
```

## Use When

Use this package to protect RTP and RTCP with keys from DTLS-SRTP or from SDES signaling.
