#nullable enable

namespace HPD.Audio.Codecs;

/// <summary>
/// Synthesizes audio for lost PCM frames by repeating the last pitch periods, in the style of
/// ITU-T G.711 Appendix I, without its 3.75 ms output delay.
/// </summary>
/// <remarks>
/// <para>
/// The concealer keeps a short history of good audio. When a loss starts it finds the pitch period
/// of that history and loops the last period, using two periods after 10 ms and three after 20 ms,
/// attenuating by 20% per 10 ms after the first 10 ms until it is silent at 60 ms. The first good
/// frame after a loss crossfades with the continuing synthetic signal over 4 ms per 10 ms erased,
/// at most 10 ms. Stereo audio finds the pitch on the mono mix and loops each channel separately.
/// </para>
/// <para>
/// Every buffer is allocated by the constructor, so <see cref="ApplyGood"/> and <see cref="Conceal"/>
/// do not allocate. An instance is not thread-safe.
/// </para>
/// </remarks>
public sealed class PcmLossConcealer
{
    private const float EnergyFloor = 250f;
    private const int AttenuationSteps = 5;
    private const int MaxPeriods = 3;

    private readonly int channelCount;
    private readonly int pitchMin;
    private readonly int pitchMax;
    private readonly int correlationLength;
    private readonly int historyLength;
    private readonly int step;
    private readonly int recoveryIncrement;
    private readonly float[][] history;
    private readonly float[][] pitchBuffer;
    private readonly float[][] lastQuarter;
    private readonly float[][] transition;
    private readonly float[] startOffset;
    private readonly float[] mono;

    private bool concealing;
    private bool silent;
    private int erasedSamples;
    private int pitch;
    private int overlap;
    private int loopLength;
    private int loopOffset;
    private int transitionLength;
    private int transitionRemaining;

    /// <summary>Initializes a new instance of the <see cref="PcmLossConcealer"/> class.</summary>
    /// <param name="sampleRate">The sample rate in samples per second per channel, at least 8000.</param>
    /// <param name="channelCount">The number of interleaved channels: 1 or 2.</param>
    public PcmLossConcealer(int sampleRate, int channelCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, 2);

        this.channelCount = channelCount;
        pitchMin = sampleRate / 200;
        pitchMax = sampleRate * 3 / 200;
        correlationLength = sampleRate / 50;
        int overlapMax = pitchMax / 4;
        historyLength = (MaxPeriods * pitchMax) + overlapMax;
        step = sampleRate / 100;
        recoveryIncrement = sampleRate / 250;

        history = new float[channelCount][];
        pitchBuffer = new float[channelCount][];
        lastQuarter = new float[channelCount][];
        transition = new float[channelCount][];
        for (int channel = 0; channel < channelCount; channel++)
        {
            history[channel] = new float[historyLength];
            pitchBuffer[channel] = new float[historyLength];
            lastQuarter[channel] = new float[overlapMax];
            transition[channel] = new float[overlapMax];
        }

