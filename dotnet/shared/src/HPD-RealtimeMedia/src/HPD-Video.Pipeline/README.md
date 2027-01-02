# HPD-Video.Pipeline

The video pipeline of HPD realtime media, one per video m-line.

`VideoPipeline` sends, receives or both. A direction needs its own `Sender` or `Receiver`, and one
that has none does not exist: no thread, no loop, no stream.

- Sending: frames written to `OutboundVideo` are scaled to what the bitrate carries, encoded on a
  thread of the pipeline's own and packetised into the `RtpSender`. A newer frame replaces one that
  waits. A keyframe the peer asks for is made without being asked. `IsSendPaused` says that the
  bitrate allocator gave a wanted encoding nothing.
- Receiving: it reads an `RtpReceiver`, decodes on a thread of its own, delivers to `InboundVideo` or
  `InboundSink`, and asks the peer for a keyframe by itself while the picture needs one. `SetReceiving` pauses it (nothing is
  decoded or asked for, a resume asks for a keyframe at once, and the pause is no freeze or drop), and caps the
  rate frames are delivered at (`VideoPipelineOptions.ReceivePaused` and `MaxDeliveredFrameRate` at the start).
- Times: the timestamps sent keep the spacing of the source's `CaptureTime`, held near the line the sender reports give, so no
  capture time (missing, repeated or going back) drops a frame. A received frame's `CaptureTime` is time since the call connected,
  by the sender's clock, when the pipeline has the call's `VideoPipelineOptions.CaptureTimeline`, and null otherwise.
- `VideoPipeline.ForgetPicture` ends the picture sent: a frame that waits is dropped, the last one is not repeated, and the
  next frame written is sent as a keyframe.

## Install

```bash
dotnet add package HPD-Video.Pipeline
dotnet add package HPD-Video.Codecs.Vpx
dotnet add package HPD-Video.Codecs.Vpx.Native
```

The pipeline takes any `IVideoCodecFactory` and brings no codec of its own. `HPD-Video.Codecs.Vpx.Native` carries
libvpx; without it, install libvpx 1.17 or set `LibVpxOptions.LibraryPath`.

## Send and receive over an RtpTransport

This program runs two transports on loopback UDP. One sends a picture as VP8, the other decodes it, and tells the
sender what arrived (transport-cc), which is what the sender's bandwidth estimate rests on.

```csharp
using System.Net;
using System.Net.Sockets;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

if (!LibVpxProviderFactory.TryCreate(new LibVpxOptions(), out LibVpxProviderFactory? library, out string? error))
{
    throw new InvalidOperationException(error);
}

using LibVpxProviderFactory libvpx = library;
var codecs = new VpxCodecFactory(libvpx);

var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
await using var leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
await using var rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);

// What both sides negotiated. Both use the same list here, so it serves as the local and the remote one.
var side = new RtpVideoMediaMapSide
{
    Codecs =
    [
        new RtpCodecParameters
        {
            PayloadType = 96,
            MimeType = "video/VP8",
            ClockRate = 90000,
            RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.TransportCc]
        }
    ]
};
if (RtpVideoMediaMap.TryCreate(side, side, RtpVideoNegotiationRole.Offerer, SdpMediaDirection.SendRecv, mid: null,
        mediaGeneration: 1, previous: null, out RtpVideoMediaMap? map, out string? reason) != RtpVideoMediaMapStatus.Success)
{
    throw new InvalidOperationException(reason);
}

await using RtpTransport sending = RtpTransport.Create(new RtpTransportOptions { Path = leftPath, Keying = RtpKeying.None });
await using RtpTransport receiving = RtpTransport.Create(new RtpTransportOptions { Path = rightPath, Keying = RtpKeying.None });

// The transport-wide sequence number that transport-cc feedback reports on.
RtpHeaderExtension[] extensions =
[
    new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.TransportSequenceNumberUri }
];

RtpSender sender = sending.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video });
sending.Apply(map!.CreateTransportParameters(sender, receiver: null) with { HeaderExtensions = extensions });
RtpReceiver receiver = receiving.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
receiving.Apply(map.CreateTransportParameters(sender: null, receiver) with { HeaderExtensions = extensions });

await using VideoPipeline send = VideoPipeline.Start(new VideoPipelineOptions { Sender = sender, MediaMap = map, Codecs = codecs });
await using VideoPipeline receive = VideoPipeline.Start(new VideoPipelineOptions { Receiver = receiver, MediaMap = map, Codecs = codecs });

// A grey 320 x 180 I420 picture. The sink copies it, so one buffer serves every write.
var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 180 };
var pixels = new byte[format.ByteLength];
pixels.AsSpan().Fill(128);
VideoFrame picture = VideoFrame.CreateContiguous(format, pixels);

using var done = new CancellationTokenSource(TimeSpan.FromSeconds(10));
Task camera = Task.Run(async () =>
{
    while (!done.IsCancellationRequested)
    {
        send.OutboundVideo!.TryWrite(picture);
        await Task.Delay(33);
    }
});

if (await receive.InboundVideo!.ReadAsync(done.Token) is { } received)
{
    using (received)
    {
        Console.WriteLine($"received {received.Frame.Format.Width}x{received.Frame.Format.Height}");
    }
}

await Task.Delay(1000, done.Token);
Console.WriteLine($"feedback {sending.Statistics.FeedbackPacketsReceived > 0}, {sending.Bandwidth.FeedbackMechanism}");
Console.WriteLine($"encoded {send.Statistics.Send!.Encodings[0].FramesEncoded}, decoded {receive.Statistics.Receive!.FramesDecoded}");
done.Cancel();
await camera;
```

`RtpKeying.None` is plain RTP, and the application supplies the transport's path and keys; a WebRTC call
(`HPD-Calls.WebRTC`) runs these pipelines on its peer connection's transport for you. One pipeline may both send and receive: set `Sender` and `Receiver`. `Playout` is
`VideoPlayout.Immediate` by default, which holds nothing back; `VideoPlayout.Smoothed` releases frames at their pace.

SIP calls carry no video.

**Several sizes (simulcast).** A pipeline sends what its sender has encodings for, one to three, the smallest first. Each size
has its own encoder and packetizer and is scaled from the next larger one; all carry one timestamp for one source frame, and a
size that is off costs nothing. `VideoSendSizes.For(width, height, options)` gives the sizes, rids and bitrates of a source: three
from a long side of 960 pixels, two from 480, a screen at most two, never more than `VideoSendOptions.MaxEncodings`. A size is
off while the rate does not carry it (the largest goes first), while the source is too small for it, or while encoding takes too
long (`RtpSender.SetSuspended`, `VideoSendStatistics.Encodings`). Only the last size left is scaled down for the bitrate.
`VideoPipelineOptions.KeepSizesAlive` sends each size at least 15 times a second, for a server that drops a quiet one.
Receiving several sizes is not supported, and there is no scalable video coding.

Disposing `OutboundVideo` ends sending and leaves receiving on. Disposing the pipeline ends both;
it disposes neither the sender, the receiver nor their transport. `Statistics` has a `Send` and a
`Receive` part, each null when the pipeline does not have that direction.

- `VideoPipeline`: the threads, the receive loop, playout, keyframe requests, statistics and the
  `hpd.video.*` metrics of the `HPD.RealtimeMedia` meter. Log event ids 7200-7299.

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
