# HPD-Video.Pipeline

The video pipeline of HPD realtime media, one per video m-line.

`VideoPipeline` receives: it reads an `RtpReceiver`, decodes on a thread of its own, delivers to
`InboundVideo` or `InboundSink`, and asks the peer for a keyframe by itself while the picture needs
one. It does not send yet.

```csharp
RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
transport.Apply(map.CreateTransportParameters(null, receiver));
await using VideoPipeline pipeline = VideoPipeline.Start(new VideoPipelineOptions
{
    Receiver = receiver,
    MediaMap = map,
    Codecs = codecs,
    Playout = VideoPlayout.Smoothed,   // Immediate, the default, holds nothing back.
});
```

- `VideoPipeline`: the receive loop, the decode thread, playout, keyframe requests, statistics and
  the `hpd.video.*` metrics of the `HPD.RealtimeMedia` meter. Log event ids 7200-7299.

- `RtpVideoMediaMap`: what both sides negotiated, as the formats to receive, the format to send, the
  limits of the peer, the H.264 parameter sets, and the parameters of the RTP transport.
- Frame assembly: whole frames only, from packets in any order. A frame needs its marker and a
  proven start (RFC 7741, RFC 6184).
- Reference tracking: a frame is passed on only when every frame it can refer to was decoded.
  In doubt it is not, and a keyframe is asked for.
- H.264 parameter sets by id: a keyframe without its own gets the stored ones, and a frame that
  names an unknown set is dropped whole. In a stream that sends sets, a stored set is not used past a
  packet that was lost since it arrived: the keyframe waits for the repair, or for one with its own
  sets. A peer that sends its sets once and never again stays without a picture after such a loss.
