#nullable enable

namespace HPD.Audio.Calls;

/// <summary>Configures a <see cref="DtmfToneDetector"/>.</summary>
public sealed record DtmfDetectorOptions
{
    /// <summary>Gets the weakest tone accepted, per frequency, in dBm0. The default is -30.</summary>
    public double MinLevelDbm0 { get; init; } = -30;

    /// <summary>
    /// Gets how far the high-group tone may be below the low-group tone, in dB (the common case: lines
    /// lose more at high frequencies). The default is 8.
    /// </summary>
    public double MaxTwistDb { get; init; } = 8;

    /// <summary>Gets how far the high-group tone may be above the low-group tone, in dB. The default is 4.</summary>
    public double MaxReverseTwistDb { get; init; } = 4;

    /// <summary>Gets the shortest tone reported as a digit. The default is 40 ms (ITU-T Q.24).</summary>
    public TimeSpan MinTone { get; init; } = TimeSpan.FromMilliseconds(40);

    /// <summary>Gets the shortest pause that separates two digits; shorter dropouts are bridged. The default is 40 ms.</summary>
    public TimeSpan MinPause { get; init; } = TimeSpan.FromMilliseconds(40);

    internal void Validate()
    {
        if (!double.IsFinite(MinLevelDbm0) || MinLevelDbm0 < -60 || MinLevelDbm0 > 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinLevelDbm0), MinLevelDbm0, "The minimum level must be between -60 and 0 dBm0.");
        }

        if (!double.IsFinite(MaxTwistDb) || MaxTwistDb < 0 || MaxTwistDb > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTwistDb), MaxTwistDb, "The twist limit must be between 0 and 20 dB.");
        }

        if (!double.IsFinite(MaxReverseTwistDb) || MaxReverseTwistDb < 0 || MaxReverseTwistDb > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxReverseTwistDb), MaxReverseTwistDb, "The reverse twist limit must be between 0 and 20 dB.");
        }

        if (MinTone < TimeSpan.FromMilliseconds(20) || MinTone > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(MinTone), MinTone, "The minimum tone must be between 20 ms and 1 second.");
        }

        if (MinPause < TimeSpan.FromMilliseconds(20) || MinPause > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(MinPause), MinPause, "The minimum pause must be between 20 ms and 1 second.");
        }
    }
}


