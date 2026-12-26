#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Primitives;
using HPD.Calls.Rtp;
using HPD.Media.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.TestSupport;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

/// <summary>
/// Capture times of received audio (design V-S5 section 5.3), and a pipeline whose directions change (section 4.6): the halves
/// are made when a media map first needs them, stay idle when a direction ends, and come back.
/// </summary>
public sealed class CaptureTimeAndDirectionTests
{
    private const uint RemoteSsrc = 0x0A0B0C0D;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADecodedFramesCaptureTime_ComesFromTheSenderReports_AndIsNullBeforeTheFirst(bool jitterBuffer)
    {
        var timeline = new RtpCaptureTimeline();
        var path = new MemoryPath();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            MediaMap = Map(SdpMediaDirection.SendRecv),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            CaptureTimeline = timeline,
            JitterBuffer = jitterBuffer ? new RtpJitterBufferOptions { IdleTimeout = TimeSpan.FromSeconds(10) } : null,
        });
        timeline.Connected();

        path.Deliver(Packet(1, 1000));
        AudioFrame first = await ReadAsync(session);
        path.Deliver(SenderReport(senderSeconds: 1000, rtpTimestamp: 1160));
        path.Deliver(Packet(2, 1160));
        path.Deliver(Packet(3, 1320));
        AudioFrame second = await ReadDecodedAsync(session);
        AudioFrame third = await ReadDecodedAsync(session);

        Assert.Null(first.CaptureTime);
        Assert.InRange(second.CaptureTime!.Value, TimeSpan.Zero, Timeout);
        Assert.Equal(TimeSpan.FromMilliseconds(20), third.CaptureTime!.Value - second.CaptureTime.Value);
    }

    [Fact]
    public async Task AfterATransfer_TheNewRemoteHasCaptureTimes_UnderItsOwnCname()
    {
        var timeline = new RtpCaptureTimeline();
        var path = new MemoryPath();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            MediaMap = Map(SdpMediaDirection.SendRecv),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            CaptureTimeline = timeline,
        });
        timeline.Connected();
        path.Deliver(Packet(1, 1000));
        await ReadAsync(session);
        path.Deliver(SenderReport(senderSeconds: 9000, rtpTimestamp: 1160));
        path.Deliver(Packet(2, 1160));
        TimeSpan before = (await ReadAsync(session)).CaptureTime!.Value;

        session.Pipeline.ResetInbound();
        path.Deliver(Packet(1, 500_000, ssrc: 77));
        await ReadAsync(session);
        path.Deliver(SenderReport(senderSeconds: 40, rtpTimestamp: 500_160, ssrc: 77, cname: "them"u8));
        path.Deliver(Packet(2, 500_160, ssrc: 77));
        AudioFrame after = await ReadAsync(session);

        Assert.InRange(after.CaptureTime!.Value, before, Timeout);
    }

    [Fact]
    public async Task TheCallsInboundEndpoint_KeepsTheCaptureTime()
    {
        var pcm = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        await using var call = new CaptureCall(pcm);
        TimeSpan captured = TimeSpan.FromMilliseconds(1234);

        Assert.True(call.Sink.TryWrite(new AudioFrameView(new byte[320], pcm, 160, captureTime: captured)));
        AudioReadResult read = await call.Audio.Inbound!.ReadAsync().AsTask().WaitAsync(Timeout);

        Assert.Equal(captured, read.Frame.CaptureTime);
    }

    // Each row walks through the directions; media flows each way the map allows, and no other way.
    [Theory]
    [InlineData(false, SdpMediaDirection.RecvOnly, SdpMediaDirection.SendRecv, SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv)]
    [InlineData(false, SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv, SdpMediaDirection.RecvOnly, SdpMediaDirection.SendRecv)]
    [InlineData(true, SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv, SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv)]
    public async Task APipelineWidensAndNarrows_AndMediaFlowsEachTime(bool jitterBuffer, params SdpMediaDirection[] directions)
    {
        var near = new MemoryPath();
        var far = new MemoryPath();
        near.Peer = far;
        far.Peer = near;
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = near,
            MediaMap = Map(directions[0]),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            SenderUpFront = true,
            JitterBuffer = jitterBuffer ? new RtpJitterBufferOptions { IdleTimeout = TimeSpan.FromSeconds(10) } : null,
        });
        await using MediaSession peer = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = far,
            MediaMap = Map(SdpMediaDirection.SendRecv),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
        });

        for (int step = 0; step < directions.Length; step++)
        {
            // As a renegotiation does: from the map before, so that its version moves on.
            RtpAudioMediaMap map = step == 0 ? session.MediaMap : Map(directions[step], session.MediaMap);
            if (step > 0)
            {
                Assert.True(session.UpdateMediaMap(map), $"Step {step} was refused.");
            }

            Assert.Equal(map.CanSend || directions[..step].Any(static d => d != SdpMediaDirection.RecvOnly), session.OutboundAudio is not null);
            Assert.Equal(map.CanReceive || directions[..step].Any(static d => d != SdpMediaDirection.SendOnly), session.InboundAudio is not null);

            long sentBefore = peer.ReceivedRtpPackets;
            if (session.OutboundAudio is { } outbound)
            {
                for (int i = 0; i < 3; i++)
                {
                    // A half that stopped drops what is written.
                    outbound.TryWrite(Frame());
                }
            }

            if (map.CanSend)
            {
                await WaitUntilAsync(() => peer.ReceivedRtpPackets == sentBefore + 3);
                AudioFrame heard = await ReadAsync(peer);
                await DrainAsync(peer, 2);
                Assert.Equal(160, heard.SamplesPerChannel);
            }

            long receivedBefore = session.ReceivedRtpPackets;
            for (int i = 0; i < 3; i++)
            {
                Assert.True(peer.OutboundAudio!.TryWrite(Frame()));
            }

            if (map.CanReceive)
            {
                await DrainAsync(session, 3);
            }
            else
            {
                // The transport of a section that does not receive still counts; the pipeline plays nothing.
                if (session.InboundAudio is { } source)
                {
                    using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(quiet.Token).AsTask());
                }
            }

            if (!map.CanSend)
            {
                Assert.Equal(sentBefore, peer.ReceivedRtpPackets);
            }
        }
    }

    [Fact]
    public async Task AMapThatOpensADirectionThePipelineHasNoSenderFor_IsRefused()
    {
        var path = new MemoryPath();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            MediaMap = Map(SdpMediaDirection.RecvOnly),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
        });

        Assert.False(session.Pipeline.UpdateMediaMap(Map(SdpMediaDirection.SendRecv, session.MediaMap)));
        Assert.False(session.MediaMap.CanSend);
        Assert.Null(session.OutboundAudio);
    }

    private static AudioFrame Frame() => new()
    {
        Data = new byte[320],
        Format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 },
        SamplesPerChannel = 160,
    };

    private static async Task<AudioFrame> ReadAsync(MediaSession session)
    {
        AudioReadResult read = await session.InboundAudio!.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.True(read.HasFrame);
        return read.Frame;
    }

    // The jitter buffer plays by the real clock: when the machine stalls between two packets it fills the gap with sound of its own, which no
    // sender captured.
    private static async Task<AudioFrame> ReadDecodedAsync(MediaSession session)
    {
        AudioFrame frame;
        do
        {
            frame = await ReadAsync(session);
        }
        while (frame.IsConcealed);

        return frame;
    }

    private static async Task DrainAsync(MediaSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await ReadAsync(session);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private static RtpAudioMediaMap Map(SdpMediaDirection direction, RtpAudioMediaMap? previous = null)
    {
        var side = new RtpAudioMediaMapSide
        {
            Codecs = [new RtpCodecParameters { PayloadType = 0, MimeType = "audio/PCMU", ClockRate = 8000, Channels = 1 }]
        };
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(side, side, RtpAudioNegotiationRole.Offerer, direction, "0", 1, previous, out RtpAudioMediaMap? map));
        return map!;
    }

    private static byte[] Packet(ushort sequence, uint timestamp, uint ssrc = RemoteSsrc)
    {
        byte[] packet = new byte[12 + 160];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(
            new RtpHeader { PayloadType = 0, SequenceNumber = sequence, Timestamp = timestamp, Ssrc = ssrc },
            ReadOnlySpan<uint>.Empty,
            new byte[160].AsSpan(),
            ReadOnlySpan<byte>.Empty,
            packet,
            out _));
        return packet;
    }

    // A compound of a sender report and an SDES CNAME (RFC 3550 sections 6.4.1 and 6.5.1).
    private static byte[] SenderReport(uint senderSeconds, uint rtpTimestamp, uint ssrc = RemoteSsrc, ReadOnlySpan<byte> cname = default)
    {
        byte[] compound = new byte[44];
        compound[0] = 0x80;
        compound[1] = 200;
        BinaryPrimitives.WriteUInt16BigEndian(compound.AsSpan(2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(4), ssrc);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(8), senderSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(16), rtpTimestamp);
        compound[28] = 0x81;
        compound[29] = 202;
        BinaryPrimitives.WriteUInt16BigEndian(compound.AsSpan(30), 3);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(32), ssrc);
        compound[36] = 1;
        compound[37] = 4;
        (cname.IsEmpty ? "peer"u8 : cname).CopyTo(compound.AsSpan(38));    // four characters
        return compound;
    }

    private sealed class CaptureCall : HPD.Calls.Rtp.RtpCall
    {
        public CaptureCall(AudioFormat pcm)
            : base("capture-call", HPD.Calls.CallDirection.Outbound, new HPD.Calls.CallIdentity("test"), new CaptureOptions()) =>
            CreateAudioEndpoints(pcm, canReceive: true, canSend: true);

        public IAudioFrameViewSink Sink => PipelineInboundAudioSink!;    // there once the endpoints are

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    private sealed record CaptureOptions : HPD.Calls.Rtp.RtpCallOptions;

    /// <summary>A path in memory: what one sends, its peer receives; a test can also put a datagram in.</summary>
    private sealed class MemoryPath : IDatagramPath
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();

        public MemoryPath? Peer { get; set; }

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 10001);

        public PathState State => PathState.Ready;

        public void Deliver(byte[] datagram) => inbound.Writer.TryWrite(datagram);

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            byte[] datagram = await inbound.Reader.ReadAsync(cancellationToken);
            datagram.CopyTo(destination);
            return new DatagramReceiveResult { HasDatagram = true, BytesWritten = datagram.Length, RemoteEndPoint = RemoteEndPoint, Hint = DatagramProtocolHint.SrtpOrSrtcp };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            Peer?.Deliver(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
