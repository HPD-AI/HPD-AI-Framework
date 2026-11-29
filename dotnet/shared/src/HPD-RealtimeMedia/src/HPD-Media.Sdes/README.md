# HPD-Media.Sdes

SDP security descriptions (SDES, RFC 4568) for HPD realtime media: the `a=crypto` attribute that
carries SRTP master keys inside the SDP of a SIP call.

- `SdesCrypto.TryParse` reads an `a=crypto` value with every RFC 4568 grammar rule: tag, suite,
  one or more `inline:` keys with exact-length base64 key and salt, `|2^n` or decimal lifetime,
  `|value:length` MKI, and session parameters. `SdesParseError` says why a value failed.
- `SdesCrypto.Format` writes a value back; `SdesCrypto.Generate` makes a fresh key and salt from
  the system's cryptographically secure random number generator.
- `SdesCrypto.Read` collects the `a=crypto` lines of an `SdpMediaSection`, skipping lines that do
  not parse.
- `SdesCrypto.IsUsable` decides whether a line can key SRTP: an implemented and accepted suite,
  exactly one key, and no session parameters other than `WSH=n` (n of at least 64).
- `SdesCrypto.CreateMaterial` turns our line and the peer's line into `SrtpProtectionMaterial`:
  our key protects outbound packets, the peer's key inbound ones, each with its own MKI and
  lifetime.

`SdesCryptoSuites` names the eight suites (`AES_CM_128_HMAC_SHA1_80/_32`,
`AES_192_CM_HMAC_SHA1_80/_32`, `AES_256_CM_HMAC_SHA1_80/_32`, `AEAD_AES_128_GCM`,
`AEAD_AES_256_GCM`), accepts the `AES_CM_192_*` and `AES_CM_256_*` spellings some peers send,
and gives each suite's key length, salt length, and SRTP profile.

SDES keys are only as confidential as the signaling that carries them: use them with SIP over TLS.

## Install

```bash
dotnet add package HPD-Media.Sdes
```

## Use When

Use this package to key SRTP from SIP/SDP offer/answer. It depends only on `HPD-Media.Sdp` and
`HPD-Media.Transport`; pair the material it creates with `HPD-Media.Srtp` to protect packets.
