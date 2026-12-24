# HPD-Audio.Bridging

Bridges two HPD realtime media calls of any kind, such as a phone call and a browser call:
`AudioBridge` forwards each leg's audio to the other, converting the sample rate and channel count
(for example 8 kHz mono and 48 kHz stereo), forwards DTMF digits when the other leg can send them,
drops audio rather than let the other leg's queue grow past `AudioBridgeOptions.MaxQueuedLatency`,
and hangs up the other leg when one ends. `AudioBridgeOptions`, `AudioBridgeDtmf`, and
`AudioBridgeStatistics` configure and report it.

## Install

```bash
dotnet add package HPD-Audio.Bridging
```

## Use When

Use this package to connect two callers to each other: `await AudioBridge.RunAsync(first, second)`
waits for both calls to connect, bridges them, and returns when either ends. Both legs need audio both ways
when the bridge starts; a leg that later stops sending or receiving is waited for, not ended.
