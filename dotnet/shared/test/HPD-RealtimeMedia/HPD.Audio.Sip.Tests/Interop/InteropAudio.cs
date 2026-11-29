#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using HPD.Audio.Primitives;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>Records decoded inbound audio (mono 16-bit) for analysis; keeps the most recent <c>capacity</c> samples.</summary>
internal sealed class PcmRecorder(int capacitySeconds = 60) : IAudioFrameViewSink
{
    private readonly object gate = new();
    private readonly List<short> samples = [];
    private int sampleRate = 8000;

    public int SampleRate
    {
        get
        {
            lock (gate)
            {
                return sampleRate;
            }
        }
    }

    public bool TryWrite(in AudioFrameView frame)
    {
        ReadOnlySpan<byte> data = frame.Data;
        int channels = Math.Max(1, frame.Format.ChannelCount);
        lock (gate)
        {
            sampleRate = frame.Format.SampleRate;
            for (int offset = 0; offset + 1 < data.Length; offset += 2 * channels)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }

            int capacity = capacitySeconds * sampleRate;
            if (samples.Count > capacity)
            {
                samples.RemoveRange(0, samples.Count - capacity);
            }
        }

        return true;
    }

    public void Clear()
    {
        lock (gate)
        {
            samples.Clear();
        }
    }

    public short[] Snapshot()
    {
        lock (gate)
        {
            return [.. samples];
        }
    }

    /// <summary>Waits until the last 100 ms are dominated by <paramref name="frequency"/>.</summary>
    public async Task<bool> WaitForToneAsync(double frequency, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout && !cancellationToken.IsCancellationRequested)
        {
            short[] all = Snapshot();
            int rate = SampleRate;
            int window = rate / 10;
            if (all.Length >= window && ToneAnalysis.IsDominant(all.AsSpan(all.Length - window), rate, frequency))
            {
                return true;
            }

            await Task.Delay(20, CancellationToken.None);
        }

        return false;
    }
}

/// <summary>Tone generation and measurement for interop audio checks.</summary>
internal static class ToneAnalysis
{
    /// <summary>
    /// Writes a phase-continuous sine in 20 ms frames paced in real time until cancelled. Amplitude 8000 is about
    /// -9 dBm0, well inside the G.711 range.
    /// </summary>
    public static async Task SendToneAsync(IAudioSink sink, double frequency, CancellationToken cancellationToken, short amplitude = 8000)
    {
        AudioFormat format = sink.PreferredFormat ?? new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
        int samplesPerFrame = format.SampleRate / 50;
        long position = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                byte[] pcm = new byte[samplesPerFrame * 2 * format.ChannelCount];
                for (int i = 0; i < samplesPerFrame; i++)
                {
                    short value = (short)Math.Round(Math.Sin(2 * Math.PI * frequency * (position + i) / format.SampleRate) * amplitude);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                    }
                }

                position += samplesPerFrame;
                await sink.WriteAsync(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samplesPerFrame }, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>True when the frequency carries at least 100 times the energy of 440 Hz and 2 kHz probes and real level.</summary>
    public static bool IsDominant(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double target = Goertzel(samples, sampleRate, frequency);
        double rival = Math.Max(
            Goertzel(samples, sampleRate, frequency * 0.63),
            Goertzel(samples, sampleRate, frequency * 1.59));
        return target > 1e11 && target > 100 * Math.Max(rival, 1);
    }

    public static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    /// <summary>
    /// The signal-to-noise ratio of a window against the least-squares sinusoid at <paramref name="frequency"/> (plus
    /// DC): fitted power over residual power, in dB. Quantization, codec distortion, gaps, and glitches all count as
    /// noise. Returns the fitted amplitude too.
    /// </summary>
    public static (double SnrDb, double Amplitude) SineSnr(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        // Solve the 3x3 normal equations for a*sin + b*cos + c.
        double ss = 0, cc = 0, sc = 0, s1 = 0, c1 = 0, n = samples.Length, ys = 0, yc = 0, y1 = 0;
        double w = 2 * Math.PI * frequency / sampleRate;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = Math.Sin(w * i);
            double c = Math.Cos(w * i);
            double y = samples[i];
            ss += s * s;
            cc += c * c;
            sc += s * c;
            s1 += s;
            c1 += c;
            ys += y * s;
            yc += y * c;
            y1 += y;
        }

        double[,] m = { { ss, sc, s1 }, { sc, cc, c1 }, { s1, c1, n } };
        double[] r = [ys, yc, y1];
        double[] x = Solve3(m, r);
        double signal = 0;
        double noise = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double fit = (x[0] * Math.Sin(w * i)) + (x[1] * Math.Cos(w * i));
            double residual = samples[i] - fit - x[2];
            signal += fit * fit;
            noise += residual * residual;
        }

        double amplitude = Math.Sqrt((x[0] * x[0]) + (x[1] * x[1]));
        return (10 * Math.Log10(signal / Math.Max(noise, 1e-9)), amplitude);
    }

    /// <summary>
    /// The SNR of every 200 ms window (100 ms hop) of a recording in which the tone is present at more than half the
    /// sent amplitude; the median of these is the reported echo quality.
    /// </summary>
    public static List<double> WindowSnrs(short[] recording, int sampleRate, double frequency, double sentAmplitude)
    {
        var results = new List<double>();
        int window = sampleRate / 5;
        int hop = sampleRate / 10;
        for (int start = 0; start + window <= recording.Length; start += hop)
        {
            (double snr, double amplitude) = SineSnr(recording.AsSpan(start, window), sampleRate, frequency);
            if (amplitude > sentAmplitude / 2)
            {
                results.Add(snr);
            }
        }

        return results;
    }

    public static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return double.NaN;
        }

        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    private static double[] Solve3(double[,] a, double[] b)
    {
        // Gaussian elimination with partial pivoting.
        double[,] m = (double[,])a.Clone();
        double[] v = (double[])b.Clone();
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < 3; row++)
            {
                if (Math.Abs(m[row, col]) > Math.Abs(m[pivot, col]))
                {
                    pivot = row;
                }
            }

            for (int k = 0; k < 3; k++)
            {
                (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);
            }

            (v[col], v[pivot]) = (v[pivot], v[col]);
            for (int row = col + 1; row < 3; row++)
            {
                double factor = m[row, col] / m[col, col];
                for (int k = col; k < 3; k++)
                {
                    m[row, k] -= factor * m[col, k];
                }

                v[row] -= factor * v[col];
            }
        }

        double[] x = new double[3];
        for (int row = 2; row >= 0; row--)
        {
            double sum = v[row];
            for (int k = row + 1; k < 3; k++)
            {
                sum -= m[row, k] * x[k];
            }

            x[row] = sum / m[row, row];
        }

        return x;
    }
}