/// <summary>
/// Finds ITU-T Q.23 DTMF digits in decoded mono 16-bit PCM and reports each once, when its tone
/// ends, as a <see cref="DtmfEvent"/> with <see cref="DtmfSource.InBand"/>, its start, and its
/// duration.
/// </summary>
/// <remarks>
/// <para>
/// The audio is cut into 10 ms blocks. For each block, Goertzel filters evaluate the eight Q.23
/// frequencies, plain and through a Hann window, against an absolute phase reference, so consecutive
/// and overlapping windows combine coherently. A block holds a digit when all of these hold:
/// </para>
/// <list type="bullet">
/// <item>Group winners: over the last 20 ms the strongest low-group and high-group tones are each at
/// least 8 dB above every other tone of their group.</item>
/// <item>Steadiness: the two halves of the block are within 6 dB in power, so a block only partly
/// covered by a tone does not count.</item>
/// <item>Frequency: each tone's frequency, estimated from its phase advance between Hann-windowed
/// 10 ms windows 5 ms apart (and 10 ms apart while a digit is held), is within 2.5% of nominal, so
/// Q.24's accepted deviation of +-1.5% passes and its rejected deviation of +-3.5% fails.</item>
/// <item>Level: each tone, measured through a Hann window so the other group's tone does not leak in,
/// is at least <see cref="DtmfDetectorOptions.MinLevelDbm0"/> (dBm0 from the G.711 overload point: a
/// sine peaking at 32,124 is +3.17 dBm0).</item>
/// <item>Twist: the high tone is at most <see cref="DtmfDetectorOptions.MaxTwistDb"/> below and at most
/// <see cref="DtmfDetectorOptions.MaxReverseTwistDb"/> above the low tone.</item>
/// <item>Purity: the two tones carry at least 80% of the block's power.</item>
/// <item>Octave: the high tone is not twice the low one (within 1%), as a note and its harmonic are;
/// no DTMF pair is.</item>
/// <item>Harmonic structure: over the longest Hann window of 40, 20, or 10 ms that the tones fill, the
/// second harmonic of each tone (at twice its measured frequency) and the components at the difference
/// and the sum of the two frequencies are each at least 15 dB below the tone(s). When both tones are
/// harmonics of one voice or instrument, all of these are harmonics of it too; a DTMF pair has none. A
/// component within three window bins of a tone, which would leak into it, is not judged.</item>
/// </list>
/// <para>
/// A digit starts after <c>MinTone / 10 ms - 1</c> consecutive blocks hold it (three for 40 ms, so a
/// 40 ms tone is accepted and a 20 ms one is not), and ends after <c>MinPause / 10 ms - 1</c> blocks
/// without it, so shorter dropouts are bridged. The detector works at any sample rate from 8 kHz that
/// is a multiple of 100 Hz (8, 16, 44.1, 48 kHz).
/// </para>
/// <para>
/// Every buffer is allocated by the constructor: <see cref="Process"/> does not allocate. An instance
/// is not thread-safe; the callback runs on the calling thread.
/// </para>
/// </remarks>
public sealed class DtmfToneDetector
{
    private const double RelativePeakRatio = 6.309573444801933; // 8 dB in power
    private const double ToneEnergyFraction = 0.8;
    private const double HalfPowerRatio = 4.0;                  // 6 dB in power
    private const double FrequencyTolerance = 0.025;
    private const double HarmonicRatio = 0.031622776601683794;  // 15 dB in power
    private const int HarmonicBlocks = 4;
    private const double HarmonicFillRatio = 0.7;
    private const double OctaveTolerance = 0.02;

    private static readonly double[] Frequencies = [697, 770, 852, 941, 1209, 1336, 1477, 1633];

    private static readonly DtmfDigit[] Keypad =
    [
        DtmfDigit.One, DtmfDigit.Two, DtmfDigit.Three, DtmfDigit.A,
        DtmfDigit.Four, DtmfDigit.Five, DtmfDigit.Six, DtmfDigit.B,
        DtmfDigit.Seven, DtmfDigit.Eight, DtmfDigit.Nine, DtmfDigit.C,
        DtmfDigit.Star, DtmfDigit.Zero, DtmfDigit.Pound, DtmfDigit.D
    ];

    private readonly int blockLength;
    private readonly int firstHalf;
    private readonly int secondHalf;
    private readonly TimeSpan blockDuration;
    private readonly double minAmplitude;
    private readonly double maxTwistRatio;
    private readonly double maxReverseTwistRatio;
    private readonly int onBlocks;
    private readonly int offBlocks;

    private readonly double[] omega = new double[8];
    private readonly double[] coefficient = new double[8];
    private readonly double[] phase = new double[8];
    private readonly double[] previousRe = new double[8];
    private readonly double[] previousIm = new double[8];
    private readonly double[] blockRe = new double[8];
    private readonly double[] blockIm = new double[8];
    private readonly double[] hannRe = new double[8];
    private readonly double[] hannIm = new double[8];
    private readonly double[] previousHannRe = new double[8];
    private readonly double[] previousHannIm = new double[8];
    private readonly double[] windowPower = new double[8];

    private readonly float[][] history = new float[HarmonicBlocks][];
    private readonly float[] windowedBlock;
    private readonly float[] windowedMiddle;
    private readonly double[] blockWindow;
    private readonly double blockWindowSum;
    // Hann windows over the last 1, 2, and 4 blocks (index = log2 of the block count).
    private readonly double[][] harmonicWindows = new double[3][];
    private readonly double[] harmonicWindowSums = new double[3];

    private int current;
    private int fill;
    private int blocksSeen;
    private DateTimeOffset blockStart;

