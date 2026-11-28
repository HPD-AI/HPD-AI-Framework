# HPD-Audio.Codecs.G711

Managed G.711 PCMU and PCMA codecs for HPD realtime media infrastructure. The decoder conceals lost packets
with `PcmLossConcealer` and crossfades the first good frame after a loss.

## Install

```bash
dotnet add package HPD-Audio.Codecs.G711
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
