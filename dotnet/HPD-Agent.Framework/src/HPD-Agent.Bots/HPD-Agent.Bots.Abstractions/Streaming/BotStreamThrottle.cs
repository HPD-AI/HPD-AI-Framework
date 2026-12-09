namespace HPD.Agent.Bots.Streaming;

/// <summary>
/// Limits the edits of a streaming message to one per interval. It throttles rather than debounces: a steady stream
/// is shown at the interval while it streams, not only after it pauses or ends.
/// </summary>
/// <remarks>
/// Call <see cref="TryEnter"/> from the loop that reads the output, so an edit never runs after the message's final
/// text. <see cref="BotChannels"/> keeps one throttle per turn.
/// </remarks>
public sealed class BotStreamThrottle
{
    private readonly TimeProvider _time;
    private long _last;
    private bool _entered;

    /// <summary>Creates a throttle.</summary>
    /// <param name="interval">The least time between two edits; null allows none.</param>
    /// <param name="time">The clock; <see cref="TimeProvider.System"/> when null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is negative.</exception>
    public BotStreamThrottle(TimeSpan? interval, TimeProvider? time = null)
    {
        if (interval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "The edit interval cannot be negative.");
        Interval = interval;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The least time between two edits; null when no edit is allowed before a message completes.</summary>
    public TimeSpan? Interval { get; }

    /// <summary>
    /// True when an edit may be sent now, which starts a new interval; false when the last edit was less than
    /// <see cref="Interval"/> ago, or when <see cref="Interval"/> is null.
    /// </summary>
    public bool TryEnter()
    {
        if (Interval is not { } interval)
            return false;
        var now = _time.GetTimestamp();
        if (_entered && _time.GetElapsedTime(_last, now) < interval)
            return false;
        _last = now;
        _entered = true;
        return true;
    }
}
