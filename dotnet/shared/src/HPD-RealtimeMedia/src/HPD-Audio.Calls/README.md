# HPD-Audio.Calls

The call model shared by every HPD realtime media call kind: `AudioCall`, `AudioCallState`,
`AudioCallFailure`, `AudioCallEnd`, and `AudioCallHost`, which runs one handler per call whatever
signaling admitted it. Every call also carries DTMF (`ReadDtmfAsync`, `SendDtmfAsync` when
`CanSendDtmf`, with `DtmfDigit`, `DtmfEvent`, and `DtmfDigits`) and can drop outbound audio written
but not yet sent (`ClearOutboundAudioAsync`).

## Install

```bash
dotnet add package HPD-Audio.Calls
```

## Use When

Use this package to write call handlers and hosts that work with any call kind.
