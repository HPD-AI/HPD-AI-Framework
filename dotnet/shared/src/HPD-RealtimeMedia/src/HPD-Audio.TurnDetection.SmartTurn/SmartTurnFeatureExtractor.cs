#nullable enable

using System.Numerics;

namespace HPD.Audio.TurnDetection.SmartTurn;

/// <summary>
/// The Smart Turn v3 model input: Whisper log-mel features of the last 8 s of 16 kHz audio.
/// </summary>
/// <remarks>
/// <para>
/// This reproduces what Smart Turn v3's reference inference (pipecat-ai/smart-turn
/// <c>inference.py</c>, and pipecat's <c>LocalSmartTurnAnalyzerV3</c>) does with
/// <c>WhisperFeatureExtractor(chunk_length=8)</c> called with <c>padding="max_length"</c>,
/// <c>max_length=128000</c>, <c>truncation=True</c> and <c>do_normalize=True</c>:
/// </para>
/// <list type="number">
/// <item>Keep the last 128 000 samples (8 s); shorter audio gets zeros in front, so the end of the speech is
/// always the end of the window (<c>audio_utils.truncate_audio_to_last_n_seconds</c>).</item>
/// <item>Normalize all 128 000 samples, the zeros included, to zero mean and unit variance:
/// (x - mean) / sqrt(var + 1e-7).</item>
/// <item>Short-time Fourier transform: reflect-pad 200 samples on each side, 400-sample frames every
/// 160 samples, periodic Hann window, power spectrum of 201 bins; 801 frames, the last dropped.</item>
/// <item>80 mel bands, Slaney scale and Slaney area normalization, 0 to 8000 Hz (librosa's
/// <c>mel(sr=16000, n_fft=400, n_mels=80)</c>).</item>
/// <item>log10 with a floor of 1e-10, clamped to (max - 8), then (x + 4) / 4.</item>
/// </list>
/// <para>
/// The output is <c>[80, 800]</c> row-major (band, then frame), the model's <c>input_features</c>
/// tensor <c>[1, 80, 800]</c> without the batch dimension.
/// </para>
/// <para>
/// Checked against pipecat-ai/smart-turn <c>inference.py</c> and <c>audio_utils.py</c> and the v3.2 model's
/// tensor contract.
/// </para>
/// <para>An instance reuses its buffers and is not thread-safe.</para>
/// </remarks>
internal sealed class SmartTurnFeatureExtractor
{
    internal const int SampleRate = 16_000;
    internal const int Samples = 8 * SampleRate;
    internal const int FftLength = 400;
    internal const int HopLength = 160;
    internal const int MelBands = 80;
    internal const int Frames = Samples / HopLength;
    internal const int FeatureLength = MelBands * Frames;

    private const int Bins = (FftLength / 2) + 1;
    private const int CenterPad = FftLength / 2;
    private static readonly int[] Factors = [5, 5, 2, 2, 2, 2];

    private readonly double[] window = new double[FftLength];
    private readonly double[][] melFilters = new double[MelBands][];
    private readonly int[] melFirstBin = new int[MelBands];
    private readonly Complex[] twiddles = new Complex[FftLength];
    private readonly double[] padded = new double[Samples + (2 * CenterPad)];
    private readonly Complex[] fftInput = new Complex[FftLength];
    private readonly Complex[] fftOutput = new Complex[FftLength];
    private readonly Complex[] butterfly = new Complex[5];
    private readonly double[] power = new double[Bins];

    internal SmartTurnFeatureExtractor()
    {
        for (int n = 0; n < FftLength; n++)
        {
            window[n] = 0.5 - (0.5 * Math.Cos(2 * Math.PI * n / FftLength));
            twiddles[n] = Complex.FromPolarCoordinates(1, -2 * Math.PI * n / FftLength);
        }

        BuildMelFilters();
    }

