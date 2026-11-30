namespace HPD.Media.LiveKit;

/// <summary>
/// The delays between the attempts to recover a lost session (design T-S9 section 6.4): 0, 0.3, 1.2, 2.7 and 4.8 seconds,
/// then every 7 seconds, each with ±20 % jitter so clients that lost the same server do not retry in step (the JS SDK's
/// default schedule, with a narrower jitter).
/// </summary>
internal static class LiveKitReconnectBackoff
{
    /// <summary>The jitter, as a fraction of the base delay either way.</summary>
    public const double Jitter = 0.2;

    private static readonly TimeSpan[] Schedule =
    [
        TimeSpan.Zero,
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(1200),
        TimeSpan.FromMilliseconds(2700),
        TimeSpan.FromMilliseconds(4800)
    ];

    /// <summary>The delay of every attempt after the scheduled ones.</summary>
    public static readonly TimeSpan Steady = TimeSpan.FromSeconds(7);

    /// <summary>Gets the delay before attempt <paramref name="attempt"/> (0 for the first) without jitter.</summary>
    public static TimeSpan BaseDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        return attempt < Schedule.Length ? Schedule[attempt] : Steady;
    }

    /// <summary>
    /// Gets the delay before attempt <paramref name="attempt"/>: the base delay scaled by a factor between 0.8 and 1.2 that
    /// <paramref name="unit"/> (in [0, 1)) picks.
    /// </summary>
    public static TimeSpan Delay(int attempt, double unit)
    {
        TimeSpan delay = BaseDelay(attempt);
        double factor = 1 - Jitter + (2 * Jitter * Math.Clamp(unit, 0, 1));
        return TimeSpan.FromTicks((long)(delay.Ticks * factor));
    }
}
