#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The internal steps the jitter buffer and the pacer drive: accept without decoding, decode,
/// conceal, play a gap, and on the send side encode without packetizing and write with a marker
/// and a timestamp jump.
/// </summary>
public sealed class RtpAudioPumpSplitTests
{
    private static readonly AudioFormat Pcm8k = new() { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };

    private static readonly EncodedAudioFormat Pcmu = new() { Encoding = AudioEncoding.Pcmu, SampleRate = 8000, ChannelCount = 1, RtpClockRate = 8000 };

    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public void TryAccept_ParsesAndResolvesWithoutDecoding()
    {
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap _) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);
        byte[] packet = Packet(sequenceNumber: 7, timestamp: 1600, payload: [1, 2, 3, 4]);

        RtpAudioInboundStatus status = pump.TryAccept(packet, packet.Length, out RtpHeader header, out ReadOnlySpan<byte> payload, out RtpAudioFormatBinding binding);

        Assert.Equal(RtpAudioInboundStatus.Success, status);
        Assert.Equal(7, header.SequenceNumber);
        Assert.Equal(1600u, header.Timestamp);
        Assert.Equal([1, 2, 3, 4], payload.ToArray());
        Assert.Equal(AudioEncoding.Pcmu, binding.EncodedFormat.Encoding);
        Assert.Empty(decoder.Modes);
        Assert.Empty(sink.Frames);
    }

    [Fact]
    public void TryAccept_RejectsAnUnknownPayloadType()
    {
        (RtpAudioInboundPump pump, _, _, _) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);
        byte[] packet = Packet(1, 160, [1], payloadType: 9);

        Assert.Equal(RtpAudioInboundStatus.UnknownPayloadType, pump.TryAccept(packet, packet.Length, out _, out _, out _));
    }

    [Fact]
    public void Decode_CarriesTheDiscontinuityFlagOnTheDecodedFrame()
    {
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);
        byte[] packet = Packet(1, 160, [1, 2]);
        Assert.Equal(RtpAudioInboundStatus.Success, pump.TryAccept(packet, packet.Length, out RtpHeader header, out ReadOnlySpan<byte> payload, out RtpAudioFormatBinding binding));

        Assert.Equal(RtpAudioInboundStatus.Success, pump.Decode(payload, header, binding, Frame, AudioFrameFlags.Discontinuity));
        Assert.Equal(RtpAudioInboundStatus.Success, pump.Decode(payload, header, binding, Frame));

        Assert.Equal([DecodeMode.Primary, DecodeMode.Primary], decoder.Modes);
        Assert.Equal(AudioFrameFlags.Discontinuity, sink.Frames[0].Flags);
        Assert.Equal(AudioFrameFlags.None, sink.Frames[1].Flags);
    }

    [Fact]
    public void Conceal_UsesTheDecodersConcealment()
    {
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);

        Assert.Equal(RtpAudioInboundStatus.Success, pump.Conceal(Binding(map), Frame, [9, 9], AudioFrameFlags.None, out bool recovered));

        Assert.False(recovered);
        Assert.Equal([DecodeMode.ConcealLoss], decoder.Modes);
        Assert.Equal(AudioRecoveryKind.PacketLossConcealment, sink.Frames[0].RecoveryKind);
        Assert.Equal(160, sink.Frames[0].Samples);
    }

    [Fact]
    public void Conceal_RecoversFromTheNextPacketsFecWhenNegotiated()
    {
        EncodedAudioFormat opus = new()
        {
            Encoding = AudioEncoding.Opus,
            SampleRate = 8000,
            ChannelCount = 1,
            RtpClockRate = 8000,
            Parameters = new FecParameters(true)
        };
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(
            AudioDecoderCapabilities.ConcealLoss | AudioDecoderCapabilities.ForwardErrorCorrection, opus);

        Assert.Equal(RtpAudioInboundStatus.Success, pump.Conceal(Binding(map), Frame, [5, 6], AudioFrameFlags.Discontinuity, out bool recovered));
        Assert.True(recovered);
        Assert.Equal(DecodeMode.RecoverPreviousFromFec, decoder.Modes[^1]);
        Assert.True(decoder.LastFecNegotiated);
        Assert.Equal(AudioFrameFlags.Discontinuity, sink.Frames[^1].Flags);

        // Without a following payload there is nothing to recover from.
        Assert.Equal(RtpAudioInboundStatus.Success, pump.Conceal(Binding(map), Frame, default, AudioFrameFlags.None, out recovered));
        Assert.False(recovered);
        Assert.Equal(DecodeMode.ConcealLoss, decoder.Modes[^1]);
    }

    [Fact]
    public void Conceal_DoesNotUseFecThatWasNotNegotiated()
    {
        EncodedAudioFormat opus = new() { Encoding = AudioEncoding.Opus, SampleRate = 8000, ChannelCount = 1, RtpClockRate = 8000 };
        (RtpAudioInboundPump pump, FakeDecoder decoder, _, RtpAudioFormatMap map) = CreateInbound(
            AudioDecoderCapabilities.ConcealLoss | AudioDecoderCapabilities.ForwardErrorCorrection, opus);

        Assert.Equal(RtpAudioInboundStatus.Success, pump.Conceal(Binding(map), Frame, [5, 6], AudioFrameFlags.None, out bool recovered));

        Assert.False(recovered);
        Assert.Equal([DecodeMode.ConcealLoss], decoder.Modes);
    }

    [Fact]
    public void ConcealAndPlayGap_WriteSilenceForADecoderWithoutConcealment()
    {
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(AudioDecoderCapabilities.None, Pcmu);

        Assert.Equal(RtpAudioInboundStatus.Success, pump.Conceal(Binding(map), Frame, default, AudioFrameFlags.Discontinuity, out _));
        Assert.Equal(RtpAudioInboundStatus.Success, pump.PlayGap(Binding(map), TimeSpan.FromMilliseconds(10), AudioFrameFlags.None));

        Assert.Empty(decoder.Modes);
        Assert.Equal(2, sink.Frames.Count);
        Assert.Equal(160, sink.Frames[0].Samples);
        Assert.Equal(AudioFrameFlags.Discontinuity, sink.Frames[0].Flags);
        Assert.Equal(80, sink.Frames[1].Samples);
        Assert.All(sink.Frames, frame => Assert.True(frame.AllZero));
    }

    [Fact]
    public void PlayGap_ConcealsForADecoderThatConceals()
    {
        // The concealment fades to silence, so a real pause still ends silent.
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);

        Assert.Equal(RtpAudioInboundStatus.Success, pump.PlayGap(Binding(map), Frame, AudioFrameFlags.None));

        Assert.Equal([DecodeMode.ConcealLoss], decoder.Modes);
        Assert.Single(sink.Frames);
    }

    [Fact]
    public void DecodeDiscarded_DecodesButWritesNothing()
    {
        (RtpAudioInboundPump pump, FakeDecoder decoder, RecordingSink sink, RtpAudioFormatMap map) = CreateInbound(AudioDecoderCapabilities.ConcealLoss, Pcmu);
        byte[] packet = Packet(1, 160, [1, 2]);
        Assert.Equal(RtpAudioInboundStatus.Success, pump.TryAccept(packet, packet.Length, out RtpHeader header, out ReadOnlySpan<byte> payload, out RtpAudioFormatBinding binding));

        Assert.Equal(RtpAudioInboundStatus.Success, pump.DecodeDiscarded(payload, header, binding, Frame));

        Assert.Equal([DecodeMode.Primary], decoder.Modes);
        Assert.Empty(sink.Frames);
    }

    [Fact]
    public void EncodeThenWritePayload_StampsMarkerAndTimestampJumpWithContiguousSequence()
    {
        var map = new RtpAudioFormatMap(1, [new RtpAudioFormatBinding { PayloadType = 0, EncodedFormat = Pcmu, DefaultPacketTime = Frame }]);
        var packets = new PacketSink();
        var pump = new RtpAudioOutboundPump(
            new FakeEncoder(Pcm8k, Pcmu),
            map,
            PassthroughProtector.Create(PacketDirection.Outbound),
            packets,
            ssrc: 0x01020304,
            payloadType: 0,
            initialSequenceNumber: 65535,
            initialTimestamp: 1000);
        var encoded = new EncodedSink();
        byte[] pcm = new byte[320];

        Assert.Equal(RtpAudioOutboundStatus.Success, pump.Encode(new AudioFrameView(pcm, Pcm8k, 160), encoded));
        Assert.Empty(packets.Packets);
        Assert.Single(encoded.Payloads);
        Assert.Equal(8000, pump.ClockRate);

        byte[] scratch = new byte[1500];
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.WritePayload(encoded.Payloads[0], 160, marker: true, timestampJump: 0, scratch));
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.WritePayload(encoded.Payloads[0], 160, marker: false, timestampJump: 0, scratch));
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.WritePayload(encoded.Payloads[0], 160, marker: true, timestampJump: 2400, scratch));

        RtpHeader[] headers = packets.Packets.Select(Parse).ToArray();
        Assert.Equal([true, false, true], headers.Select(h => h.Marker));
        Assert.Equal([65535, 0, 1], headers.Select(h => (int)h.SequenceNumber));
        Assert.Equal([1000u, 1160u, 1320u + 2400u], headers.Select(h => h.Timestamp));
        Assert.True(pump.TryGetSenderStatistics(out RtpSenderStatistics statistics));
        Assert.Equal(3u, statistics.PacketCount);
        Assert.Equal(1320u + 2400u, statistics.LastRtpTimestamp);
    }

    private static RtpHeader Parse(byte[] packet)
    {
        Assert.Equal(RtpPacketStatus.Success, RtpPacketReader.TryParse(packet, out RtpPacketView view));
        return view.Header;
    }

    private static RtpAudioFormatBinding Binding(RtpAudioFormatMap map)
    {
        Assert.True(map.TryGetFormat(0, out RtpAudioFormatBinding binding));
        return binding;
    }

    private static (RtpAudioInboundPump Pump, FakeDecoder Decoder, RecordingSink Sink, RtpAudioFormatMap Map) CreateInbound(
        AudioDecoderCapabilities capabilities,
        EncodedAudioFormat format)
    {
        var map = new RtpAudioFormatMap(1, [new RtpAudioFormatBinding { PayloadType = 0, EncodedFormat = format, DefaultPacketTime = Frame }]);
        var decoder = new FakeDecoder(Pcm8k, capabilities);
        var sink = new RecordingSink();
        return (new RtpAudioInboundPump(PassthroughProtector.Create(PacketDirection.Inbound), map, decoder, sink), decoder, sink, map);
    }

    private static byte[] Packet(ushort sequenceNumber, uint timestamp, byte[] payload, byte payloadType = 0)
    {
        var packet = new RtpPacket
        {
            Header = new RtpHeader { PayloadType = payloadType, SequenceNumber = sequenceNumber, Timestamp = timestamp, Ssrc = 0x01020304 },
            Payload = payload,
            ArrivalTime = DateTimeOffset.UtcNow
        };
        byte[] buffer = new byte[64];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(packet, buffer, out int written));
        return buffer[..written];
    }

    private sealed class FecParameters(bool useInBandFec) : IEncodedAudioFormatParameters
    {
        public bool TryGet(EncodedAudioParameter parameter, out EncodedAudioFormatParameter value)
        {
            value = new EncodedAudioFormatParameter { Parameter = parameter, BooleanValue = useInBandFec };
            return parameter == EncodedAudioParameter.OpusUseInBandFec;
        }
    }

    private sealed class FakeDecoder(AudioFormat outputFormat, AudioDecoderCapabilities capabilities) : IRealtimeAudioDecoder
    {
        private readonly byte[] pcm = new byte[4096];

        public AudioFormat OutputFormat { get; } = outputFormat;

        public AudioDecoderCapabilities Capabilities { get; } = capabilities;

        public List<DecodeMode> Modes { get; } = [];

        public bool LastFecNegotiated { get; private set; }

        public AudioCodecStatus Decode(in AudioDecodeInputView input, IAudioFrameViewSink sink)
        {
            Modes.Add(input.Mode);
            LastFecNegotiated = input.InBandFecNegotiated;
            int samples = (int)(input.Duration.TotalSeconds * OutputFormat.SampleRate);
            pcm.AsSpan(0, samples * 2).Fill(1);
            AudioRecoveryKind recovery = input.Mode switch
            {
                DecodeMode.ConcealLoss => AudioRecoveryKind.PacketLossConcealment,
                DecodeMode.RecoverPreviousFromFec => AudioRecoveryKind.ForwardErrorCorrection,
                _ => AudioRecoveryKind.None
            };
            return sink.TryWrite(new AudioFrameView(pcm.AsSpan(0, samples * 2), OutputFormat, samples, recoveryKind: recovery))
                ? AudioCodecStatus.Success
                : AudioCodecStatus.SinkBackpressure;
        }
    }

    private sealed record RecordedFrame(int Samples, AudioFrameFlags Flags, AudioRecoveryKind RecoveryKind, bool AllZero);

    private sealed class RecordingSink : IAudioFrameViewSink
    {
        public List<RecordedFrame> Frames { get; } = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            Frames.Add(new RecordedFrame(frame.SamplesPerChannel, frame.Flags, frame.RecoveryKind, !frame.Data.ContainsAnyExcept((byte)0)));
            return true;
        }
    }

    private sealed class FakeEncoder(AudioFormat inputFormat, EncodedAudioFormat outputFormat) : IRealtimeAudioEncoder
    {
        public AudioFormat InputFormat { get; } = inputFormat;

        public EncodedAudioFormat OutputFormat { get; } = outputFormat;

        public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink)
        {
            ReadOnlySpan<byte> payload = [0xAA, 0xBB];
            return sink.TryWrite(new EncodedAudioFrameView(OutputFormat, payload, frame.Duration))
                ? AudioCodecStatus.Success
                : AudioCodecStatus.SinkBackpressure;
        }
    }

    private sealed class EncodedSink : IEncodedAudioFrameViewSink
    {
        public List<byte[]> Payloads { get; } = [];

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            Payloads.Add(frame.Data.ToArray());
            return true;
        }
    }

    private sealed class PacketSink : IProtectedRtpPacketSink
    {
        public List<byte[]> Packets { get; } = [];

        public bool TryWrite(ReadOnlySpan<byte> packet)
        {
            Packets.Add(packet.ToArray());
            return true;
        }
    }
}
