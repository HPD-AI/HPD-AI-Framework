#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Tests.Allocation;

public sealed class L16CodecTests
{
    [Fact]
    public void Codec_WritesNetworkAndLittleEndianByteOrder()
    {
        byte[] pcm = [0x02, 0x01, 0xFE, 0xFF]; // 0x0102 and -2, little-endian
        byte[] destination = new byte[4];

        Assert.Equal(AudioCodecStatus.Success, L16Codec.Encode(pcm, AudioEncoding.L16, destination, out int written));
        Assert.Equal(4, written);
        Assert.Equal(new byte[] { 0x01, 0x02, 0xFF, 0xFE }, destination);

        Assert.Equal(AudioCodecStatus.Success, L16Codec.Encode(pcm, AudioEncoding.L16LittleEndian, destination, out _));
        Assert.Equal(new byte[] { 0x02, 0x01, 0xFE, 0xFF }, destination);

        Assert.Equal(AudioCodecStatus.Success, L16Codec.Decode([0x01, 0x02, 0xFF, 0xFE], AudioEncoding.L16, destination, out _));
        Assert.Equal(pcm, destination);
    }

    [Fact]
    public void Codec_ReturnsStatusForBadInput()
    {
        Assert.Equal(AudioCodecStatus.InvalidInput, L16Codec.Decode([0x01, 0x02, 0x03], AudioEncoding.L16, new byte[4], out int oddBytes));
        Assert.Equal(0, oddBytes);
        Assert.Equal(AudioCodecStatus.DestinationTooSmall, L16Codec.Encode(new byte[4], AudioEncoding.L16, new byte[2], out _));
        Assert.Equal(AudioCodecStatus.UnsupportedFormat, L16Codec.Encode(new byte[4], AudioEncoding.Pcmu, new byte[4], out _));
        Assert.True(L16Codec.IsSupportedEncoding(AudioEncoding.L16LittleEndian));
        Assert.False(L16Codec.IsSupportedEncoding(AudioEncoding.Opus));
    }

    [Theory]
    [InlineData(AudioEncoding.L16, 16000, 1)]
    [InlineData(AudioEncoding.L16LittleEndian, 8000, 1)]
    [InlineData(AudioEncoding.L16, 48000, 2)]
    [InlineData(AudioEncoding.L16LittleEndian, 44100, 2)]
    public void EncoderAndDecoder_RoundTripExactly(AudioEncoding encoding, int rate, int channels)
    {
        (AudioFormat pcmFormat, EncodedAudioFormat format) = Formats(encoding, rate, channels);
        var factory = new L16CodecFactory();
        Assert.True(factory.TryCreateEncoder(pcmFormat, format, new AudioEncodingOptions(), out IAudioEncoder encoder));
        Assert.True(factory.TryCreateDecoder(format, out IAudioDecoder decoder));
        int samples = rate / 50;
        byte[] pcm = MemoryMarshal.AsBytes(Ramp(samples * channels).AsSpan()).ToArray();
        var decoded = new List<byte>();
        var encodedSink = new DecodingSink((IRealtimeAudioDecoder)decoder, decoded);

        Assert.Equal(AudioCodecStatus.Success, ((IRealtimeAudioEncoder)encoder).Encode(new AudioFrameView(pcm, pcmFormat, samples), encodedSink));

        Assert.Equal(pcm, decoded.ToArray());
        Assert.InRange(encodedSink.TotalDuration.Ticks, TimeSpan.FromMilliseconds(20).Ticks - 2, TimeSpan.FromMilliseconds(20).Ticks + 2);
    }

