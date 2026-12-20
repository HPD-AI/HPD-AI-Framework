#nullable enable

namespace HPD.Media.Congestion;

/// <summary>Converts <see cref="TimeProvider"/> timestamps to microseconds; the estimators work in microseconds.</summary>
internal readonly struct TimeScale
{
    private readonly long frequency;

    public TimeScale(TimeProvider timeProvider)
    {
        frequency = timeProvider.TimestampFrequency;
    }

    public long ToMicroseconds(long ticks) => ticks / frequency * 1_000_000L + ticks % frequency * 1_000_000L / frequency;

    public long ToTicks(long microseconds) => microseconds / 1_000_000L * frequency + microseconds % 1_000_000L * frequency / 1_000_000L;
}
