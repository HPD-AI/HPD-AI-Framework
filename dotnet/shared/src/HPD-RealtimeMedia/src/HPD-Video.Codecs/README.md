# HPD-Video.Codecs

Video codec contracts for HPD realtime media, and the H.264 bitstream helpers the codecs and payload
formats share. The codecs themselves are in separate packages.

## Contracts

- `IVideoEncoder`, `IVideoDecoder`, `IVideoCodecFactory` and `VideoCodecSet`. Operations return a
  `VideoCodecStatus`; no exception is thrown on normal flow.
- `VideoEncoderLimits` derives what a receiving peer accepts from VP8 `max-fs`/`max-fr` or from an H.264
  level and its `max-fs`, `max-mbps` and `max-br`.
- `EncodedVideoFrame`: for H.264, one Annex B access unit.

## H.264 helpers

`H264Nal` (Annex B scanning and emulation prevention), `H264Sps.TryParse`, `H264Pps.TryParse` and
`H264SliceHeader.TryParse` read without allocating. They follow ITU-T H.264 section 7.

`H264SliceHeader.TryParse` reads `first_mb_in_slice`, the slice type and the PPS id of a slice or IDR slice. It takes
the NAL header byte and the bytes after it, and a leading part of them is enough, such as a first FU-A fragment.

The package is not published yet: it ships with `VideoPipeline` (V-S4).
