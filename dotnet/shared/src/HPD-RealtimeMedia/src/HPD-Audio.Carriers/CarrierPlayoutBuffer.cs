#nullable enable

using HPD.Audio.Codecs;

namespace HPD.Audio.Carriers;

/// <summary>What one <see cref="CarrierPlayoutBuffer.Read"/> produced.</summary>
internal enum CarrierPlayoutStep
{
    /// <summary>Playout has not started; nothing to play yet.</summary>
    Waiting,

    /// <summary>A frame of received audio.</summary>
    Played,

    /// <summary>A concealed frame: the buffer ran dry.</summary>
    Concealed
}

/// <summary>
/// Paced playout for audio that arrives over TCP: no loss or reordering, only bursts after stalls.
/// Mono PCM16 at the carrier's rate goes into a ring; each <see cref="Read"/> takes one frame.
/// </summary>
/// <remarks>
/// <para>
/// Playout starts once the level reaches the initial delay. An underrun conceals with
/// <see cref="PcmLossConcealer"/>, counts, raises the target delay by 20 ms (up to the maximum), and
/// waits for the level to reach the target again. While the level stays above the target by more
/// than two frames, the buffer drops frames to cut the delay: after 500 ms only quiet frames (below
/// about -60 dBFS), after 1 s any frame, never two in a row. The target decays by 10 ms per 20 s
/// without an underrun, down to the minimum.
/// </para>
/// <para>
/// The buffer is deterministic: it has no clock of its own, and time advances one frame per read.
/// Every buffer is allocated by the constructor. An instance is not thread-safe.
/// </para>
/// </remarks>
internal sealed class CarrierPlayoutBuffer
{
    private const long QuietMeanSquare = 1000;
    private static readonly TimeSpan TargetStep = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan DecayStep = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan DecayInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan QuietDropAfter = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan AnyDropAfter = TimeSpan.FromSeconds(1);

    private readonly int rate;
    private readonly int frameSamples;
    private readonly short[] ring;
    private readonly PcmLossConcealer concealer;
    private readonly int minTarget;
    private readonly int maxTarget;
    private readonly int targetStep;
    private readonly int decayStep;
    private readonly int decayFrames;
    private readonly int quietDropFrames;
    private readonly int anyDropFrames;
    private int readPosition;
    private int level;
    private int target;
    private bool started;
    private bool starved;
    private bool droppedLast;
    private int overfullFrames;
    private int framesSinceUnderrun;

    public CarrierPlayoutBuffer(CarrierPlayoutOptions options, int sampleRate, int frameSamples)
    {
        rate = sampleRate;
        this.frameSamples = frameSamples;
        concealer = new PcmLossConcealer(sampleRate, 1);
        ring = new short[ToSamples(options.MaxDelay + TimeSpan.FromSeconds(2))];
        target = ToSamples(options.InitialDelay);
        minTarget = ToSamples(options.MinDelay);
        maxTarget = ToSamples(options.MaxDelay);
        targetStep = ToSamples(TargetStep);
        decayStep = ToSamples(DecayStep);
        int frameTicks = (int)(frameSamples * TimeSpan.TicksPerSecond / sampleRate);
        decayFrames = (int)(DecayInterval.Ticks / frameTicks);
        quietDropFrames = (int)(QuietDropAfter.Ticks / frameTicks);
        anyDropFrames = (int)(AnyDropAfter.Ticks / frameTicks);
    }

    /// <summary>Gets the audio buffered.</summary>
    public TimeSpan Level => ToDuration(level);

    /// <summary>Gets the target delay.</summary>
    public TimeSpan Target => ToDuration(target);

    /// <summary>Gets the underruns: times the buffer ran dry while playing.</summary>
    public long Underruns { get; private set; }

    /// <summary>Gets the frames dropped to cut the delay.</summary>
    public long DroppedForLatency { get; private set; }

    /// <summary>Gets the samples concealed.</summary>
    public long ConcealedSamples { get; private set; }

    /// <summary>Gets the samples dropped because the ring was full.</summary>
    public long OverflowSamples { get; private set; }

    /// <summary>Appends received audio; when the ring is full the oldest audio is dropped.</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
        if (samples.Length > ring.Length)
        {
            OverflowSamples += samples.Length - ring.Length;
            samples = samples[^ring.Length..];
        }

        int overflow = level + samples.Length - ring.Length;
        if (overflow > 0)
        {
            readPosition = (readPosition + overflow) % ring.Length;
            level -= overflow;
            OverflowSamples += overflow;
        }

        int write = (readPosition + level) % ring.Length;
        int first = Math.Min(samples.Length, ring.Length - write);
        samples[..first].CopyTo(ring.AsSpan(write));
        samples[first..].CopyTo(ring);
        level += samples.Length;
    }

    /// <summary>Produces the next frame into <paramref name="destination"/>, one frame long.</summary>
    public CarrierPlayoutStep Read(Span<short> destination)
    {
        destination = destination[..frameSamples];
        if (!started)
        {
            if (level < target)
            {
                return CarrierPlayoutStep.Waiting;
            }

            started = true;
        }

        if (starved && level >= target)
        {
            starved = false;
        }

        if (!starved && level < frameSamples)
        {
            Underruns++;
            target = Math.Min(maxTarget, target + targetStep);
            starved = true;
            framesSinceUnderrun = 0;
            overfullFrames = 0;
        }

        if (starved)
        {
            concealer.Conceal(destination);
            ConcealedSamples += frameSamples;
            return CarrierPlayoutStep.Concealed;
        }

        Take(destination);
        concealer.ApplyGood(destination);
        ControlLatency();
        if (++framesSinceUnderrun >= decayFrames)
        {
            framesSinceUnderrun = 0;
            target = Math.Max(minTarget, target - decayStep);
        }

        return CarrierPlayoutStep.Played;
    }

    private void ControlLatency()
    {
        if (level <= target + (2 * frameSamples))
        {
            overfullFrames = 0;
            droppedLast = false;
            return;
        }

        overfullFrames++;
        if (droppedLast || level < frameSamples || overfullFrames < quietDropFrames)
        {
            droppedLast = false;
            return;
        }

        if (overfullFrames >= anyDropFrames || IsQuiet())
        {
            readPosition = (readPosition + frameSamples) % ring.Length;
            level -= frameSamples;
            DroppedForLatency++;
            droppedLast = true;
        }
    }

    private void Take(Span<short> destination)
    {
        int first = Math.Min(frameSamples, ring.Length - readPosition);
        ring.AsSpan(readPosition, first).CopyTo(destination);
        ring.AsSpan(0, frameSamples - first).CopyTo(destination[first..]);
        readPosition = (readPosition + frameSamples) % ring.Length;
        level -= frameSamples;
    }

    private bool IsQuiet()
    {
        long sum = 0;
        for (int i = 0; i < frameSamples; i++)
        {
            int sample = ring[(readPosition + i) % ring.Length];
            sum += sample * sample;
        }

        return sum < QuietMeanSquare * frameSamples;
    }

    private int ToSamples(TimeSpan duration) => (int)(duration.Ticks * rate / TimeSpan.TicksPerSecond);

    private TimeSpan ToDuration(int samples) => TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / rate);
}