        startOffset = new float[channelCount];
        mono = new float[historyLength];
        SampleRate = sampleRate;
        ChannelCount = channelCount;
    }

    /// <summary>Gets the sample rate.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the number of interleaved channels.</summary>
    public int ChannelCount { get; }

    /// <summary>Gets a value indicating whether a loss is in progress: <see cref="Conceal"/> ran since the last good frame.</summary>
    public bool IsConcealing => concealing;

    /// <summary>
    /// Takes one good decoded frame of interleaved samples. After a loss it first crossfades the
    /// start of <paramref name="decoded"/>, in place, from the continuing synthetic signal; then it
    /// appends the frame to the history.
    /// </summary>
    public void ApplyGood(Span<short> decoded)
    {
        ThrowIfMisaligned(decoded.Length, nameof(decoded));
        int frames = decoded.Length / channelCount;
        if (concealing)
        {
            int steps = (erasedSamples + step - 1) / step;
            int length = Math.Min(Math.Min(steps * recoveryIncrement, step), frames);
            for (int k = 0; k < length; k++)
            {
                float gain = Gain(erasedSamples);
                float weight = (k + 1f) / (length + 1f);
                for (int channel = 0; channel < channelCount; channel++)
                {
                    float synthetic = silent || gain == 0f ? 0f : Synthesize(channel) * gain;
                    int index = (k * channelCount) + channel;
                    decoded[index] = Clamp((synthetic * (1f - weight)) + (decoded[index] * weight));
                }

                Advance();
            }

            concealing = false;
        }

        AppendHistory(decoded);
    }

    /// <summary>Synthesizes <c>destination.Length</c> interleaved samples that continue the audio across a loss.</summary>
    public void Conceal(Span<short> destination)
    {
        ThrowIfMisaligned(destination.Length, nameof(destination));
        if (!concealing)
        {
            StartErasure();
        }

        int frames = destination.Length / channelCount;
        for (int i = 0; i < frames; i++)
        {
            if (!silent && (erasedSamples == step || erasedSamples == 2 * step) && loopLength < MaxPeriods * pitch)
            {
                AddPeriod();
            }

            float gain = Gain(erasedSamples);
            for (int channel = 0; channel < channelCount; channel++)
            {
                destination[(i * channelCount) + channel] = silent || gain == 0f
                    ? (short)0
                    : Clamp(Synthesize(channel) * gain);
            }

            Advance();
        }
    }

    /// <summary>Forgets the history and any loss in progress.</summary>
    public void Reset()
    {
        for (int channel = 0; channel < channelCount; channel++)
        {
            Array.Clear(history[channel]);
        }

        concealing = false;
        silent = false;
        erasedSamples = 0;
        transitionRemaining = 0;
    }

    /// <summary>Appends good audio to the history without the recovery crossfade; used when no loss is in progress.</summary>
    internal void AppendHistory(ReadOnlySpan<short> interleaved)
    {
        int frames = interleaved.Length / channelCount;
        int skip = Math.Max(0, frames - historyLength);
        int kept = frames - skip;
        for (int channel = 0; channel < channelCount; channel++)
        {
            float[] channelHistory = history[channel];
            if (kept < historyLength)
            {
                channelHistory.AsSpan(kept).CopyTo(channelHistory);
            }

            int destination = historyLength - kept;
            for (int i = 0; i < kept; i++)
            {
                channelHistory[destination + i] = interleaved[((skip + i) * channelCount) + channel];
            }
        }
    }

    private void StartErasure()
    {
        concealing = true;
        erasedSamples = 0;
        transitionRemaining = 0;

        float energy = 0f;
        int window = correlationLength + pitchMax;
        for (int channel = 0; channel < channelCount; channel++)
        {
            float[] channelHistory = history[channel];
            for (int i = historyLength - window; i < historyLength; i++)
            {
                energy += channelHistory[i] * channelHistory[i];
            }
        }

        // Below a mean square of the energy floor (about -66 dBFS, which includes A-law idle noise) is silence.
        silent = energy < EnergyFloor * window * channelCount;
        if (silent)
        {
            return;
        }

        for (int i = 0; i < historyLength; i++)
        {
            float sum = 0f;
            for (int channel = 0; channel < channelCount; channel++)
            {
                sum += history[channel][i];
            }

            mono[i] = sum / channelCount;
        }

        pitch = FindPitch();
        overlap = Math.Max(1, pitch / 4);
        loopLength = pitch;
        loopOffset = 0;
        for (int channel = 0; channel < channelCount; channel++)
        {
            float[] buffer = pitchBuffer[channel];
            history[channel].CopyTo(buffer, 0);
            buffer.AsSpan(historyLength - overlap, overlap).CopyTo(lastQuarter[channel]);
            startOffset[channel] = history[channel][historyLength - 1] - history[channel][historyLength - pitch - 1];
        }

        ApplySeam();
    }

    private int FindPitch()
    {
        int end = historyLength;
        int start = historyLength - correlationLength;
        float best = float.NegativeInfinity;
        int bestLag = pitchMin;
        for (int lag = pitchMin; lag <= pitchMax; lag += 2)
        {
            float score = Score(start, end, lag, 2);
            if (score > best)
            {
                best = score;
                bestLag = lag;
            }
        }

        int low = Math.Max(pitchMin, bestLag - 1);
        int high = Math.Min(pitchMax, bestLag + 1);
        best = float.NegativeInfinity;
        int fineLag = bestLag;
        for (int lag = low; lag <= high; lag++)
        {
            float score = Score(start, end, lag, 1);
            if (score > best)
            {
                best = score;
                fineLag = lag;
            }
        }

        return fineLag;
    }

    private float Score(int start, int end, int lag, int stride)
    {
        float correlation = 0f;
        float energy = 0f;
        for (int n = start; n < end; n += stride)
        {
            float delayed = mono[n - lag];
            correlation += mono[n] * delayed;
            energy += delayed * delayed;
        }

        return correlation / MathF.Sqrt(MathF.Max(energy, EnergyFloor));
    }

    private void AddPeriod()
    {
        int offset = loopOffset;
        int start = historyLength - loopLength;
        for (int k = 0; k < overlap; k++)
        {
            for (int channel = 0; channel < channelCount; channel++)
            {
                transition[channel][k] = pitchBuffer[channel][start + offset];
            }

            if (++offset == loopLength)
            {
                offset = 0;
            }
        }

        while (loopOffset >= pitch)
        {
            loopOffset -= pitch;
        }

        loopLength += pitch;
        ApplySeam();
        transitionLength = overlap;
        transitionRemaining = overlap;
    }

    /// <summary>Crossfades the end of the loop into the samples before its start, so the loop wraps smoothly.</summary>
    private void ApplySeam()
    {
        int seam = historyLength - overlap;
        int before = historyLength - loopLength - overlap;
        for (int channel = 0; channel < channelCount; channel++)
        {
            float[] buffer = pitchBuffer[channel];
            float[] quarter = lastQuarter[channel];
            for (int i = 0; i < overlap; i++)
            {
                float weight = (i + 1f) / overlap;
                buffer[seam + i] = (quarter[i] * (1f - weight)) + (buffer[before + i] * weight);
            }
        }
    }

    private float Synthesize(int channel)
    {
        float value = pitchBuffer[channel][historyLength - loopLength + loopOffset];
        if (erasedSamples < overlap)
        {
            value += startOffset[channel] * (1f - ((float)erasedSamples / overlap));
        }

        if (transitionRemaining > 0)
        {
            int k = transitionLength - transitionRemaining;
            float weight = (k + 1f) / (transitionLength + 1f);
            value = (transition[channel][k] * (1f - weight)) + (value * weight);
        }

        return value;
    }

    private void Advance()
    {
        erasedSamples++;
        if (silent)
        {
            return;
        }

        if (++loopOffset == loopLength)
        {
            loopOffset = 0;
        }

        if (transitionRemaining > 0)
        {
            transitionRemaining--;
        }
    }

    private float Gain(int sample)
    {
        if (sample < step)
        {
            return 1f;
        }

        // 1 - 0.2 per step after the first, written so it reaches exactly 0 after five more steps.
        int silentAt = (AttenuationSteps + 1) * step;
        return sample >= silentAt ? 0f : (float)(silentAt - sample) / (silentAt - step);
    }

    private void ThrowIfMisaligned(int length, string parameterName)
    {
        if (length % channelCount != 0)
        {
            throw new ArgumentException("The sample count must be a whole number of interleaved sample frames.", parameterName);
        }
    }

    private static short Clamp(float value)
    {
        float rounded = MathF.Round(value);
        return rounded >= short.MaxValue
            ? short.MaxValue
            : rounded <= short.MinValue
                ? short.MinValue
                : (short)rounded;
    }
}
