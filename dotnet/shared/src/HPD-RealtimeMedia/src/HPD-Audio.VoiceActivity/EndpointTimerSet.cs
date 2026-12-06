#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace HPD.Audio.VoiceActivity;

/// <summary>What an endpointing timer measures.</summary>
internal enum EndpointTimerKind
{
    /// <summary>Silence long enough that speech has stopped.</summary>
    SpeechStopped = 1,

    /// <summary>Silence long enough to ask an end-of-turn detector.</summary>
    EndOfTurnCheck = 2,

    /// <summary>Silence long enough to end the turn without a detector.</summary>
    SilenceTimeout = 3,

    /// <summary>The longest a turn may run.</summary>
    MaximumTurn = 4,
}

/// <summary>Where an endpointing timer is in its life. Every state but <see cref="Armed"/> is final.</summary>
internal enum EndpointTimerState
{
    Armed = 1,
    Fired = 2,
    Cancelled = 3,
    Superseded = 4,
    Stale = 5,
}

/// <summary>One arm of an endpointing timer, on the audio stream's own clock.</summary>
internal sealed class EndpointTimer
{
    internal EndpointTimer(long id, EndpointTimerKind kind, TimeSpan due, TimeSpan horizon, int rearmCount, int maximumRearms)
    {
        Id = id;
        Kind = kind;
        Due = due;
        Horizon = horizon;
        RearmCount = rearmCount;
        MaximumRearms = maximumRearms;
    }

    /// <summary>Gets the arm's identity: a rearm is a new arm with a new identity.</summary>
    internal long Id { get; }

    internal EndpointTimerKind Kind { get; }

    /// <summary>Gets the stream position at which the timer fires.</summary>
    internal TimeSpan Due { get; }

    /// <summary>Gets the hard deadline: no rearm moves <see cref="Due"/> past it.</summary>
    internal TimeSpan Horizon { get; }

    internal int RearmCount { get; }

    internal int MaximumRearms { get; }

    internal EndpointTimerState State { get; set; } = EndpointTimerState.Armed;

    /// <summary>Gets the stream position at which the timer reached its final state, if it has.</summary>
    internal TimeSpan? SettledAt { get; set; }
}

/// <summary>
/// The silence timers and deadlines of acoustic endpointing, on the audio stream's own clock.
/// </summary>
/// <remarks>
/// Every arm ends exactly once: fired, cancelled, superseded by a rearm, or made stale when the stream
/// is invalidated. A cancel after a fire (or a fire after a cancel) changes nothing, so a race between
/// a timer and the speech that cancels it has one winner. A rearm keeps the arm's hard horizon and is
/// bounded in number. Time is the stream position, never the wall clock, so the same audio gives the
/// same events.
/// </remarks>
internal sealed class EndpointTimerSet
{
    private readonly List<EndpointTimer> active = [];
    private readonly int maximumActive;
    private long nextId;

    internal EndpointTimerSet(int maximumActive)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumActive, 1);
        this.maximumActive = maximumActive;
    }

    internal IReadOnlyList<EndpointTimer> Active => active;

    /// <summary>Arms a timer, unless the set already holds its maximum of armed timers.</summary>
    /// <exception cref="ArgumentException"><paramref name="due"/> is after <paramref name="horizon"/>, or a bound is negative.</exception>
    internal bool TryArm(EndpointTimerKind kind, TimeSpan due, TimeSpan horizon, int maximumRearms, [NotNullWhen(true)] out EndpointTimer? timer)
    {
        if (due > horizon || due < TimeSpan.Zero || maximumRearms < 0)
        {
            throw new ArgumentException("A timer is due no later than its horizon, at a non-negative position, with a non-negative rearm bound.");
        }

        if (active.Count >= maximumActive)
        {
            timer = null;
            return false;
        }

        timer = new EndpointTimer(++nextId, kind, due, horizon, 0, maximumRearms);
        active.Add(timer);
        return true;
    }

    /// <summary>
    /// Replaces an armed timer with a new arm due at <paramref name="due"/>, keeping its horizon. Fails
    /// when the timer is no longer armed or has been rearmed as often as its bound allows.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="due"/> is after the timer's horizon.</exception>
    internal bool TryRearm(EndpointTimer prior, TimeSpan due, TimeSpan now, [NotNullWhen(true)] out EndpointTimer? next)
    {
        ArgumentNullException.ThrowIfNull(prior);
        if (due > prior.Horizon || due < TimeSpan.Zero)
        {
            throw new ArgumentException("A rearm cannot move a timer past its horizon.", nameof(due));
        }

        if (prior.State != EndpointTimerState.Armed || prior.RearmCount >= prior.MaximumRearms)
        {
            next = null;
            return false;
        }

        Settle(prior, EndpointTimerState.Superseded, now);
        next = new EndpointTimer(++nextId, prior.Kind, due, prior.Horizon, prior.RearmCount + 1, prior.MaximumRearms);
        active.Add(next);
        return true;
    }

    /// <summary>Cancels an armed timer. Returns false, changing nothing, when it already ended.</summary>
    internal bool Cancel(EndpointTimer timer, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(timer);
        if (timer.State != EndpointTimerState.Armed)
        {
            return false;
        }

        Settle(timer, EndpointTimerState.Cancelled, now);
        return true;
    }

    /// <summary>Fires every armed timer due at or before <paramref name="now"/>, earliest first (ties in arm order).</summary>
    internal void FireDue(TimeSpan now, List<EndpointTimer> fired)
    {
        int start = fired.Count;
        for (int index = 0; index < active.Count; index++)
        {
            if (active[index].Due <= now)
            {
                fired.Add(active[index]);
            }
        }

        if (fired.Count == start)
        {
            return;
        }

        fired.Sort(start, fired.Count - start, DueOrder.Instance);
        for (int index = start; index < fired.Count; index++)
        {
            Settle(fired[index], EndpointTimerState.Fired, now);
        }
    }

    /// <summary>Makes every armed timer stale: a wake for any of them is no longer acted on.</summary>
    internal void Invalidate(TimeSpan now)
    {
        for (int index = active.Count - 1; index >= 0; index--)
        {
            Settle(active[index], EndpointTimerState.Stale, now);
        }
    }

    private void Settle(EndpointTimer timer, EndpointTimerState state, TimeSpan now)
    {
        timer.State = state;
        timer.SettledAt = now;
        active.Remove(timer);
    }

    private sealed class DueOrder : IComparer<EndpointTimer>
    {
        internal static readonly DueOrder Instance = new();

        public int Compare(EndpointTimer? x, EndpointTimer? y)
        {
            int byDue = x!.Due.CompareTo(y!.Due);
            return byDue != 0 ? byDue : x.Id.CompareTo(y.Id);
        }
    }
}
