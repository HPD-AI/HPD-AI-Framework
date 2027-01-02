# HPD-Audio.Rtp

The audio pipeline of HPD realtime media. `AudioPipeline` runs one RTP audio stream on the `RtpSender` and the `RtpReceiver`s
of an `RtpTransport` (`HPD-Media.RtpTransport`): the transport owns the path, keying, SSRCs, sequence numbers, RTCP, NACK,
congestion control and scheduling; the pipeline owns what is audio: decoders, the jitter buffer, concealment, comfort noise, DTMF, idle fill, packet-time
regrouping, and the send schedule; it registers its sender with the bitrate allocator, and an encoder with
`IAudioEncoderRateControl` (Opus) follows the allocation, within its own range, less the per-packet overhead.
`RtpAudioMediaMap` is the audio view of a negotiation.
`AudioPipelineOptions.Encoding` says whether the stream is speech or music and at what bitrate.

```csharp
RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = path, Keying = RtpKeying.None });
RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
transport.Apply(map.CreateTransportParameters(sender, receiver));
AudioPipeline pipeline = AudioPipeline.Start(new AudioPipelineOptions
{
    Sender = sender,
    Receivers = [receiver],
    MediaMap = map,
    Codecs = codecs
});
// read pipeline.InboundAudio, write pipeline.OutboundAudio
```

`AudioPipeline.Start` is synchronous and returns at once; the pipeline reads each receiver in a loop and sends through its sender.
It does not own the transport: dispose the pipeline first, then the transport. A call kind builds one pipeline per negotiated
audio section; `HPD-Calls.Rtp` holds the shared call base.

`AudioPipelineOptions.JitterBuffer` buffers inbound packets and plays them out on a 10 ms loop, recovering lost packets from
forward error correction or concealing them; it is off by default. `AudioPipelineOptions.Scheduling` (`AudioSendScheduling`)
sends outbound frames written ahead of real time one frame duration apart, with backpressure, talkspurt markers, and an
`IClearableAudioSink` that drops the queue; it is off by default on a pipeline and on by default for calls.

`RtpAudioMediaMap` is built from the codecs both sides list (`RtpAudioMediaMapSide`: `RtpCodecParameters` and the packet times;
`RtpAudioMediaMapSide.FromSdp` reads them from an SDP media section): inbound audio is decoded with the local side's payload
types plus the remote's numbers for the same codecs, outbound audio is sent with the remote's. `CreateTransportParameters` turns it into what
`RtpTransport.Apply` takes. Inbound packets reach the pipeline authenticated and classified by the transport; the pipeline
routes them by payload type: RFC 4733 telephone events go to `AudioPipelineOptions.TelephoneEventReceived`, RFC 3389 comfort
noise fills transmission gaps, and a codec switch on one SSRC swaps decoders, without interrupting the audio stream.

Each audio packet carries its RFC 6464 level (`RtpAudioLevelMeter`, measured from the PCM before encoding) when the sender's
negotiated header extensions include `ssrc-audio-level`. Sender reports take their RTP timestamp from the pipeline's send
schedule (`IRtpSenderClock`), on the sender's clock, so the NTP and RTP timestamps of a report name the same instant. A pause
over 30 ms is carried in the RTP timestamp, with or without `Scheduling`.

With `AudioPipelineOptions.CaptureTimeline` (one `RtpCaptureTimeline` for every pipeline of a call), a decoded frame's
`CaptureTime` is when it was captured, as time since the call connected; it is null until a sender report of its stream.

A renegotiated map is applied with `UpdateMediaMap`; a new remote address restarts the inbound stream with `ResetInbound`
(after `RtpTransport.UpdateRemote`). Apply the transport's parameters before the map when it begins to send, and after it when it
stops sending, so a digit in progress ends through a sender that still sends.

A pipeline makes its receiving and its sending half when a map first needs one (`InboundAudio` and `OutboundAudio` are null
until then). A half whose direction ends stays idle and comes back with it. To widen later, give the pipeline its `Sender` and
`Receivers` when it starts.

Outbound audio is regrouped into packets of the negotiated packet time (`SendPacketTime`, else the remote `a=ptime`, clamped
to `a=maxptime`, the codec, and the sender's payload budget), and `IdleFill` keeps RTP flowing while the application is quiet
(encoded silence, or RFC 3389 comfort noise when negotiated). `AudioPipeline.SendDtmfAsync` sends DTMF as RFC 4733 events on the
audio stream (start packet with the marker, growing durations, three end packets one packet time apart, long events in 0xFFFF
segments), or as in-band tones on G.711 and L16 when no telephone-event is negotiated (`RtpDtmfOptions`).

`AudioPipelineOptions.LoggerFactory` logs the pipeline's start and stop, renegotiated media, and stream resynchronization after a
sequence restart under `HPD.Audio.Rtp.AudioPipeline`, with event ids 5200-5399 and never per packet.

## Install

```bash
dotnet add package HPD-Audio.Rtp
```

## Use When

Use this package to run RTP audio yourself, or to build a call kind on RTP.
