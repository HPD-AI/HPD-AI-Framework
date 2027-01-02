#nullable enable

using HPD.Media.TestSupport;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;

// The type and its namespace share a name; inside HPD.Media the namespace would win.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The audio pipeline on two real transports (design section 6): it registers what its encoder needs with the bitrate allocator, follows
/// the allocator's share (Opus goes below its configured rate only when the target falls below the senders' maximums, and raises it again), keeps
/// a fixed-rate codec where it is, sets the receiver's repair horizon from its jitter buffer, and plays a recovered packet like any other.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class AudioPipelineAllocationTests
{
    private const int OpusPayloadType = 111;

    [OpusFact]
    public async Task Opus_FollowsAFallingEstimateBelowItsMaximum_AndRaisesItAgain()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? libopus, out string? error), error);
        using (libopus)
        {
            var spy = new RateSpyFactory(new OpusCodecFactory(libopus!));
            WireTap? answererTap = null;
            await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
                RtpAudioCodec.Opus(spy),
                wrapAnswererPath: path => answererTap = new WireTap(path));
            RtpSender sender = pair.Offerer.Sender!;
            AllowRembFor(pair.Offerer);
            using var streaming = new CancellationTokenSource();
            Task writing = WriteNoiseAsync(pair.Offerer.OutboundAudio!, streaming.Token);

            // On a quiet path the allocator gives the audio all it asked for: the configured rate.
            await WaitAsync(() => answererTap!.Of(OpusPayloadType).Length > 40, "audio does not flow");
            Assert.Equal(32_000, spy.Encoders[0].Maximum);
            Assert.Equal(12_000, spy.Encoders[0].Minimum);
            Assert.DoesNotContain(spy.Encoders[0].Requested, rate => rate < 32_000);
            int highPackets = answererTap!.Of(OpusPayloadType).Length;
            double highSize = MeanPayload(answererTap, 10, highPackets);

            // The peer's REMB says the path carries 20 kbit/s: the allocator gives less than the maximum and the encoder follows.
            await SendRembAsync(answererTap, sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), 20_000);
            await WaitAsync(() => spy.Encoders[0].Requested.Any(rate => rate <= 21_000), "Opus does not follow the REMB down");
            int lowFrom = answererTap.Of(OpusPayloadType).Length + 15;
            await WaitAsync(() => answererTap.Of(OpusPayloadType).Length > lowFrom + 40, "audio stops");
            double lowSize = MeanPayload(answererTap, lowFrom, lowFrom + 40);
            Assert.True(highSize > lowSize * 1.3, $"{highSize:F1} bytes a packet at 32 kbit/s against {lowSize:F1} at 20 kbit/s");
            Assert.InRange(spy.Encoders[0].Requested.Min(), 12_000, 21_000);

            // The estimate recovers: the encoder is raised to its configured rate again.
            await SendRembAsync(answererTap, sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), 1_000_000);
            await WaitAsync(() => spy.Encoders[0].Requested[^1] == 32_000, "Opus does not follow the REMB up");
            int highAgainFrom = answererTap.Of(OpusPayloadType).Length + 15;
            await WaitAsync(() => answererTap.Of(OpusPayloadType).Length > highAgainFrom + 40, "audio stops");
            double highAgain = MeanPayload(answererTap, highAgainFrom, highAgainFrom + 40);
            Assert.True(highAgain > lowSize * 1.3, $"{highAgain:F1} bytes a packet raised again against {lowSize:F1}");

            await streaming.CancelAsync();
            await writing;
        }
    }

    [OpusFact]
    public async Task Opus_IsSetToTheAllocationMinusThePacketOverhead_TheMinimumIsRegisteredWithIt_AndTheWireRateMatchesTheAllocation()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? libopus, out string? error), error);
        using (libopus)
        {
            var spy = new RateSpyFactory(new OpusCodecFactory(libopus!));
            WireTap? answererTap = null;
            await using PlainRtpPair pair = await PlainRtpPair.StartAsync(RtpAudioCodec.Opus(spy), wrapAnswererPath: path => answererTap = new WireTap(path));
            RtpSender sender = pair.Offerer.Sender!;
            AllowRembFor(pair.Offerer);
            long overhead = sender.PacketOverheadBytes * 8L * 50;
            Assert.Equal(12 * 8L * 50, overhead);          // plain RTP with no extensions: the 12-byte header at 50 packets a second
            using var streaming = new CancellationTokenSource();
            Task writing = WriteNoiseAsync(pair.Offerer.OutboundAudio!, streaming.Token);
            await WaitAsync(() => answererTap!.Of(OpusPayloadType).Length > 40, "audio does not flow");

            // At rest the allocation is the registered maximum: the configured payload rate and the overhead.
            await WaitAsync(() => sender.Allocation is { Bitrate: 32_000 + 4_800 }, "the allocation does not reach the maximum");
            Assert.Equal(32_000, spy.Encoders[0].Requested[^1]);

            // A REMB of 24 kbit/s: the encoder gets the allocation less the overhead, and the stream on the wire is the allocation.
            await SendRembAsync(answererTap!, sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), 24_000);
            await WaitAsync(() => sender.Allocation is { Bitrate: 24_000 } && spy.Encoders[0].Requested[^1] == 24_000 - overhead, "Opus is not at the allocation less the overhead");
            int from = answererTap!.Of(OpusPayloadType).Length + 25;
            await WaitAsync(() => answererTap.Of(OpusPayloadType).Length > from + 100, "audio stops");
            WirePacket[] window = answererTap.Of(OpusPayloadType)[from..(from + 100)];
            // Over media time, not arrival time: each packet carries one 20 ms frame, so the rate does not depend on how the threads were scheduled.
            double seconds = window.Length * 0.020;
            double wireRate = window.Sum(packet => (packet.Payload.Length + 12) * 8.0) / seconds;
            // libopus in variable bitrate lands under its target on noise by a few percent, and by how much depends on the float rounding of
            // the build (21.6 kbit/s on one Linux build, 21.5 on arm64 macOS): the stream follows the allocation, not to the bit.
            Assert.InRange(wireRate, 24_000 * 0.85, 24_000 * 1.1);

            // A REMB under the minimum: the minimum is enforced, and it is the encoder's 12 kbit/s plus the overhead.
            await SendRembAsync(answererTap, sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), 5_000);
            await WaitAsync(() => sender.Allocation is { } a && a.Bitrate == 12_000 + overhead && spy.Encoders[0].Requested[^1] == 12_000, "the enforced minimum is not the encoder's minimum plus the overhead");

            await streaming.CancelAsync();
            await writing;
        }
    }

    [Fact]
    public async Task G711_NeverChanges_WhateverTheEstimateSays()
    {
        var spy = new RateSpyFactory(new G711CodecFactory());
        WireTap? answererTap = null;
        RtpAudioCodec pcmu = RtpAudioCodec.Pcmu() with { Factory = spy };
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(pcmu, wrapAnswererPath: path => answererTap = new WireTap(path));
        RtpSender sender = pair.Offerer.Sender!;
        AllowRembFor(pair.Offerer);
        using var streaming = new CancellationTokenSource();
        Task writing = WriteNoiseAsync(pair.Offerer.OutboundAudio!, streaming.Token);
        await WaitAsync(() => answererTap!.Of(0).Length > 30, "audio does not flow");

        // A fixed-rate codec asks for exactly its rate (64 kbit/s) and has no rate control to follow.
        await SendRembAsync(answererTap!, sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), 20_000);
        await Task.Delay(300);
        int before = answererTap!.Of(0).Length;
        await WaitAsync(() => answererTap.Of(0).Length > before + 30, "audio stops");

        Assert.Empty(spy.Encoders);
        // 64 kbit/s of payload and the 50 packets a second of header, extension block and tag: the allocator's units.
        Assert.Equal(64_000 + (sender.PacketOverheadBytes * 8 * 50), sender.Allocation!.Value.Bitrate);
        Assert.All(answererTap.Of(0), packet => Assert.Equal(160, packet.Payload.Length));
        await streaming.CancelAsync();
        await writing;
    }

    [Fact]
    public async Task TheRepairHorizon_IsTheJitterBuffersMaximumDepth()
    {
        RtpAudioCodec pcmu = RtpAudioCodec.Pcmu();
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            pcmu,
            offerer: options => PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions { MinDelay = TimeSpan.FromMilliseconds(20), InitialDelay = TimeSpan.FromMilliseconds(40), MaxDelay = TimeSpan.FromMilliseconds(350) }),
            answerer: options => options);

        Assert.Equal(TimeSpan.FromMilliseconds(350), pair.Offerer.Receiver.RepairHorizon);

        // Without a jitter buffer the pipeline has no depth of its own to bound it by: the receiver keeps its default.
        Assert.Equal(RtpReceiver.DefaultRepairHorizon, pair.Answerer.Receiver.RepairHorizon);
    }

    [Fact]
    public async Task ARecoveredPacket_FillsTheGapItLeft_AndADuplicateOfItIsDropped()
    {
        const uint PeerSsrc = 0x0BADF00D;
        const uint PeerRtxSsrc = 0x0BADF00E;
        const byte RtxPayloadType = 97;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        peerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        IDatagramPath path = new UdpDatagramPath(socket, (IPEndPoint)peerSocket.LocalEndPoint!);
        await using IDatagramPath peer = new UdpDatagramPath(peerSocket, (IPEndPoint)socket.LocalEndPoint!);
        await using (path)
        {
            SdpMediaSection section = InboundKit.PcmuWithEvents();
            var sink = new CollectingFrameSink();
            await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
            {
                Path = path,
                MediaMap = InboundKit.MapOf(section, section),
                Codecs = new G711CodecFactory(),
                InboundAudioSink = sink,
                JitterBuffer = new RtpJitterBufferOptions { MinDelay = TimeSpan.FromMilliseconds(40), InitialDelay = TimeSpan.FromMilliseconds(120), MaxDelay = TimeSpan.FromMilliseconds(300) },
                RtcpInterval = TimeSpan.FromSeconds(30)
            });

            // The peer's stream has an RTX stream: what it resends arrives on RTX packets, which the transport unwraps.
            RtpTransportParameters negotiated = session.MediaMap.CreateTransportParameters(session.Sender, session.Receiver, rtcpMux: true);
            RtpReceiverParameters receiving = negotiated.Receivers[0];
            session.Transport.Apply(negotiated with
            {
                Receivers =
                [
                    receiving with
                    {
                        Codecs = [.. receiving.Codecs, new RtpCodecParameters { PayloadType = RtxPayloadType, MimeType = "audio/rtx", ClockRate = 8000, SdpFmtpLine = "apt=0" }],
                        RemoteSources = [new RtpRemoteSource(PeerSsrc, PeerRtxSsrc)]
                    }
                ]
            });

            byte[] Media(ushort sequence) => RtpPacket(0, sequence, (uint)(sequence * 160), PeerSsrc, Payload(sequence));
            await peer.SendAsync(Media(100));
            await Task.Delay(20);
            await peer.SendAsync(Media(101));
            await Task.Delay(20);

            // 102 is lost; 103 and 104 arrive behind it, on the packet clock.
            await Task.Delay(20);
            await peer.SendAsync(Media(103));
            await Task.Delay(20);
            await peer.SendAsync(Media(104));
            await Task.Delay(20);

            // The resend of 102 arrives as an RTX packet: the original sequence number first, then the payload, and the original's timestamp (RFC 4588 section 4).
            byte[] rtx = new byte[2 + 160];
            BinaryPrimitives.WriteUInt16BigEndian(rtx, 102);
            Payload(102).CopyTo(rtx.AsSpan(2));
            await peer.SendAsync(RtpPacket(RtxPayloadType, 5000, 102 * 160, PeerRtxSsrc, rtx));
            await Task.Delay(20);
            // A second copy of the same resend is a duplicate.
            await peer.SendAsync(RtpPacket(RtxPayloadType, 5001, 102 * 160, PeerRtxSsrc, rtx));
            await WaitAsync(
                () => session.JitterBufferStatistics!.Value.PlayedPackets >= 5 && sink.FrameCount >= 5,
                "the five packets are not played: " + session.JitterBufferStatistics + " " + session.Receiver.Statistics + " received " + session.Pipeline.ReceivedRtpPackets + " dropped " + session.Pipeline.DroppedRtpPackets);

            RtpJitterBufferStatistics statistics = session.JitterBufferStatistics!.Value;
            // The transport unwrapped both copies; the second is the jitter buffer's duplicate to drop, once.
            Assert.Equal(2, session.Receiver.Statistics.RecoveredPackets);
            Assert.Equal(0, statistics.LatePackets);
            Assert.Equal(5, statistics.PlayedPackets);

            // The duplicate was counted and dropped, not played a second time.
            Assert.Equal(1, session.Pipeline.DroppedRtpPackets);
            // The five packets play as five frames, none concealed: the resend filled the gap. Nothing follows 104, so what the
            // buffer plays after those five is its stretch at the end of the stream (concealment), as often as the test's own
            // delay lets it run.
            Assert.All(sink.Snapshot().Frames[..5], frame => Assert.Equal(AudioRecoveryKind.None, frame.Recovery));
            await Task.Delay(100);
            Assert.Equal(5, session.JitterBufferStatistics!.Value.PlayedPackets);
        }
    }

    private static byte[] Payload(ushort sequence) => Enumerable.Repeat((byte)(0x80 | (sequence & 0x3F)), 160).ToArray();

    private static byte[] RtpPacket(byte payloadType, ushort sequence, uint timestamp, uint ssrc, ReadOnlySpan<byte> payload)
    {
        byte[] packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = payloadType;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
        payload.CopyTo(packet.AsSpan(12));
        return packet;
    }

    /// <summary>Negotiates <c>goog-remb</c> for the sender, as an SDP answer carrying it would: a REMB then bounds its rate.</summary>
    private static void AllowRembFor(MediaSession session)
    {
        RtpTransportParameters negotiated = session.MediaMap.CreateTransportParameters(session.Sender, session.Receiver, rtcpMux: true);
        RtpSenderParameters sending = negotiated.Senders[0];
        session.Transport.Apply(negotiated with
        {
            Senders = [sending with { Codec = sending.Codec! with { RtcpFeedback = [RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate] } }]
        });
    }

    private static async Task SendRembAsync(IDatagramPath from, uint senderSsrc, ulong bitrate)
    {
        byte[] packet = new byte[24];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(
            new RtcpReceiverEstimatedMaximumBitrate { SenderSsrc = 0x0C0FFEE0, MediaSsrc = 0, BitrateBitsPerSecond = bitrate, Ssrcs = new[] { senderSsrc } },
            packet,
            out int written));

        // The controller keeps a remote limit while it is renewed; a few repeats stand for the peer's periodic REMB.
        for (int i = 0; i < 3; i++)
        {
            await from.SendAsync(packet.AsMemory(0, written));
            await Task.Delay(50);
        }
    }

    private static double MeanPayload(WireTap tap, int from, int to)
    {
        WirePacket[] packets = tap.Of(OpusPayloadType)[from..to];
        return packets.Average(packet => (double)packet.Payload.Length);
    }

    /// <summary>Writes 20 ms frames of broadband noise on a real-time clock: noise keeps VBR Opus at the rate it is asked for.</summary>
    private static async Task WriteNoiseAsync(IClearableAudioSink sink, CancellationToken cancellationToken)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        uint state = 0xC0FFEE;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                byte[] pcm = new byte[samples * format.ChannelCount * 2];
                for (int i = 0; i < samples * format.ChannelCount; i++)
                {
                    state = (state * 1664525) + 1013904223;
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(((int)(state >> 16) - 32768) / 2));
                }

                _ = sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail(because);
        }
    }

    /// <summary>A codec factory that wraps the encoders it makes, to see which rates the pipeline sets.</summary>
    private sealed class RateSpyFactory(IAudioCodecFactory inner) : IAudioCodecFactory
    {
        private readonly List<SpyEncoder> encoders = [];

        public IReadOnlyList<SpyEncoder> Encoders
        {
            get
            {
                lock (encoders)
                {
                    return [.. encoders];
                }
            }
        }

        public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder) => inner.TryCreateDecoder(format, out decoder);

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, AudioEncodingOptions encoding, out IAudioEncoder encoder)
        {
            if (!inner.TryCreateEncoder(inputFormat, outputFormat, encoding, out IAudioEncoder created))
            {
                encoder = null!;
                return false;
            }

            if (created is IAudioEncoderRateControl control)
            {
                var spy = new SpyEncoder(created, control);
                lock (encoders)
                {
                    encoders.Add(spy);
                }

                encoder = spy;
                return true;
            }

            encoder = created;
            return true;
        }
    }

    private sealed class SpyEncoder(IAudioEncoder inner, IAudioEncoderRateControl control) : IAudioEncoder, IRealtimeAudioEncoder, IAudioEncoderRateControl
    {
        private readonly List<int> requested = [];

        public AudioFormat InputFormat => inner.InputFormat;

        public EncodedAudioFormat OutputFormat => inner.OutputFormat;

        public int Minimum => control.MinimumBitrate;

        public int Maximum => control.MaximumBitrate;

        int IAudioEncoderRateControl.MinimumBitrate => control.MinimumBitrate;

        int IAudioEncoderRateControl.MaximumBitrate => control.MaximumBitrate;

        public List<int> Requested
        {
            get
            {
                lock (requested)
                {
                    return [.. requested];
                }
            }
        }

        public void SetBitrate(int bitrate)
        {
            lock (requested)
            {
                requested.Add(bitrate);
            }

            control.SetBitrate(bitrate);
        }

        public AudioCodecStatus Encode(in AudioFrame frame, IEncodedAudioFrameSink sink) => inner.Encode(frame, sink);

        public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink) => ((IRealtimeAudioEncoder)inner).Encode(frame, sink);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
