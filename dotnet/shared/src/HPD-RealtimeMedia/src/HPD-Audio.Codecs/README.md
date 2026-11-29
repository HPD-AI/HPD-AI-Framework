# HPD-Audio.Codecs

Realtime audio codec contracts for HPD media infrastructure, the L16 codec (network and
little-endian byte order), `PcmLossConcealer`, the packet-loss concealment G.711 and L16 share, and
`ComfortNoiseGenerator`, which renders RFC 3389 comfort noise at a level in -dBov, spectrally shaped
by the payload's reflection coefficients.

## Install

```bash
dotnet add package HPD-Audio.Codecs
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
