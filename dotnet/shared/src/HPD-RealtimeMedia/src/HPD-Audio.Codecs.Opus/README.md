# HPD-Audio.Codecs.Opus

Opus encoding and decoding for HPD realtime media, bound to libopus at run time through
unmanaged function pointers (Native AOT compatible).

## Install

```bash
dotnet add package HPD-Audio.Codecs.Opus
dotnet add package HPD-Audio.Codecs.Opus.Native   # bundled libopus 1.5.2
```

## Use

```csharp
if (LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? opus, out string? error))
{
    var codec = new OpusCodecFactory(opus!); // opus!.Version is "libopus 1.5.2"
}
```

With no `LibOpusOptions.LibraryPath`, the factory loads the library `HPD-Audio.Codecs.Opus.Native`
bundles, and falls back to a system libopus. Set `LibraryPath` to use a specific build.
`TryCreate` returns false with a reason instead of throwing when no library loads.

## Speech and music

The encoder is made for what it is given (`AudioEncodingOptions`, an argument of `TryCreateEncoder`). `Speech` is
libopus's voice mode at 32 kbit/s, with DTX as negotiated. `Music` is its audio mode with the music signal hint at
96 kbit/s, never discontinuous; when the peer asks for in-band FEC, music stays in the music coder rather than moving to
the speech coder to make room for it. `AudioEncodingOptions.Bitrate` sets another rate, 6000 to 510000 bit/s.

## In-band FEC

With libopus 1.5 or later (the bundled build is), `opus!.CanInspectLbrr` is true and
`OpusDecoder.PacketHasLbrr(packet)` reports whether a packet carries in-band FEC (LBRR) data for the
frame before it. A `DecodeMode.RecoverPreviousFromFec` decode from a packet without LBRR data returns
`AudioCodecStatus.InvalidInput` without touching the decoder, so the caller conceals the loss instead
and counts a frame as recovered only when FEC data rebuilt it. With an older libopus,
`PacketHasLbrr` returns null and FEC recovery is attempted on every packet.