    [Theory]
    [InlineData(48000, 1, 2, 960)]
    [InlineData(48000, 2, 4, 960)]
    [InlineData(16000, 1, 1, 640)]
    [InlineData(44100, 2, 3, 1176)]
    public void Encoder_SplitsFramesLargerThanThePayloadLimit(int rate, int channels, int units, int unitBytes)
    {
        (AudioFormat pcmFormat, EncodedAudioFormat format) = Formats(AudioEncoding.L16, rate, channels);
        var encoder = new L16Encoder(pcmFormat, format);
        int samples = rate / 50;
        var sink = new RecordingEncodedSink(format.SampleRate);

        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(new byte[samples * channels * 2], pcmFormat, samples), sink));

        Assert.Equal(units, sink.Sizes.Count);
        Assert.All(sink.Sizes, size => Assert.Equal(unitBytes, size));
        Assert.All(sink.Durations, duration => Assert.Equal(samples / units, (int)Math.Round(duration.TotalSeconds * rate)));
        Assert.Equal(samples, sink.TotalSamples);
    }

    [Fact]
    public void RetainedEncoder_SplitsAndSwaps()
    {
        (AudioFormat pcmFormat, EncodedAudioFormat format) = Formats(AudioEncoding.L16, 48000, 1);
        var encoder = new L16Encoder(pcmFormat, format);
        short[] samples = Ramp(960);
        var sink = new RetainedEncodedSink();

        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrame { Data = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(), Format = pcmFormat, SamplesPerChannel = 960 }, sink));

        Assert.Equal(2, sink.Frames.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(10), sink.Frames[0].Duration);
        Assert.Equal((byte)(samples[480] >> 8), sink.Frames[1].Data[0]);
        Assert.Equal((byte)samples[480], sink.Frames[1].Data[1]);
    }

    [Fact]
    public void Decoder_RejectsPayloadsThatAreNotWholeSampleFrames()
    {
        (_, EncodedAudioFormat format) = Formats(AudioEncoding.L16, 16000, 2);
        var decoder = new L16Decoder(format);
        var sink = new CountingSink();

        Assert.Equal(AudioCodecStatus.InvalidInput, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, new byte[6]), sink));
        Assert.Equal(AudioCodecStatus.InvalidInput, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.RecoverPreviousFromFec, new byte[8]), sink));
        Assert.Equal(AudioCodecStatus.UnsupportedFormat, decoder.Decode(new AudioDecodeInputView(format with { SampleRate = 8000 }, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, new byte[8]), sink));
        Assert.Equal(0, sink.Count);
        Assert.Equal(AudioDecoderCapabilities.ConcealLoss, decoder.Capabilities);
    }

    [Fact]
    public void Decoder_ConcealsLossAndCrossfadesOnRecovery()
    {
        (_, EncodedAudioFormat format) = Formats(AudioEncoding.L16LittleEndian, 8000, 1);
        var decoder = new L16Decoder(format);
        var sink = new CollectingSink();
        byte[] vowel = MemoryMarshal.AsBytes(G711ConcealmentTests.Vowel(1600).AsSpan()).ToArray();
        for (int frame = 0; frame < 10; frame++)
        {
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, vowel.AsSpan(frame * 320, 320)), sink));
        }

        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.ConcealLoss, []), sink));
        Assert.Equal(AudioRecoveryKind.PacketLossConcealment, sink.LastRecovery);
        Assert.Equal(160, sink.LastSamples.Length);
        Assert.True(sink.LastSamples.Count(sample => Math.Abs(sample) > 100) > 100);

        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, new byte[320]), sink));
        Assert.Contains(sink.LastSamples.Take(64), sample => sample != 0);
        Assert.All(sink.LastSamples.Skip(64), sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void FactoryAndConstructors_RejectUnusableFormats()
    {
        var factory = new L16CodecFactory();
        (AudioFormat pcmFormat, EncodedAudioFormat format) = Formats(AudioEncoding.L16, 16000, 1);

        Assert.False(factory.TryCreateDecoder(format with { ChannelCount = 3 }, out _));
        Assert.False(factory.TryCreateDecoder(format with { Encoding = AudioEncoding.Pcmu }, out _));
        Assert.False(factory.TryCreateDecoder(format with { RtpClockRate = 8000 }, out _));
        Assert.False(factory.TryCreateEncoder(pcmFormat, format with { SampleRate = 8000, RtpClockRate = 8000 }, new AudioEncodingOptions(), out _));
        Assert.Throws<ArgumentException>(() => new L16Decoder(format with { SampleRate = 4000, RtpClockRate = 4000 }));
        Assert.Throws<ArgumentException>(() => new L16Encoder(pcmFormat with { ChannelCount = 2 }, format));
        Assert.Throws<ArgumentOutOfRangeException>(() => new L16Encoder(pcmFormat, format, maxPayloadBytes: 1));
    }

    [Theory]
    [InlineData(AudioEncoding.L16)]
    [InlineData(AudioEncoding.L16LittleEndian)]
    public void RealtimeEncodeDecode_DoesNotAllocateAfterWarmup(AudioEncoding encoding)
    {
        (AudioFormat pcmFormat, EncodedAudioFormat format) = Formats(encoding, 48000, 2);
        var encoder = new L16Encoder(pcmFormat, format);
        var decoder = new L16Decoder(format);
        var sink = new DecodingSink(decoder, null);
        byte[] pcm = MemoryMarshal.AsBytes(Ramp(1920).AsSpan()).ToArray();
        var frame = new AudioFrameView(pcm, pcmFormat, 960);
        for (int i = 0; i < 200; i++)
        {
            Assert.Equal(AudioCodecStatus.Success, encoder.Encode(frame, sink));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = encoder.Encode(frame, sink);
            _ = decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(10), DecodeMode.ConcealLoss, []), sink.Inner);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static (AudioFormat Pcm, EncodedAudioFormat Encoded) Formats(AudioEncoding encoding, int rate, int channels) =>
        (new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = rate, ChannelCount = channels },
         new EncodedAudioFormat { Encoding = encoding, SampleRate = rate, ChannelCount = channels, RtpClockRate = rate });

    private static short[] Ramp(int samples)
    {
        short[] ramp = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            ramp[i] = (short)((i * 977) - 30000);
        }

        return ramp;
    }

    private sealed class DecodingSink(IRealtimeAudioDecoder decoder, List<byte>? decoded) : IEncodedAudioFrameViewSink
    {
        public IAudioFrameViewSink Inner { get; } = new AppendingSink(decoded);

        public TimeSpan TotalDuration { get; private set; }

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            TotalDuration += frame.Duration;
            var input = new AudioDecodeInputView(frame.Format, frame.Duration, DecodeMode.Primary, frame.Data);
            return decoder.Decode(input, Inner) == AudioCodecStatus.Success;
        }

        private sealed class AppendingSink(List<byte>? decoded) : IAudioFrameViewSink
        {
            public bool TryWrite(in AudioFrameView frame)
            {
                if (decoded is not null)
                {
                    foreach (byte value in frame.Data)
                    {
                        decoded.Add(value);
                    }
                }

                return true;
            }
        }
    }

    private sealed class RecordingEncodedSink(int sampleRate) : IEncodedAudioFrameViewSink
    {
        public List<int> Sizes { get; } = [];

        public List<TimeSpan> Durations { get; } = [];

        public int TotalSamples { get; private set; }

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            Sizes.Add(frame.Data.Length);
            Durations.Add(frame.Duration);
            TotalSamples += (int)Math.Round(frame.Duration.TotalSeconds * sampleRate);
            return true;
        }
    }

    private sealed class RetainedEncodedSink : IEncodedAudioFrameSink
    {
        public List<(TimeSpan Duration, byte[] Data)> Frames { get; } = [];

        public bool TryWrite(in EncodedAudioFrame frame)
        {
            Frames.Add((frame.Duration, frame.Data.ToArray()));
            return true;
        }
    }

    private sealed class CountingSink : IAudioFrameViewSink
    {
        public int Count { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            Count++;
            return true;
        }
    }

    private sealed class CollectingSink : IAudioFrameViewSink
    {
        public short[] LastSamples { get; private set; } = [];

        public AudioRecoveryKind LastRecovery { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            LastSamples = MemoryMarshal.Cast<byte, short>(frame.Data).ToArray();
            LastRecovery = frame.RecoveryKind;
            return true;
        }
    }
}
