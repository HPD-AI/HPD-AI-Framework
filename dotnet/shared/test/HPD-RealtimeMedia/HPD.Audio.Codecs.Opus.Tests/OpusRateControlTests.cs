#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Opus.Tests;

/// <summary>
/// The Opus encoder's rate control (design section 6): <see cref="IAudioEncoderRateControl.SetBitrate"/> only stores the value, the thread that
/// encodes applies it before its next encode and only when it changed, the range is 6 kbit/s below 16 kHz and 12 kbit/s from 16 kHz up, and the
/// encoded size follows the rate.
/// </summary>
public sealed class OpusRateControlTests
{
    private static AudioFormat Pcm(int rate) => new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = rate, ChannelCount = 1 };

    private static EncodedAudioFormat Opus(int rate) => new() { Encoding = AudioEncoding.Opus, SampleRate = rate, ChannelCount = 1, RtpClockRate = rate };

    [Theory]
    [InlineData(8000, 6_000)]
    [InlineData(12000, 6_000)]
    [InlineData(16000, 12_000)]
    [InlineData(24000, 12_000)]
    [InlineData(48000, 12_000)]
    public void TheMinimum_IsSixKbitNarrowband_AndTwelveKbitFromSixteenKilohertz(int sampleRate, int minimum)
    {
        var encoder = new OpusEncoder(new RecordingProvider(Pcm(sampleRate), Opus(sampleRate), configured: 32_000));

        Assert.Equal(minimum, encoder.MinimumBitrate);
        Assert.Equal(32_000, encoder.MaximumBitrate);
        Assert.IsAssignableFrom<IAudioEncoderRateControl>(encoder);
    }

    [Fact]
    public void SetBitrate_OnlyStoresTheValue_TheEncodingThreadAppliesItBeforeTheNextEncode_OncePerChange()
    {
        var provider = new RecordingProvider(Pcm(48000), Opus(48000), configured: 32_000);
        var encoder = new OpusEncoder(provider);
        IAudioEncoderRateControl control = encoder;
        byte[] pcm = new byte[960 * 2];
        int encodingThread = Environment.CurrentManagedThreadId;

        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));
        Assert.Empty(provider.Applied);

        // Another thread asks; nothing reaches the provider until the next encode, and then it is the encoding thread that applies it.
        int callerThread = 0;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            control.SetBitrate(20_000);
            control.SetBitrate(20_000);
        });
        caller.Start();
        caller.Join();
        Assert.NotEqual(encodingThread, callerThread);
        Assert.Empty(provider.Applied);

        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));
        Assert.Equal([(20_000, encodingThread)], provider.Applied);

        control.SetBitrate(20_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));
        Assert.Single(provider.Applied);

        control.SetBitrate(32_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));
        Assert.Equal([(20_000, encodingThread), (32_000, encodingThread)], provider.Applied);
    }

    [Fact]
    public void SetBitrate_ClampsToTheMinimumAndTheMaximum()
    {
        var provider = new RecordingProvider(Pcm(16000), Opus(16000), configured: 24_000);
        var encoder = new OpusEncoder(provider);
        byte[] pcm = new byte[320 * 2];

        encoder.SetBitrate(1_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(16000), 320), new DiscardSink()));
        encoder.SetBitrate(500_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(16000), 320), new DiscardSink()));

        // Both requests are clamped into the range: 12 kbit/s from 16 kHz up, and the configured 24 kbit/s at most.
        Assert.Equal([(12_000, Environment.CurrentManagedThreadId), (24_000, Environment.CurrentManagedThreadId)], provider.Applied);
    }

    [Fact]
    public void ApplyingTheConfiguredRateAgain_IsNotAChange()
    {
        var provider = new RecordingProvider(Pcm(48000), Opus(48000), configured: 32_000);
        var encoder = new OpusEncoder(provider);
        byte[] pcm = new byte[960 * 2];

        encoder.SetBitrate(32_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));

        Assert.Empty(provider.Applied);
    }

    [Fact]
    public void AProviderThatCannotChangeItsRate_IgnoresSetBitrate()
    {
        var provider = new RecordingProvider(Pcm(48000), Opus(48000), configured: 0);
        var encoder = new OpusEncoder(provider);
        byte[] pcm = new byte[960 * 2];

        encoder.SetBitrate(20_000);
        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));

        Assert.Empty(provider.Applied);
    }

    [LibOpusFact]
    public void TheEncodedSizeFollowsTheRate_OverTwoSecondsOfFrames()
    {
        using LibOpusCodecProviderFactory libopus = Create();
        var factory = new OpusCodecFactory(libopus);
        Assert.True(factory.TryCreateEncoder(Pcm(48000), Opus(48000), new AudioEncodingOptions(), out IAudioEncoder created));
        var encoder = (OpusEncoder)created;
        byte[] noise = Noise(100 * 960);

        long high = EncodeTwoSeconds(encoder, noise);
        encoder.SetBitrate(16_000);
        long low = EncodeTwoSeconds(encoder, noise);
        encoder.SetBitrate(32_000);
        long high2 = EncodeTwoSeconds(encoder, noise);

        // Two seconds at a rate carry about rate/4 bytes. Measured on this noise: 7.6 kB at 32 kbit/s and 3.7 kB at 16 kbit/s, within a tenth.
        Assert.InRange(high, 32_000 / 4 * 0.8, 32_000 / 4 * 1.2);
        Assert.InRange(low, 16_000 / 4 * 0.8, 16_000 / 4 * 1.2);
        Assert.InRange(high2, 32_000 / 4 * 0.8, 32_000 / 4 * 1.2);
        Assert.True(high > low * 1.6, $"{high} bytes at 32 kbit/s against {low} at 16 kbit/s");
    }

    [LibOpusFact]
    public void LibopusIsAskedForTheRate_OnTheEncodingThread_BeforeTheNextEncode()
    {
        using LibOpusCodecProviderFactory libopus = Create();
        Assert.True(libopus.TryCreateEncoderProvider(Pcm(48000), Opus(48000), new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider provider));
        var encoder = new OpusEncoder(provider);
        byte[] pcm = Noise(960);

        encoder.SetBitrate(18_000);
        Assert.Equal(32_000, LibOpusCodecProviderFactory.GetEncoderSetting(provider, LibOpusNative.GetBitrateRequest));

        Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(pcm, Pcm(48000), 960), new DiscardSink()));

        Assert.Equal(18_000, LibOpusCodecProviderFactory.GetEncoderSetting(provider, LibOpusNative.GetBitrateRequest));
        provider.Dispose();
    }

    private static LibOpusCodecProviderFactory Create()
    {
        Assert.True(
            LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = LibOpusLocator.Path }, out LibOpusCodecProviderFactory? factory, out string? error),
            error);
        return factory!;
    }

    private static long EncodeTwoSeconds(OpusEncoder encoder, byte[] noise)
    {
        var sink = new SizeSink();
        for (int frame = 0; frame < 100; frame++)
        {
            Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrameView(noise.AsSpan(frame * 960 * 2, 960 * 2), encoder.InputFormat, 960), sink));
        }

        return sink.Bytes;
    }

    /// <summary>Broadband noise from a fixed generator: speech-like tones would let VBR stay far under the target.</summary>
    private static byte[] Noise(int samples)
    {
        byte[] pcm = new byte[samples * 2];
        uint state = 0x12345678;
        for (int i = 0; i < samples; i++)
        {
            state = (state * 1664525) + 1013904223;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)((int)(state >> 16) - 32768));
        }

        return pcm;
    }

    private sealed class DiscardSink : IEncodedAudioFrameViewSink
    {
        public bool TryWrite(in EncodedAudioFrameView frame) => true;
    }

    private sealed class SizeSink : IEncodedAudioFrameViewSink
    {
        public long Bytes { get; private set; }

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            Bytes += frame.Data.Length;
            return true;
        }
    }

    /// <summary>A provider that writes a one-byte packet and records each rate it is told to use, with the thread that applied it.</summary>
    private sealed class RecordingProvider(AudioFormat input, EncodedAudioFormat output, int configured) : IOpusEncoderProvider
    {
        private readonly object gate = new();
        private readonly List<(int Bitrate, int Thread)> applied = [];

        public AudioFormat InputFormat { get; } = input;

        public EncodedAudioFormat OutputFormat { get; } = output;

        public int ConfiguredBitrate { get; } = configured;

        public List<(int Bitrate, int Thread)> Applied
        {
            get
            {
                lock (gate)
                {
                    return [.. applied];
                }
            }
        }

        public AudioCodecStatus SetBitrate(int bitrate)
        {
            lock (gate)
            {
                applied.Add((bitrate, Environment.CurrentManagedThreadId));
            }

            return AudioCodecStatus.Success;
        }

        public AudioCodecStatus Encode(ReadOnlySpan<byte> pcm, int samplesPerChannel, Span<byte> destination, out int bytesWritten)
        {
            destination[0] = 0xFC;
            bytesWritten = 1;
            return AudioCodecStatus.Success;
        }

        public void Dispose()
        {
        }
    }
}
