# HPD-Media.Sip

The SIP signaling core for HPD realtime media: a SIP user agent stack (RFC 3261 and the extensions
real PBXs, proxies, carrier trunks, and phones use) that knows nothing about audio. Session
descriptions travel as opaque bodies; an `ISipSessionDescriptionHandler` supplies and applies them.

| Area | Folder |
| --- | --- |
| Messages, URIs, parser, writer | `Messages/` |
| UDP, TCP, and TLS transports, connection reuse, keep-alive, STUN on the SIP port | `Transport/` |
| Server location (RFC 3263): NAPTR, SRV, A/AAAA, failover | `Dns/` |
| Digest authentication, client and server | `Auth/` |
| Transactions (RFC 3261 section 17, RFC 6026) | `Transactions/` |
| Dialogs | `Dialogs/` |
| INVITE sessions: offer/answer, PRACK, UPDATE, session timers, REFER | `Sessions/` |
| The stack, registration, OPTIONS, the core responder | `Ua/` |
| Message trace, redaction, statistics | `Diagnostics/` |

`SipTransportProtocol` names the transports. Transactions report their state as
`SipClientTransactionState` and `SipServerTransactionState`, and why they failed as
`SipClientTransactionFailure` and `SipServerTransactionFailure`; `SipRole` says whether the local side
is the client or the server of a dialog.

Telemetry samples (`SipTelemetryEmitters`) are defined in `HPD-Media.Diagnostics`; STUN messages on
the SIP port use `HPD-Media.Stun`.

## Install

```bash
dotnet add package HPD-Media.Sip
```

## Use When

Use this package to speak SIP directly: register with a registrar, place and answer INVITE sessions,
and exchange in-dialog requests. It depends on `HPD-Buffers`, `HPD-Media.Diagnostics`, and
`HPD-Media.Stun` only, and is Native AOT and trim safe.
