# HPD-Video.Codecs.OpenH264

H.264 encoding and decoding for HPD realtime media: a binding to an OpenH264 library that the application supplies, through
unmanaged function pointers (Native AOT compatible). **This package contains no OpenH264 binary, and HPD ships none.**
VP8 (`HPD-Video.Codecs.Vpx`) is the default video codec; H.264 is opt-in.
The package is not published yet: it ships with `VideoPipeline` (V-S4).

## Licence and patents

The OpenH264 source code is BSD-2-Clause licensed (Copyright (c) 2013, Cisco Systems). The copyright licence does not
cover patents, and H.264 is covered by patents.

Cisco's MPEG LA patent cover applies only to Cisco's own binary, and only if:

1. it is "separately downloaded to an end user's device, and not integrated into or combined with third party software
   prior to being downloaded";
2. the end user can enable and disable it;
3. the app shows "OpenH264 Video Codec provided by Cisco Systems, Inc."

The application must also reproduce Cisco's binary licence text, with these conditions, in its EULA or wherever it presents
licensing information. The cover also applies only to the personal use of a consumer and other uses "in which it does not
receive remuneration". A paid, server-side agent service is therefore likely outside it. Read Cisco's full terms at
<http://www.openh264.org/BINARY_LICENSE.txt>.

**The patent licence decision belongs to the application.** It takes one of two routes:

- on a consumer device, download Cisco's binary on first use and meet the conditions above; or
- anywhere else, obtain its own AVC patent licence.

This is not legal advice; get legal review before a release.

## Use

```csharp
var options = new OpenH264Options { LibraryPath = "/path/to/libopenh264.so.8" };
if (OpenH264CodecFactory.TryCreate(options, out OpenH264CodecFactory? h264, out string? error))
{
    // h264 is an IVideoCodecFactory. Dispose its codecs before it.
}
```

With no `LibraryPath`, the system names are searched (`libopenh264.so.8`, `libopenh264.so`, `libopenh264.8.dylib`,
`libopenh264.dylib`, `openh264.dll`, `openh264-2.7.0-win64.dll`). The library must be version 2.7 or later of 2.x.
`TryCreate` returns false with a reason instead of throwing.

## What it does

- **Encoding:** Constrained Baseline from I420 frames of even size, 16 to 4096 pixels a side (NV12 is refused), for the Baseline, Constrained Baseline and Main
  profiles, packetization modes 0 and 1. Each output is one Annex B access unit, with SPS and PPS before every IDR.
  In mode 0, `VideoEncoderConfiguration.MaxEncodedUnitSize` is the payload limit of one RTP packet (more than 400 bytes;
  1188 when null).
- **Level:** when level asymmetry is not allowed, a configuration beyond the negotiated level is refused and the rates are
  kept within it.
- **Decoding:** those profiles and High and Constrained High, with error concealment off, to pooled I420 frames. After a
  failure the decoder returns `NeedsKeyFrame` until a keyframe decodes.
- **Decode limits:** every sequence parameter set is read before the data reaches the library. One that is unreadable, not
  8-bit 4:2:0 or larger than `MaxDecodeWidth`, `MaxDecodeHeight` or `MaxDecodePixels` is
  `UnsupportedFormat`. The limits apply to the coded picture, before cropping (1080p is coded as 1920 x 1088), and
  portrait 4K (2160 x 3840) is within the defaults (width 3840, height 3840).

## Tests

The tests that need the library run when `HPD_OPENH264_PATH` names one built from the OpenH264 v2.7.0 source; it is a test
fixture only and is never packed.
