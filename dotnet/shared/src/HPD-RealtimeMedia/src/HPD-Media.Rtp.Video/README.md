# HPD-Media.Rtp.Video

The RTP payload formats of VP8 (RFC 7741) and H.264 (RFC 6184, packetization modes 0 and 1) for HPD realtime media:
packetisers, and depacketisers that report the facts of each packet. The package is not published yet: it ships with
`VideoPipeline` (V-S4).

## Use

```csharp
RtpVideoPayloadFormat format = RtpVideoPayloadFormats.Create(new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 });
```

- `IRtpVideoPacketizer` serves one sending stream. `Begin` takes an `EncodedVideoFrame` (for H.264, one Annex B access
  unit) and `RtpVideoPayloadLimits`; `TryNext` writes one payload and says whether it carries the marker.
- `IRtpVideoDepacketizer` is stateless. `TryParse` returns an `RtpVideoPacketInfo` over the payload, and
  `TryWriteFrameData` writes what the packet adds to the encoded frame.
- Neither allocates per packet.

## Not included

Ordering packets, finding frame boundaries, loss handling and the jitter buffer are not in this package; the video
pipeline does them. Interleaved mode (H.264 mode 2), VP9, AV1 and the RTP header extensions of video are not supported.

## VP8

Every packet carries a 15-bit PictureID that goes up by one for each frame packetised. Frames are split about equally,
without regard to partitions. The depacketiser rejects truncation only.

## H.264

Mode 0 sends one NAL unit a packet, and a unit larger than the payload is `InvalidInput`: set
`VideoEncoderConfiguration.MaxEncodedUnitSize` to the payload limit. Mode 1 aggregates (STAP-A) and fragments (FU-A).
The depacketiser rejects types 0, 25 to 27 and 29 to 31, malformed aggregation and fragmentation units, and any STAP-A or
FU-A in mode 0.
