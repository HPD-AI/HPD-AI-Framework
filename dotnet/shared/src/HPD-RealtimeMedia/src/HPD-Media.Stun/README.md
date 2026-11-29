# HPD-Media.Stun

The STUN message codec (RFC 5389) for HPD realtime media. Every STUN usage in the library builds on
it: ICE connectivity checks and TURN allocations in `HPD-Media.WebRTC`, and Binding requests and
keep-alives on SIP ports in `HPD-Media.Sip`.

- `StunMessage.TryReadHeader` and `StunMessage.IsStunMessage` check STUN framing (leading zero bits,
  magic cookie, message length) and read the method, class, and transaction identifier. Use
  `IsStunMessage` to tell STUN apart from other protocols sharing a port.
- `StunMessage.TryReadAttribute` walks attributes with their padding; `HasWellFormedAttributes`
  checks a whole attribute block.
- `StunMessage.TryReadAddress` and `TryWriteAddress` read and write MAPPED-ADDRESS and the XOR'd
  address attributes (XOR-MAPPED-ADDRESS and any usage attribute with the same encoding) for IPv4 and
  IPv6.
- `StunMessage.TryReadErrorCode` reads ERROR-CODE.
- `StunMessage.ComputeMessageIntegrity`, `VerifyMessageIntegrity` and `TryFindMessageIntegrity`
  handle MESSAGE-INTEGRITY (HMAC-SHA1) in constant time without allocating;
  `CreateLongTermCredentialKey` derives the long-term key, MD5(username:realm:SASLprep(password)).
- `StunMessage.ComputeFingerprint` computes FINGERPRINT (CRC-32 XOR 0x5354554E).
- `StunMessageWriter` writes a message into a caller's buffer: header, attributes, then
  MESSAGE-INTEGRITY and FINGERPRINT, keeping the header length current after every attribute.
- `StunBindingMessage` writes and parses plain Binding requests and success responses (no
  credentials), and answers a Binding request with the sender's mapped address.
- `StunSaslPrep` applies the SASLprep profile (RFC 4013) to long-term credential passwords.
- `StunTransactionId` holds a 96-bit transaction identifier without allocating.

`StunAttributeType` names the attributes RFC 5389 defines. Usage-specific attributes (ICE PRIORITY,
USE-CANDIDATE, ICE-CONTROLLING, ICE-CONTROLLED; TURN REQUESTED-TRANSPORT, LIFETIME and the others)
belong to the packages that implement those usages.

The codec is verified against the RFC 5769 test vectors.

## Install

```bash
dotnet add package HPD-Media.Stun
```

## Use When

Use this package to read or write STUN messages directly. It has no dependencies beyond the .NET
base library and is Native AOT and trim safe.