    private int previousHit = -1;
    private int candidate = -1;
    private int candidateRun;
    private DateTimeOffset candidateStart;
    private int onDigit = -1;
    private DateTimeOffset onStart;
    private DateTimeOffset lastHitEnd;
    private int misses;

    /// <summary>Initializes a new instance of the <see cref="DtmfToneDetector"/> class.</summary>
    /// <param name="sampleRate">The sample rate, at least 8000 and a multiple of 100.</param>
    /// <param name="options">Thresholds; null uses the defaults.</param>
    public DtmfToneDetector(int sampleRate, DtmfDetectorOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        if (sampleRate % 100 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "The sample rate must be a multiple of 100 Hz so a 10 ms block is a whole number of samples.");
        }

        options ??= new DtmfDetectorOptions();
        options.Validate();
        SampleRate = sampleRate;
        Options = options;
        blockLength = sampleRate / 100;
        firstHalf = blockLength / 2;
        secondHalf = blockLength - firstHalf;
        blockDuration = TimeSpan.FromMilliseconds(10);
        minAmplitude = DtmfLevels.Dbm0ToPeak(options.MinLevelDbm0);
        maxTwistRatio = Math.Pow(10, options.MaxTwistDb / 20.0);
        maxReverseTwistRatio = Math.Pow(10, options.MaxReverseTwistDb / 20.0);
        onBlocks = Math.Max(1, (int)Math.Round(options.MinTone.TotalMilliseconds / 10.0) - 1);
        offBlocks = Math.Max(1, (int)Math.Round(options.MinPause.TotalMilliseconds / 10.0) - 1);

        for (int i = 0; i < HarmonicBlocks; i++)
        {
            history[i] = new float[blockLength];
        }

        windowedBlock = new float[blockLength];
        windowedMiddle = new float[blockLength];
        blockWindow = Hann(blockLength);
        blockWindowSum = blockWindow.Sum();
        for (int i = 0; i < 3; i++)
        {
            harmonicWindows[i] = Hann(blockLength << i);
            harmonicWindowSums[i] = harmonicWindows[i].Sum();
        }

