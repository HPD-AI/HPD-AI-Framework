#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Opus.Tests;

/// <summary>
/// <c>opus_packet_has_lbrr</c> (libopus 1.5 and later) on packets from a real encoder, and the decoder's
/// use of it so a loss is counted as recovered only when the next packet carries FEC data.
/// </summary>
public sealed class LibOpusLbrrTests
{
    private const int FrameMilliseconds = 20;

    private static readonly EncodedAudioFormat Wideband = new() { Encoding = AudioEncoding.Opus, SampleRate = 16000, ChannelCount = 1, RtpClockRate = 16000 };
    private static readonly EncodedAudioFormat WebRtcOpus = new() { Encoding = AudioEncoding.Opus, SampleRate = 48000, ChannelCount = 2, RtpClockRate = 48000 };

    [LibOpusFact]
    public void BundledLibopus_ExportsTheLbrrQuery()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);

        Assert.True(factory.CanInspectLbrr);
    }

    [LibOpusFact]
    public void EncoderWithInBandFec_ProducesLbrrInManyPackets_ButNotTheFirst()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);
        List<byte[]> packets = Encode(factory, WithFec(Wideband), frames: 100);
        Assert.True(factory.TryCreateDecoderProvider(Wideband, new OpusCodecOptions(), out IOpusDecoderProvider decoder));
        using (decoder)
        {
            bool?[] flags = packets.Select(packet => decoder.PacketHasLbrr(packet)).ToArray();

            // The first packet has no previous frame to protect; after it the encoder adds LBRR to the
            // frames its activity and bit budget allow (about two in three for this signal).
            Assert.False(flags[0]);
            Assert.All(flags, flag => Assert.NotNull(flag));
            Assert.InRange(flags.Count(flag => flag == true), 40, 99);
        }
    }

    [LibOpusFact]
    public void EncoderWithoutInBandFec_ProducesNoLbrr()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);
        List<byte[]> packets = Encode(factory, Wideband, frames: 60);
        Assert.True(factory.TryCreateDecoderProvider(Wideband, new OpusCodecOptions(), out IOpusDecoderProvider decoder));
        using (decoder)
        {
            Assert.All(packets, packet => Assert.False(decoder.PacketHasLbrr(packet)));
        }
    }

    [LibOpusFact]
    public void WebRtcStereoWithInBandFec_CarriesLbrr()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);
        List<byte[]> packets = Encode(factory, WithFec(WebRtcOpus), frames: 60);
        Assert.True(factory.TryCreateDecoderProvider(WebRtcOpus, new OpusCodecOptions(), out IOpusDecoderProvider decoder));
        using (decoder)
        {
            Assert.Contains(packets, packet => decoder.PacketHasLbrr(packet) == true);
        }
    }

    [LibOpusFact]
    public void MalformedPacket_IsUnknown()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);
        Assert.True(factory.TryCreateDecoderProvider(Wideband, new OpusCodecOptions(), out IOpusDecoderProvider decoder));
        using (decoder)
        {
            // TOC code 3 (arbitrary frame count) without its frame-count byte.
            Assert.Null(decoder.PacketHasLbrr([0x03]));
            Assert.Null(decoder.PacketHasLbrr([]));
        }
    }

    [LibOpusFact]
    public async Task FecRecovery_FromAPacketWithoutLbrr_IsRefusedSoTheCallerConceals()
    {
        using LibOpusCodecProviderFactory factory = Create(fec: true);
        List<byte[]> packets = Encode(factory, WithFec(Wideband), frames: 40);
        var codecs = new OpusCodecFactory(factory);
        Assert.True(codecs.TryCreateDecoder(WithFec(Wideband), out IAudioDecoder audioDecoder));
        await using (audioDecoder)
        {
            var decoder = (OpusDecoder)audioDecoder;
            var sink = new CollectingSink();
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.Primary, packets[i]), sink));
            }

            int withLbrr = Enumerable.Range(11, 20).First(i => decoder.PacketHasLbrr(packets[i]) == true);
            Assert.False(decoder.PacketHasLbrr(packets[0]));

            // Frame 10 is lost; its successor carries LBRR: recovered with FEC.
            sink.Frames.Clear();
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.RecoverPreviousFromFec, packets[withLbrr]), sink));
            AudioFrame recovered = Assert.Single(sink.Frames);
            Assert.Equal(AudioRecoveryKind.ForwardErrorCorrection, recovered.RecoveryKind);
            Assert.Equal(16000 * FrameMilliseconds / 1000, recovered.SamplesPerChannel);

            // A successor without LBRR (the stream's first packet has none): nothing to recover from.
            sink.Frames.Clear();
            Assert.Equal(AudioCodecStatus.InvalidInput, decoder.Decode(Input(DecodeMode.RecoverPreviousFromFec, packets[0]), sink));
            Assert.Empty(sink.Frames);

            // The caller then conceals, and the decoder still works.
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.ConcealLoss, ReadOnlyMemory<byte>.Empty), sink));
            Assert.Equal(AudioRecoveryKind.PacketLossConcealment, Assert.Single(sink.Frames).RecoveryKind);
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.Primary, packets[withLbrr]), sink));
        }
    }

    [LibOpusFact]
    public async Task WithoutTheExport_FecRecoveryIsAttemptedAsBefore()
    {
        // libopus before 1.5 lacks opus_packet_has_lbrr: the provider cannot tell and every FEC decode
        // goes to libopus, which conceals internally when the packet has no LBRR data.
        Assert.True(LibOpusCodecProviderFactory.TryCreateCore(Options(fec: true), resolveOptionalExports: false, out LibOpusCodecProviderFactory? legacy, out string? error), error);
        using (legacy)
        {
            Assert.False(legacy!.CanInspectLbrr);
            List<byte[]> packets = Encode(legacy, WithFec(Wideband), frames: 20);
            var codecs = new OpusCodecFactory(legacy);
            Assert.True(codecs.TryCreateDecoder(WithFec(Wideband), out IAudioDecoder audioDecoder));
            await using (audioDecoder)
            {
                var decoder = (OpusDecoder)audioDecoder;
                var sink = new CollectingSink();
                Assert.Null(decoder.PacketHasLbrr(packets[5]));
                Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.Primary, packets[0]), sink));
                Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Input(DecodeMode.RecoverPreviousFromFec, packets[0]), sink));
                Assert.Equal(AudioRecoveryKind.ForwardErrorCorrection, sink.Frames[^1].RecoveryKind);
            }
        }
    }

    [Fact]
    public void ProvidersThatCannotInspectPackets_ReportUnknown()
    {
        IOpusDecoderProvider provider = new SilentProvider();

        Assert.Null(provider.PacketHasLbrr([0x08, 0x01, 0x02]));
    }

    private static LibOpusOptions Options(bool fec) => new()
    {
        LibraryPath = LibOpusLocator.Path,
        ExpectedPacketLossPercent = fec ? 20 : 0
    };

    private static LibOpusCodecProviderFactory Create(bool fec)
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(Options(fec), out LibOpusCodecProviderFactory? factory, out string? error), error);
        return factory!;
    }

    private static EncodedAudioFormat WithFec(EncodedAudioFormat format) => new()
    {
        Encoding = format.Encoding,
        SampleRate = format.SampleRate,
        ChannelCount = format.ChannelCount,
        RtpClockRate = format.RtpClockRate,
        Parameters = new FecParameter()
    };

    private static AudioDecodeInput Input(DecodeMode mode, ReadOnlyMemory<byte> payload) => new()
    {
        Format = WithFec(Wideband),
        Duration = TimeSpan.FromMilliseconds(FrameMilliseconds),
        Mode = mode,
        Payload = payload,
        InBandFecNegotiated = mode == DecodeMode.RecoverPreviousFromFec
    };

    // A voiced, speech-like signal (harmonics of a gliding pitch under two formant-like peaks), which
    // the encoder codes with SILK, the layer that carries LBRR.
    private static List<byte[]> Encode(LibOpusCodecProviderFactory factory, EncodedAudioFormat format, int frames)
    {
        var input = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = format.SampleRate, ChannelCount = format.ChannelCount };
        Assert.True(factory.TryCreateEncoderProvider(input, format, new OpusCodecOptions(), new AudioEncodingOptions { Bitrate = 24_000 }, out IOpusEncoderProvider encoder));
        using (encoder)
        {
            int samples = format.SampleRate * FrameMilliseconds / 1000;
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            byte[] packet = new byte[4000];
            var packets = new List<byte[]>();
            double phase = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                for (int i = 0; i < samples; i++)
                {
                    double t = ((frame * samples) + i) / (double)format.SampleRate;
                    double pitch = 140 + (40 * Math.Sin(2 * Math.PI * 0.7 * t));
                    phase += 2 * Math.PI * pitch / format.SampleRate;
                    double value = 0;
                    for (int h = 1; h <= 20 && h * pitch < format.SampleRate / 2.0; h++)
                    {
                        double f = h * pitch;
                        double formants = (1 / (1 + Math.Pow((f - 700) / 150, 2))) + (0.5 / (1 + Math.Pow((f - 1200) / 200, 2)));
                        value += formants * Math.Sin(h * phase);
                    }

                    short sample = (short)Math.Clamp(value * 6000, short.MinValue, short.MaxValue);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), sample);
                    }
                }

                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(pcm, samples, packet, out int written));
                packets.Add(packet.AsSpan(0, written).ToArray());
            }

            return packets;
        }
    }

    private sealed class FecParameter : IEncodedAudioFormatParameters
    {
        public bool TryGet(EncodedAudioParameter parameter, out EncodedAudioFormatParameter value)
        {
            value = new EncodedAudioFormatParameter { Parameter = parameter, BooleanValue = parameter == EncodedAudioParameter.OpusUseInBandFec };
            return parameter == EncodedAudioParameter.OpusUseInBandFec;
        }
    }

    private sealed class CollectingSink : IAudioFrameSink
    {
        public List<AudioFrame> Frames { get; } = [];

        public bool TryWrite(in AudioFrame frame)
        {
            Frames.Add(new AudioFrame
            {
                Data = frame.Data.ToArray(),
                Format = frame.Format,
                SamplesPerChannel = frame.SamplesPerChannel,
                RecoveryKind = frame.RecoveryKind
            });
            return true;
        }
    }

    private sealed class SilentProvider : IOpusDecoderProvider
    {
        public AudioFormat OutputFormat => new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };

        public AudioCodecStatus Decode(ReadOnlySpan<byte> payload, DecodeMode mode, TimeSpan duration, bool inBandFecNegotiated, Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return AudioCodecStatus.Success;
        }

        public void Dispose()
        {
        }
    }
}