    /// <summary>Computes the features of the last 8 s of <paramref name="audio"/>.</summary>
    /// <param name="audio">16 kHz mono samples; any length, only the last 128 000 are read.</param>
    /// <param name="features">Receives <see cref="FeatureLength"/> values, band-major.</param>
    internal void Extract(ReadOnlySpan<float> audio, Span<float> features)
    {
        if (features.Length != FeatureLength)
        {
            throw new ArgumentException($"The features need {FeatureLength} values.", nameof(features));
        }

        if (audio.Length > Samples)
        {
            audio = audio[^Samples..];
        }

        Span<double> wave = padded.AsSpan(CenterPad, Samples);
        wave.Clear();
        // Zeros in front of short audio, then the whole window normalized, as the reference does.
        int offset = Samples - audio.Length;
        double mean = 0;
        for (int index = 0; index < audio.Length; index++)
        {
            mean += audio[index];
        }

        mean /= Samples;
        double variance = mean * mean * offset;
        for (int index = 0; index < audio.Length; index++)
        {
            double centred = audio[index] - mean;
            variance += centred * centred;
        }

        variance /= Samples;
        double scale = 1 / Math.Sqrt(variance + 1e-7);
        for (int index = 0; index < offset; index++)
        {
            wave[index] = -mean * scale;
        }

        for (int index = 0; index < audio.Length; index++)
        {
            wave[offset + index] = (audio[index] - mean) * scale;
        }

        // numpy's "reflect" padding: the edge sample is not repeated.
        for (int index = 0; index < CenterPad; index++)
        {
            padded[index] = padded[(2 * CenterPad) - index];
            padded[CenterPad + Samples + index] = padded[CenterPad + Samples - 2 - index];
        }

        double maximum = double.NegativeInfinity;
        for (int frame = 0; frame < Frames; frame++)
        {
            int start = frame * HopLength;
            for (int n = 0; n < FftLength; n++)
            {
                fftInput[n] = new Complex(padded[start + n] * window[n], 0);
            }

            Fft(FftLength, 0, 1, 0, 0);
            for (int bin = 0; bin < Bins; bin++)
            {
                Complex value = fftOutput[bin];
                power[bin] = (value.Real * value.Real) + (value.Imaginary * value.Imaginary);
            }

            for (int band = 0; band < MelBands; band++)
            {
                double[] filter = melFilters[band];
                int first = melFirstBin[band];
                double energy = 0;
                for (int index = 0; index < filter.Length; index++)
                {
                    energy += filter[index] * power[first + index];
                }

                double logEnergy = Math.Log10(Math.Max(energy, 1e-10));
                features[(band * Frames) + frame] = (float)logEnergy;
                maximum = Math.Max(maximum, logEnergy);
            }
        }

        float floor = (float)(maximum - 8.0);
        for (int index = 0; index < features.Length; index++)
        {
            features[index] = (Math.Max(features[index], floor) + 4f) / 4f;
        }
    }

    /// <summary>The forward DFT of 400 points, for tests against a direct sum.</summary>
    internal void Transform(ReadOnlySpan<Complex> input, Span<Complex> output)
    {
        input.CopyTo(fftInput);
        Fft(FftLength, 0, 1, 0, 0);
        fftOutput.CopyTo(output);
    }

    internal static double HertzToMel(double hertz) =>
        hertz < 1000 ? 3 * hertz / 200 : 15 + (Math.Log(hertz / 1000) * 27 / Math.Log(6.4));

    internal static double MelToHertz(double mel) =>
        mel < 15 ? 200 * mel / 3 : 1000 * Math.Exp((mel - 15) * Math.Log(6.4) / 27);

    // Mixed-radix decimation in time over 400 = 5 * 5 * 2 * 2 * 2 * 2.
    private void Fft(int length, int inputOffset, int stride, int outputOffset, int level)
    {
        if (length == 1)
        {
            fftOutput[outputOffset] = fftInput[inputOffset];
            return;
        }

        int radix = Factors[level];
        int span = length / radix;
        for (int q = 0; q < radix; q++)
        {
            Fft(span, inputOffset + (q * stride), stride * radix, outputOffset + (q * span), level + 1);
        }

        int step = FftLength / length;
        for (int k = 0; k < span; k++)
        {
            for (int q = 0; q < radix; q++)
            {
                butterfly[q] = fftOutput[outputOffset + (q * span) + k];
            }

            for (int s = 0; s < radix; s++)
            {
                int index = k + (s * span);
                Complex sum = butterfly[0];
                for (int q = 1; q < radix; q++)
                {
                    sum += butterfly[q] * twiddles[q * index * step % FftLength];
                }

                fftOutput[outputOffset + index] = sum;
            }
        }
    }

    private void BuildMelFilters()
    {
        double melMax = HertzToMel(SampleRate / 2.0);
        var edges = new double[MelBands + 2];
        for (int index = 0; index < edges.Length; index++)
        {
            edges[index] = MelToHertz(melMax * index / (MelBands + 1));
        }

        for (int band = 0; band < MelBands; band++)
        {
            double lower = edges[band];
            double centre = edges[band + 1];
            double upper = edges[band + 2];
            double norm = 2 / (upper - lower);
            var weights = new double[Bins];
            int first = -1;
            int last = -1;
            for (int bin = 0; bin < Bins; bin++)
            {
                double hertz = bin * (double)SampleRate / FftLength;
                double weight = Math.Max(0, Math.Min((hertz - lower) / (centre - lower), (upper - hertz) / (upper - centre)));
                if (weight > 0)
                {
                    weights[bin] = weight * norm;
                    first = first < 0 ? bin : first;
                    last = bin;
                }
            }

            melFirstBin[band] = Math.Max(first, 0);
            melFilters[band] = first < 0 ? [] : weights[first..(last + 1)];
        }
    }
}