        for (int i = 0; i < 8; i++)
        {
            omega[i] = 2 * Math.PI * Frequencies[i] / sampleRate;
            coefficient[i] = 2 * Math.Cos(omega[i]);
        }
    }

    /// <summary>Gets the sample rate.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the options.</summary>
    public DtmfDetectorOptions Options { get; }

    /// <summary>
    /// Processes the next mono samples. A digit is reported once, after its tone ends; its start is
    /// measured from <paramref name="at"/>.
    /// </summary>
    /// <param name="monoPcm">The next samples of the stream.</param>
    /// <param name="at">The time of the first sample of <paramref name="monoPcm"/>.</param>
    /// <param name="detected">Receives each digit.</param>
    public void Process(ReadOnlySpan<short> monoPcm, DateTimeOffset at, Action<DtmfEvent> detected)
    {
        ArgumentNullException.ThrowIfNull(detected);
        float[] block = history[current];
        for (int i = 0; i < monoPcm.Length; i++)
        {
            if (fill == 0)
            {
                blockStart = at + TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / SampleRate);
            }

            block[fill++] = monoPcm[i];
            if (fill == blockLength)
            {
                int hit = AnalyzeBlock(block);
                OnBlock(hit, blockStart, blockStart + blockDuration, detected);
                current = (current + 1) % HarmonicBlocks;
                block = history[current];
                blocksSeen++;
                fill = 0;
            }
        }
    }

    /// <summary>Reports the digit in progress, if any, as ended now (for example when the stream closes).</summary>
    /// <param name="detected">Receives the digit.</param>
    public void Flush(Action<DtmfEvent> detected)
    {
        ArgumentNullException.ThrowIfNull(detected);
        if (onDigit >= 0)
        {
            Emit(detected);
        }

        candidate = -1;
        candidateRun = 0;
    }

    /// <summary>Forgets the stream so far, the digit in progress included, without reporting it.</summary>
    public void Reset()
    {
        fill = 0;
        blocksSeen = 0;
        current = 0;
        previousHit = -1;
        candidate = -1;
        candidateRun = 0;
        onDigit = -1;
        misses = 0;
        foreach (float[] block in history)
        {
            Array.Clear(block);
        }

        Array.Clear(phase);
        Array.Clear(previousRe);
        Array.Clear(previousIm);
    }

    private static double[] Hann(int length)
    {
        double[] window = new double[length];
        for (int n = 0; n < length; n++)
        {
            window[n] = 0.5 - (0.5 * Math.Cos(2 * Math.PI * (n + 0.5) / length));
        }

        return window;
    }

    private int AnalyzeBlock(float[] block)
    {
        double firstEnergy = 0;
        double secondEnergy = 0;
        for (int n = 0; n < blockLength; n++)
        {
            double square = block[n] * (double)block[n];
            if (n < firstHalf)
            {
                firstEnergy += square;
            }
            else
            {
                secondEnergy += square;
            }

            windowedBlock[n] = (float)(block[n] * blockWindow[n]);
        }

        bool hasPrevious = blocksSeen > 0;
        for (int i = 0; i < 8; i++)
        {
            Goertzel(block, i, phase[i], out blockRe[i], out blockIm[i]);
            Goertzel(windowedBlock, i, phase[i], out hannRe[i], out hannIm[i]);
            double windowRe = blockRe[i] + (hasPrevious ? previousRe[i] : 0);
            double windowIm = blockIm[i] + (hasPrevious ? previousIm[i] : 0);
            windowPower[i] = (windowRe * windowRe) + (windowIm * windowIm);
        }

        // A tone covering the block puts the same power in both halves; a block it only partly
        // covers does not count.
        double firstPower = firstEnergy / firstHalf;
        double secondPower = secondEnergy / secondHalf;
        bool steady = firstPower <= HalfPowerRatio * secondPower && secondPower <= HalfPowerRatio * firstPower;
        int hit = hasPrevious && steady ? Classify((firstEnergy + secondEnergy) / blockLength, block) : -1;

        for (int i = 0; i < 8; i++)
        {
            previousRe[i] = blockRe[i];
            previousIm[i] = blockIm[i];
            previousHannRe[i] = hannRe[i];
            previousHannIm[i] = hannIm[i];
            phase[i] = (phase[i] + (omega[i] * blockLength)) % (2 * Math.PI);
        }

        previousHit = hit;
        return hit;
    }

    private int Classify(double meanSquare, float[] block)
    {
        int row = Strongest(0);
        int column = Strongest(4);
        if (row < 0 || column < 0)
        {
            return -1;
        }

        int digit = (row * 4) + (column - 4);
        FillMiddle(block);
        if (!TryEstimateFrequency(row, digit, out double lowFrequency) || !TryEstimateFrequency(column, digit, out double highFrequency))
        {
            return -1;
        }

        double lowAmplitude = HannAmplitude(row);
        double highAmplitude = HannAmplitude(column);
        if (lowAmplitude < minAmplitude || highAmplitude < minAmplitude)
        {
            return -1;
        }

        if (highAmplitude > lowAmplitude * maxReverseTwistRatio || lowAmplitude > highAmplitude * maxTwistRatio)
        {
            return -1;
        }

        double tonePower = ((lowAmplitude * lowAmplitude) + (highAmplitude * highAmplitude)) / 2;
        if (tonePower < ToneEnergyFraction * meanSquare)
        {
            return -1;
        }

        // A note and its octave (a harmonic) can sit on a DTMF pair; no DTMF pair is an octave apart
        // (at +-1.5% the ratios stay below 1.98 or above 2.05).
        if (Math.Abs((highFrequency / lowFrequency) - 2) < OctaveTolerance)
        {
            return -1;
        }

        if (HasHarmonicStructure(lowFrequency, highFrequency, lowAmplitude, highAmplitude))
        {
            return -1;
        }

        return digit;
    }

    // The strongest tone of a group over the 20 ms window, when it beats the rest of the group by 8 dB.
    private int Strongest(int first)
    {
        int best = first;
        for (int i = first + 1; i < first + 4; i++)
        {
            if (windowPower[i] > windowPower[best])
            {
                best = i;
            }
        }

        if (windowPower[best] <= 0)
        {
            return -1;
        }

        for (int i = first; i < first + 4; i++)
        {
            if (i != best && windowPower[best] < RelativePeakRatio * windowPower[i])
            {
                return -1;
            }
        }

        return best;
    }

    // The 10 ms window halfway between the previous block and this one, through the Hann window.
    private void FillMiddle(float[] block)
    {
        float[] previous = history[(current + HarmonicBlocks - 1) % HarmonicBlocks];
        int n = 0;
        for (int k = firstHalf; k < blockLength; k++, n++)
        {
            windowedMiddle[n] = (float)(previous[k] * blockWindow[n]);
        }

        for (int k = 0; k < firstHalf; k++, n++)
        {
            windowedMiddle[n] = (float)(block[k] * blockWindow[n]);
        }
    }

    private bool TryEstimateFrequency(int tone, int digit, out double frequency)
    {
        // Against the f0 reference, a tone at f0 + df advances in phase by 2 pi df t. The Hann windows
        // keep the other group's tone out. Coarse: the window half a block back (t = 5 ms, unambiguous
        // to +-100 Hz). Fine, while the digit is held: the previous block (t = 10 ms), unwrapped with
        // the coarse estimate.
        Goertzel(windowedMiddle, tone, phase[tone] - (omega[tone] * secondHalf), out double middleRe, out double middleIm);
        double crossRe = (hannRe[tone] * middleRe) + (hannIm[tone] * middleIm);
        double crossIm = (hannIm[tone] * middleRe) - (hannRe[tone] * middleIm);
        double deviation = Math.Atan2(crossIm, crossRe) * SampleRate / (2 * Math.PI * secondHalf);
        if (previousHit == digit)
        {
            double blockCrossRe = (hannRe[tone] * previousHannRe[tone]) + (hannIm[tone] * previousHannIm[tone]);
            double blockCrossIm = (hannIm[tone] * previousHannRe[tone]) - (hannRe[tone] * previousHannIm[tone]);
            double cycles = Math.Atan2(blockCrossIm, blockCrossRe) / (2 * Math.PI);
            double expected = deviation * blockLength / SampleRate;
            cycles += Math.Round(expected - cycles);
            deviation = cycles * SampleRate / blockLength;
        }

        frequency = Frequencies[tone] + deviation;
        return Math.Abs(deviation) <= FrequencyTolerance * Frequencies[tone];
    }

    // The amplitude of the tone in this block, through the Hann window.
    private double HannAmplitude(int tone) =>
        2 * Math.Sqrt((hannRe[tone] * hannRe[tone]) + (hannIm[tone] * hannIm[tone])) / blockWindowSum;

    // Harmonic structure, judged over the longest window (40, 20, or 10 ms) the tones fill: a longer
    // window resolves a component near a tone, but before the tone fills it the window is mostly what
    // came before. Rejected: a strong second harmonic of either tone, or a strong component at the
    // difference or the sum of the two frequencies. When both tones are harmonics of one fundamental
    // (a voice or an instrument), the difference and the sum are harmonics of it too; a DTMF pair has
    // none of these. A component is judged only when it is at least three window bins (Hann
    // sidelobes, below -31 dB) from both tones.
    private bool HasHarmonicStructure(double lowFrequency, double highFrequency, double lowAmplitude, double highAmplitude)
    {
        int window = 0;
        for (int candidate = 2; candidate > 0; candidate--)
        {
            if (blocksSeen + 1 >= (1 << candidate) &&
                WindowAmplitude(lowFrequency, candidate) >= HarmonicFillRatio * lowAmplitude &&
                WindowAmplitude(highFrequency, candidate) >= HarmonicFillRatio * highAmplitude)
            {
                window = candidate;
                break;
            }
        }

        double clearance = 3.0 * SampleRate / (blockLength << window);
        double lowPower = WindowPower(lowFrequency, window);
        double highPower = WindowPower(highFrequency, window);
        double weaker = Math.Min(lowPower, highPower);
        return IsStrong(2 * lowFrequency, lowPower) ||
            IsStrong(2 * highFrequency, highPower) ||
            IsStrong(highFrequency - lowFrequency, weaker) ||
            IsStrong(highFrequency + lowFrequency, weaker);

        bool IsStrong(double frequency, double reference) =>
            frequency < (SampleRate / 2.0) - 100 &&
            Math.Abs(frequency - lowFrequency) >= clearance &&
            Math.Abs(frequency - highFrequency) >= clearance &&
            WindowPower(frequency, window) > HarmonicRatio * reference;
    }

    private double WindowAmplitude(double frequency, int window) =>
        2 * Math.Sqrt(Math.Max(0, WindowPower(frequency, window))) / harmonicWindowSums[window];

    // Goertzel power over the last 1 << window blocks (oldest first) through a Hann window.
    private double WindowPower(double frequency, int window)
    {
        double[] weights = harmonicWindows[window];
        int blocks = 1 << window;
        double c = 2 * Math.Cos(2 * Math.PI * frequency / SampleRate);
        double s1 = 0, s2 = 0;
        int n = 0;
        for (int b = HarmonicBlocks - blocks + 1; b <= HarmonicBlocks; b++)
        {
            float[] samples = history[(current + b) % HarmonicBlocks];
            for (int k = 0; k < samples.Length; k++, n++)
            {
                double s = (samples[k] * weights[n]) + (c * s1) - s2;
                s2 = s1;
                s1 = s;
            }
        }

        return (s1 * s1) + (s2 * s2) - (c * s1 * s2);
    }

    // DFT of a segment at the tone's frequency, against the absolute phase reference startPhase = omega * n0.
    private void Goertzel(ReadOnlySpan<float> samples, int tone, double startPhase, out double re, out double im)
    {
        double c = coefficient[tone];
        double s1 = 0, s2 = 0;
        for (int n = 0; n < samples.Length; n++)
        {
            double s = samples[n] + (c * s1) - s2;
            s2 = s1;
            s1 = s;
        }

        double w = omega[tone];
        double yRe = s1 - (Math.Cos(w) * s2);
        double yIm = Math.Sin(w) * s2;
        double angle = -((w * (samples.Length - 1)) + startPhase);
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        re = (yRe * cos) - (yIm * sin);
        im = (yRe * sin) + (yIm * cos);
    }

    private void OnBlock(int hit, DateTimeOffset start, DateTimeOffset end, Action<DtmfEvent> detected)
    {
        if (onDigit >= 0)
        {
            if (hit == onDigit)
            {
                misses = 0;
                lastHitEnd = end;
                candidate = -1;
                candidateRun = 0;
                return;
            }

            misses++;
            TrackCandidate(hit, start);
            if (misses < offBlocks)
            {
                return;
            }

            Emit(detected);
        }
        else
        {
            TrackCandidate(hit, start);
        }

        if (candidate >= 0 && candidateRun >= onBlocks)
        {
            onDigit = candidate;
            onStart = candidateStart;
            lastHitEnd = end;
            misses = 0;
            candidate = -1;
            candidateRun = 0;
        }
    }

    private void TrackCandidate(int hit, DateTimeOffset start)
    {
        if (hit < 0)
        {
            candidate = -1;
            candidateRun = 0;
        }
        else if (hit == candidate)
        {
            candidateRun++;
        }
        else
        {
            candidate = hit;
            candidateRun = 1;
            candidateStart = start;
        }
    }

    private void Emit(Action<DtmfEvent> detected)
    {
        DtmfDigit digit = Keypad[onDigit];
        onDigit = -1;
        misses = 0;
        detected(new DtmfEvent(digit, DtmfSource.InBand, onStart, lastHitEnd - onStart));
    }
}
