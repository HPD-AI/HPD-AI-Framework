#nullable enable

namespace HPD.Audio.VoiceActivity;

/// <summary>
/// Settings for <see cref="EnergyVoiceActivityDetector"/>.
/// </summary>
public sealed record EnergyVoiceActivityOptions
{
    /// <summary>Gets the sample rate of the frames, in hertz: 8000 to 48000. The default is 16000.</summary>
    public int SampleRate { get; init; } = 16_000;

    /// <summary>Gets the frame length: a whole number of samples from 10 to 100 ms. The default is 20 ms.</summary>
    public TimeSpan FrameDuration { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Gets how far, in decibels, a frame's level must rise above the tracked noise floor to score 0.5.
    /// The default is 9 dB.
    /// </summary>
    public double SpeechMarginDecibels { get; init; } = 9;

    /// <summary>
    /// Gets the level, in dBFS, below which a frame never counts as speech, however quiet the noise
    /// floor is. The default is -50 dBFS.
    /// </summary>
    public double MinimumSpeechLevelDbfs { get; init; } = -50;

    /// <summary>
    /// Gets the time constant with which the noise floor rises toward louder frames. The default is
    /// 3 seconds, so speech lifts it little while steady noise is absorbed.
    /// </summary>
    public TimeSpan NoiseFloorRiseTime { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Gets the time constant with which the noise floor falls toward quieter frames. The default is
    /// 100 ms, so a pause between words resets it quickly but a single silent frame does not.
    /// </summary>
    public TimeSpan NoiseFloorFallTime { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets the noise floor, in dBFS, a new stream starts with. The default is -60 dBFS.</summary>
    public double InitialNoiseFloorDbfs { get; init; } = -60;
}

/// <summary>
/// A voice activity detector that scores frames by their level above an adaptive noise floor.
/// </summary>
/// <remarks>
/// <para>
/// This is the fallback detector when no model-based detector (such as Silero) is configured. It
/// needs no model and no native code. It tells sound from quiet, not speech from other sound: steady
/// noise is absorbed into the noise floor within a few seconds, but music, typing or a second talker
/// score as speech.
/// </para>
/// <para>
/// A frame's score is a logistic function of its margin above the noise floor, centred on
/// <see cref="EnergyVoiceActivityOptions.SpeechMarginDecibels"/>, multiplied by a logistic gate at
/// <see cref="EnergyVoiceActivityOptions.MinimumSpeechLevelDbfs"/>. Scoring does not allocate.
/// </para>
/// </remarks>
public sealed class EnergyVoiceActivityDetector : IVoiceActivityDetector
{
    private const double FloorLimitDbfs = -100;
    private const double SlopeDecibels = 2;

    private readonly EnergyVoiceActivityOptions options;
    private readonly double riseFactor;
    private readonly double fallFactor;
    private double noiseFloor;

    /// <summary>Initializes a new instance of the <see cref="EnergyVoiceActivityDetector"/> class.</summary>
    /// <param name="options">The settings, or null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is outside its documented range.</exception>
    public EnergyVoiceActivityDetector(EnergyVoiceActivityOptions? options = null)
    {
        this.options = options ?? new EnergyVoiceActivityOptions();
        if (this.options.SampleRate is < 8_000 or > 48_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.SampleRate, "SampleRate must be from 8000 to 48000 Hz.");
        }

        double samples = this.options.FrameDuration.Ticks * (double)this.options.SampleRate / TimeSpan.TicksPerSecond;
        if (this.options.FrameDuration < TimeSpan.FromMilliseconds(10) || this.options.FrameDuration > TimeSpan.FromMilliseconds(100) || samples != Math.Floor(samples))
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.FrameDuration, "FrameDuration must be a whole number of samples from 10 to 100 ms.");
        }

        if (this.options.SpeechMarginDecibels is <= 0 or > 60 || double.IsNaN(this.options.SpeechMarginDecibels))
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.SpeechMarginDecibels, "SpeechMarginDecibels must be above 0 and at most 60 dB.");
        }

        if (this.options.MinimumSpeechLevelDbfs is < FloorLimitDbfs or > 0 || double.IsNaN(this.options.MinimumSpeechLevelDbfs))
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.MinimumSpeechLevelDbfs, "MinimumSpeechLevelDbfs must be from -100 to 0 dBFS.");
        }

        if (this.options.InitialNoiseFloorDbfs is < FloorLimitDbfs or > 0 || double.IsNaN(this.options.InitialNoiseFloorDbfs))
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.InitialNoiseFloorDbfs, "InitialNoiseFloorDbfs must be from -100 to 0 dBFS.");
        }

        if (this.options.NoiseFloorRiseTime < this.options.FrameDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.NoiseFloorRiseTime, "NoiseFloorRiseTime must be at least one frame.");
        }

        if (this.options.NoiseFloorFallTime < this.options.FrameDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.NoiseFloorFallTime, "NoiseFloorFallTime must be at least one frame.");
        }

        SampleRate = this.options.SampleRate;
        FrameSize = (int)samples;
        riseFactor = 1 - Math.Exp(-this.options.FrameDuration.Ticks / (double)this.options.NoiseFloorRiseTime.Ticks);
        fallFactor = 1 - Math.Exp(-this.options.FrameDuration.Ticks / (double)this.options.NoiseFloorFallTime.Ticks);
        noiseFloor = this.options.InitialNoiseFloorDbfs;
    }

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <inheritdoc />
    public int FrameSize { get; }

    /// <summary>Gets the tracked noise floor, in dBFS.</summary>
    public double NoiseFloorDbfs => noiseFloor;

    /// <summary>Gets the level of the last frame scored, in dBFS (a full-scale square wave is 0 dBFS).</summary>
    public double LastLevelDbfs { get; private set; } = FloorLimitDbfs;

    /// <inheritdoc />
    public float Detect(ReadOnlySpan<float> frame)
    {
        if (frame.Length != FrameSize)
        {
            throw new ArgumentException($"The frame must be {FrameSize} samples; it was {frame.Length}.", nameof(frame));
        }

        double sum = 0;
        foreach (float sample in frame)
        {
            sum += (double)sample * sample;
        }

        double level = Math.Max(FloorLimitDbfs, 10 * Math.Log10((sum / frame.Length) + 1e-12));
        LastLevelDbfs = level;
        double probability =
            Logistic((level - noiseFloor - options.SpeechMarginDecibels) / SlopeDecibels) *
            Logistic((level - options.MinimumSpeechLevelDbfs) / SlopeDecibels);

        noiseFloor += (level - noiseFloor) * (level < noiseFloor ? fallFactor : riseFactor);
        return (float)probability;
    }

    /// <inheritdoc />
    public void Reset()
    {
        noiseFloor = options.InitialNoiseFloorDbfs;
        LastLevelDbfs = FloorLimitDbfs;
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private static double Logistic(double x) => 1 / (1 + Math.Exp(-x));
}
