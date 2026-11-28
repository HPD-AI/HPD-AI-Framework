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
