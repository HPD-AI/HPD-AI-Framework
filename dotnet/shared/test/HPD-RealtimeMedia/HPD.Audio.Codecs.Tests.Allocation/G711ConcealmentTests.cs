#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Tests.Allocation;

public sealed class G711ConcealmentTests
{
    private const int Rate = 8000;
    private const int FrameSamples = 160;
    private const int LostFrame = 10;

    [Theory]
    [InlineData(AudioEncoding.Pcmu)]
    [InlineData(AudioEncoding.Pcma)]
    public void OneLostFrame_InAVowel_ContinuesTheWaveform(AudioEncoding encoding)
    {
        EncodedAudioFormat format = Format(encoding);
        short[] vowel = Vowel(FrameSamples * 14);
        byte[] encoded = Encode(vowel, encoding);
        short[] reference = DecodeAll(encoded, encoding);

        var decoder = new G711Decoder(format);
        var sink = new CollectingSink();
        for (int frame = 0; frame < 14; frame++)
        {
            ReadOnlySpan<byte> payload = encoded.AsSpan(frame * FrameSamples, FrameSamples);
            DecodeMode mode = frame == LostFrame ? DecodeMode.ConcealLoss : DecodeMode.Primary;
            AudioCodecStatus status = decoder.Decode(
                new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), mode, mode == DecodeMode.Primary ? payload : []),
                sink);
            Assert.Equal(AudioCodecStatus.Success, status);
        }

        short[] output = sink.Samples.ToArray();
        Assert.Equal(reference.Length, output.Length);
        Assert.Equal(AudioRecoveryKind.PacketLossConcealment, sink.Recovery[LostFrame]);
        Assert.All(sink.Recovery.Where((_, index) => index != LostFrame), kind => Assert.Equal(AudioRecoveryKind.None, kind));

        int start = LostFrame * FrameSamples;
        ReadOnlySpan<short> concealed = output.AsSpan(start, FrameSamples);
        ReadOnlySpan<short> expected = reference.AsSpan(start, FrameSamples);

        Assert.True(LongestQuietRun(concealed, 8) <= 2, "The concealed frame has a run of near-zero samples.");
        double rmsRatio = Rms(concealed) / Rms(expected);
        Assert.InRange(rmsRatio, 0.7, 1.3);

        int naturalStep = LargestStep(reference);
        int concealedStep = LargestStep(output.AsSpan(start - 1, FrameSamples + FrameSamples + 2));
        Assert.True(concealedStep <= 1.5 * naturalStep, $"Largest step {concealedStep} against a natural {naturalStep}.");

        double signal = 0;
        double error = 0;
        for (int i = 0; i < FrameSamples; i++)
        {
            signal += (double)expected[i] * expected[i];
            error += (double)(expected[i] - concealed[i]) * (expected[i] - concealed[i]);
        }

        double snr = 10 * Math.Log10(signal / error);
        Assert.True(snr >= 15, $"Concealment SNR {snr:F1} dB.");
    }

    [Theory]
    [InlineData(AudioEncoding.Pcmu)]
    [InlineData(AudioEncoding.Pcma)]
    public void LongErasure_FadesOverFiftyMillisecondsToSilenceAt60(AudioEncoding encoding)
    {
        EncodedAudioFormat format = Format(encoding);
        var decoder = new G711Decoder(format);
        var sink = new CollectingSink();
        DecodeHistory(decoder, format, encoding, sink, frames: 10);
        sink.Samples.Clear();

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Conceal(format, 20), sink));
        }

        short[] concealed = sink.Samples.ToArray();
        Assert.Equal(640, concealed.Length);
        Assert.All(concealed.Skip(480), sample => Assert.Equal(0, sample));
        Assert.Contains(concealed.Take(470), sample => Math.Abs(sample) > 100);

        // Against the uninterrupted vowel, so the vowel's own level over a partial period cancels out.
        short[] continuation = DecodeAll(Encode(Vowel(FrameSamples * 14), encoding), encoding).AsSpan(FrameSamples * 10).ToArray();
        double first = Rms(concealed.AsSpan(0, 80)) / Rms(continuation.AsSpan(0, 80));
        double second = Rms(concealed.AsSpan(80, 80)) / Rms(continuation.AsSpan(80, 80));
        Assert.InRange(second / first, 0.8, 0.95);
    }

    [Theory]
    [InlineData(10, 32)]
    [InlineData(20, 64)]
    [InlineData(40, 80)]
    public void FirstGoodFrame_CrossfadesForFourMillisecondsPerTenErased(int erasedMilliseconds, int crossfadeSamples)
    {
        EncodedAudioFormat format = Format(AudioEncoding.Pcmu);
        var decoder = new G711Decoder(format);
        var sink = new CollectingSink();
        DecodeHistory(decoder, format, AudioEncoding.Pcmu, sink, frames: 10);
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Conceal(format, erasedMilliseconds), sink));
        sink.Samples.Clear();

        // The good frame is silence, so whatever is not zero came from the synthetic signal.
        byte[] silence = Encode(new short[FrameSamples], AudioEncoding.Pcmu);
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, silence), sink));

        short[] recovered = sink.Samples.ToArray();
        Assert.All(recovered.Skip(crossfadeSamples), sample => Assert.Equal(0, sample));
        Assert.Contains(recovered.Take(crossfadeSamples).Skip(crossfadeSamples - 8), sample => sample != 0);
    }

    [Theory]
    [InlineData(AudioEncoding.Pcmu)]
    [InlineData(AudioEncoding.Pcma)]
    public void SilentHistory_ConcealsWithSilence(AudioEncoding encoding)
    {
        EncodedAudioFormat format = Format(encoding);
        var decoder = new G711Decoder(format);
        var sink = new CollectingSink();
        byte[] silence = Encode(new short[FrameSamples], encoding);
        for (int i = 0; i < 5; i++)
        {
            _ = decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, silence), sink);
        }

        sink.Samples.Clear();
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Conceal(format, 20), sink));
        Assert.Equal(FrameSamples, sink.Samples.Count);
        Assert.All(sink.Samples, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void Decoder_DeclaresConcealmentAndRejectsNonPositiveConcealDuration()
    {
        var decoder = new G711Decoder(Format(AudioEncoding.Pcmu));
        Assert.Equal(AudioDecoderCapabilities.ConcealLoss, decoder.Capabilities);
        Assert.Equal(AudioCodecStatus.InvalidInput, decoder.Decode(Conceal(Format(AudioEncoding.Pcmu), 0), new CollectingSink()));
        Assert.Equal(AudioDecoderCapabilities.None, new G711Decoder(Format(AudioEncoding.Pcmu) with { ChannelCount = 3 }).Capabilities);
    }

    [Fact]
    public void RetainedDecode_ConcealsToo()
    {
        EncodedAudioFormat format = Format(AudioEncoding.Pcmu);
        var decoder = new G711Decoder(format);
        var sink = new RetainedSink();
        byte[] payload = Encode(Vowel(FrameSamples), AudioEncoding.Pcmu);
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInput { Format = format, Duration = TimeSpan.FromMilliseconds(20), Mode = DecodeMode.Primary, Payload = payload }, sink));
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(new AudioDecodeInput { Format = format, Duration = TimeSpan.FromMilliseconds(20), Mode = DecodeMode.ConcealLoss }, sink));

        Assert.Equal(FrameSamples, sink.Last.SamplesPerChannel);
        Assert.Equal(AudioRecoveryKind.PacketLossConcealment, sink.Last.RecoveryKind);
    }

    [Fact]
    public void ConcealAndRecover_DoNotAllocateAfterWarmup()
    {
        EncodedAudioFormat format = Format(AudioEncoding.Pcma);
        var decoder = new G711Decoder(format);
        var sink = new CountingSink();
        byte[] payload = Encode(Vowel(FrameSamples), AudioEncoding.Pcma);
        for (int i = 0; i < 200; i++)
        {
            RunCycle();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            RunCycle();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void RunCycle()
        {
            _ = decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, payload), sink);
            _ = decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.ConcealLoss, []), sink);
        }
    }

    [Fact]
    public void Concealer_StereoConcealsEachChannelWithTheSharedPitch()
    {
        var concealer = new PcmLossConcealer(16000, 2);
        short[] left = Vowel(1600, 16000);
        short[] stereo = new short[left.Length * 2];
        for (int i = 0; i < left.Length; i++)
        {
            stereo[2 * i] = left[i];
            stereo[(2 * i) + 1] = (short)(-left[i] / 2);
        }

        concealer.ApplyGood(stereo);
        short[] concealed = new short[320 * 2];
        concealer.Conceal(concealed);

        Assert.True(concealer.IsConcealing);
        for (int i = 0; i < 320; i++)
        {
            Assert.InRange(concealed[(2 * i) + 1], (-concealed[2 * i] / 2) - 2, (-concealed[2 * i] / 2) + 2);
        }

        Assert.Throws<ArgumentException>(() => concealer.Conceal(new short[3]));
        concealer.Reset();
        Assert.False(concealer.IsConcealing);
    }

    private static void DecodeHistory(G711Decoder decoder, EncodedAudioFormat format, AudioEncoding encoding, IAudioFrameViewSink sink, int frames)
    {
        byte[] encoded = Encode(Vowel(FrameSamples * frames), encoding);
        for (int frame = 0; frame < frames; frame++)
        {
            Assert.Equal(
                AudioCodecStatus.Success,
                decoder.Decode(new AudioDecodeInputView(format, TimeSpan.FromMilliseconds(20), DecodeMode.Primary, encoded.AsSpan(frame * FrameSamples, FrameSamples)), sink));
        }
    }

    private static AudioDecodeInputView Conceal(EncodedAudioFormat format, int milliseconds) =>
        new(format, TimeSpan.FromMilliseconds(milliseconds), DecodeMode.ConcealLoss, []);

    private static EncodedAudioFormat Format(AudioEncoding encoding) => new()
    {
        Encoding = encoding,
        SampleRate = Rate,
        ChannelCount = 1,
        RtpClockRate = Rate
    };

    /// <summary>A synthetic /a/ vowel: f0 160 Hz with harmonics shaped by formants at 700 and 1200 Hz.</summary>
    internal static short[] Vowel(int samples, int sampleRate = Rate)
    {
        short[] vowel = new short[samples];
        const double F0 = 160;
        int harmonics = (int)(Math.Min(3400, (sampleRate / 2) - 200) / F0);
        for (int n = 0; n < samples; n++)
        {
            double value = 0;
            for (int k = 1; k <= harmonics; k++)
            {
                double frequency = k * F0;
                double envelope = Formant(frequency, 700, 130) + (0.6 * Formant(frequency, 1200, 150)) + (0.15 * Formant(frequency, 2600, 200));
                value += envelope * Math.Sin((2 * Math.PI * frequency * n / sampleRate) + (0.7 * k));
            }

            vowel[n] = (short)Math.Clamp(value * 3500, short.MinValue, short.MaxValue);
        }

        return vowel;
    }

    private static double Formant(double frequency, double center, double bandwidth) =>
        1 / (1 + Math.Pow((frequency - center) / bandwidth, 2));

    private static byte[] Encode(short[] samples, AudioEncoding encoding)
    {
        byte[] encoded = new byte[samples.Length];
        Assert.Equal(AudioCodecStatus.Success, G711Codec.Encode(MemoryMarshal.AsBytes(samples.AsSpan()), encoding, encoded, out _));
        return encoded;
    }

    private static short[] DecodeAll(byte[] encoded, AudioEncoding encoding)
    {
        short[] decoded = new short[encoded.Length];
        Assert.Equal(AudioCodecStatus.Success, G711Codec.Decode(encoded, encoding, MemoryMarshal.AsBytes(decoded.AsSpan()), out _));
        return decoded;
    }

    private static int LongestQuietRun(ReadOnlySpan<short> samples, int threshold)
    {
        int longest = 0;
        int run = 0;
        foreach (short sample in samples)
        {
            run = Math.Abs((int)sample) < threshold ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private static int LargestStep(ReadOnlySpan<short> samples)
    {
        int largest = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            largest = Math.Max(largest, Math.Abs(samples[i] - samples[i - 1]));
        }

        return largest;
    }

    private static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }

    private sealed class CollectingSink : IAudioFrameViewSink
    {
        public List<short> Samples { get; } = [];

        public List<AudioRecoveryKind> Recovery { get; } = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            Samples.AddRange(MemoryMarshal.Cast<byte, short>(frame.Data).ToArray());
            Recovery.Add(frame.RecoveryKind);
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

    private sealed class RetainedSink : IAudioFrameSink
    {
        public AudioFrame Last { get; private set; }

        public bool TryWrite(in AudioFrame frame)
        {
            Last = frame;
            return true;
        }
    }
}
