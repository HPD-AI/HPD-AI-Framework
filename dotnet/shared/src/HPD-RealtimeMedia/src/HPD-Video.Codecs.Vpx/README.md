# HPD-Video.Codecs.Vpx

VP8 encoding and decoding for HPD realtime media, through a binding to libvpx 1.17 loaded at run time
(unmanaged function pointers, Native AOT compatible). VP8 is the default video codec.
The package is not published yet: it ships with `VideoPipeline` (V-S4).

## Use

```csharp
if (LibVpxProviderFactory.TryCreate(new LibVpxOptions(), out LibVpxProviderFactory? library, out string? error))
{
    var vp8 = new VpxCodecFactory(library);
    // vp8 is an IVideoCodecFactory. Dispose its codecs before library.
}
```

With `LibVpxOptions.LibraryPath` set, only that file is loaded. Otherwise the library bundled by
`HPD-Video.Codecs.Vpx.Native` is used if the application has it, then the system's (`libvpx.so.12`, `libvpx.so`,
`libvpx.12.dylib`, `libvpx.dylib`, or `vpx.dll`). Only libvpx 1.17 is accepted (encoder ABI 39, decoder ABI 12).
`TryCreate` returns false with a reason instead of throwing.

## What it does

- **Encoding:** one spatial and one temporal layer (`L1T1`) at a constant bitrate, from I420 or NV12 frames of 1 to 16383
  pixels a side. Keyframes are made on demand, or every `KeyFrameInterval` frames. A frame the encoder drops to hold its
  rate is reported through `IEncodedVideoFrameSink.FrameDropped`.
- **Peer limits:** a configuration beyond `VideoEncoderConfiguration.PeerLimits` is refused with a reason.
- **Decoding:** pooled I420 frames. The decoder returns `NeedsKeyFrame` for a delta frame before the first keyframe and
  after a failed or corrupted frame, until a keyframe decodes.
- **Decode limits:** a keyframe declaring more than `VpxCodecOptions.MaxDecodeWidth` (3840), `MaxDecodeHeight` (3840) or
  `MaxDecodePixels` (3840 x 2160) is `UnsupportedFormat` and never reaches libvpx.
- **Testing without the library:** `VpxCodecFactory` takes any `IVp8ProviderFactory`.

## Licence

libvpx is BSD-3-Clause licensed, with an additional patent grant (its `PATENTS` file). This package contains no libvpx
binary; `HPD-Video.Codecs.Vpx.Native` carries one, with its notices.

## Tests

The tests that need the library run when `HPD_LIBVPX_PATH` names a libvpx 1.17 shared library. Only the test attribute
reads the variable.
