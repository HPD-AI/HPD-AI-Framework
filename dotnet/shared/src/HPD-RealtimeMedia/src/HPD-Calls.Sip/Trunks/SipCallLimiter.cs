#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Calls;

namespace HPD.Calls.Sip;

/// <summary>
/// The call limits of one trunk: a concurrency counter and calls-per-second pacing with a bounded wait
/// (<see cref="SipOutboundTrunk.MaxConcurrentCalls"/>, <see cref="SipOutboundTrunk.MaxCallsPerSecond"/>,
/// <see cref="SipOutboundTrunk.CallsPerSecondWait"/>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AcquireAsync"/> takes a slot for an outbound call: it fails at once with <see cref="CallFailure.Busy"/>
/// when the trunk is at its concurrency limit, and otherwise reserves the next calls-per-second start time, at least
/// <c>1 / MaxCallsPerSecond</c> after the previous one (pacing, so no burst exceeds a provider's per-second limit), and
/// waits for it. A call whose start would be more than <see cref="CallsPerSecondWait"/> away fails with
/// <see cref="CallFailure.Busy"/> without waiting. A waiting call already counts against the concurrency limit.
/// <see cref="TryAcquire"/> takes a concurrency slot without pacing, for calls the trunk sends us.
/// </para>
/// <para>
/// The returned <see cref="SipCallLease"/> holds the slot until it is disposed, when the call ends; disposing it twice
/// releases once. Waits run on the <see cref="TimeProvider"/> outside any lock and are cancellable; a cancelled wait gives
/// its slot back, and its start time too when no later call has reserved one. The limiter is thread-safe.
/// </para>
/// </remarks>
public sealed class SipCallLimiter
{
    private readonly object gate = new();
    private readonly TimeProvider time;
    private readonly long origin;
    private readonly long intervalTicks;
    private long nextStartTicks;
    private int active;
    private int waiting;
    private long refused;

    /// <summary>Creates the limiter of an outbound trunk.</summary>
    /// <param name="trunk">The outbound trunk whose limits apply.</param>
    /// <param name="timeProvider">The clock and timers, or null for <see cref="TimeProvider.System"/>.</param>
    public SipCallLimiter(SipOutboundTrunk trunk, TimeProvider? timeProvider = null)
        : this((trunk ?? throw new ArgumentNullException(nameof(trunk))).MaxConcurrentCalls, trunk.MaxCallsPerSecond, trunk.CallsPerSecondWait, timeProvider)
    {
    }

    /// <summary>Creates a limiter.</summary>
    /// <param name="maxConcurrentCalls">The most calls at once (at least 1), or null for no limit.</param>
    /// <param name="maxCallsPerSecond">The most new calls per second (above 0, at most 10000), or null for no pacing.</param>
    /// <param name="callsPerSecondWait">The longest wait for a calls-per-second slot, from 0 to 1 hour.</param>
    /// <param name="timeProvider">The clock and timers, or null for <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range.</exception>
    public SipCallLimiter(int? maxConcurrentCalls, double? maxCallsPerSecond, TimeSpan callsPerSecondWait, TimeProvider? timeProvider = null)
    {
        if (maxConcurrentCalls is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentCalls), maxConcurrentCalls, "The concurrency limit must be at least 1.");
        }

        if (maxCallsPerSecond is { } cps && (double.IsNaN(cps) || double.IsInfinity(cps) || cps <= 0 || cps > 10_000))
        {
            throw new ArgumentOutOfRangeException(nameof(maxCallsPerSecond), maxCallsPerSecond, "The calls-per-second limit must be above 0 and at most 10000.");
        }

        if (callsPerSecondWait < TimeSpan.Zero || callsPerSecondWait > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(nameof(callsPerSecondWait), callsPerSecondWait, "The calls-per-second wait must be from 0 to 1 hour.");
        }

        MaxConcurrentCalls = maxConcurrentCalls;
        MaxCallsPerSecond = maxCallsPerSecond;
        CallsPerSecondWait = callsPerSecondWait;
        time = timeProvider ?? TimeProvider.System;
        origin = time.GetTimestamp();

        // Rounded up so that calls never start closer together than the limit allows.
        intervalTicks = maxCallsPerSecond is { } rate ? (long)Math.Ceiling(TimeSpan.TicksPerSecond / rate) : 0;
    }

    /// <summary>Gets the concurrency limit, or null for none.</summary>
    public int? MaxConcurrentCalls { get; }

    /// <summary>Gets the calls-per-second limit, or null for none.</summary>
    public double? MaxCallsPerSecond { get; }

    /// <summary>Gets the longest wait for a calls-per-second slot.</summary>
    public TimeSpan CallsPerSecondWait { get; }

    /// <summary>Gets the slots held: active calls plus calls waiting for their calls-per-second start.</summary>
    public int ActiveCalls => Volatile.Read(ref active);

    /// <summary>Gets the calls waiting for their calls-per-second start.</summary>
    public int WaitingCalls => Volatile.Read(ref waiting);

    /// <summary>Gets how many calls the limits refused.</summary>
    public long RefusedCalls => Interlocked.Read(ref refused);

    /// <summary>
    /// Takes a slot for an outbound call: at once when the trunk has room and its calls-per-second slot is free, after a wait
    /// of at most <see cref="CallsPerSecondWait"/> otherwise.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait; the slot is given back.</param>
    /// <returns>The lease; dispose it when the call ends.</returns>
    /// <exception cref="CallException">With <see cref="CallFailure.Busy"/>: the trunk is at its concurrency limit, or the next calls-per-second slot is further away than <see cref="CallsPerSecondWait"/>.</exception>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public async ValueTask<SipCallLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long delayTicks = 0;
        long reservedStart = 0;
        lock (gate)
        {
            if (MaxConcurrentCalls is { } max && active >= max)
            {
                refused++;
                throw new CallException(CallFailure.Busy, $"The trunk is at its limit of {max} concurrent calls.");
            }

            if (intervalTicks > 0)
            {
                long now = time.GetElapsedTime(origin).Ticks;
                reservedStart = Math.Max(now, nextStartTicks);
                delayTicks = reservedStart - now;
                if (delayTicks > CallsPerSecondWait.Ticks)
                {
                    refused++;
                    throw new CallException(
                        CallFailure.Busy,
                        $"The trunk's limit of {MaxCallsPerSecond} calls per second leaves no slot within {CallsPerSecondWait.TotalSeconds} s.");
                }

                nextStartTicks = reservedStart + intervalTicks;
            }

            active++;
            if (delayTicks > 0)
            {
                waiting++;
            }
        }

        var lease = new SipCallLease(this);
        if (delayTicks == 0)
        {
            return lease;
        }

        try
        {
            // Task.Delay counts whole milliseconds and drops the rest: round up, so the call never starts before its slot.
            long milliseconds = (delayTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                waiting--;
                if (nextStartTicks == reservedStart + intervalTicks)
                {
                    // No later call reserved a start after this one: the slot is free again.
                    nextStartTicks = reservedStart;
                }
            }

            lease.Dispose();
            throw;
        }

        lock (gate)
        {
            waiting--;
        }

        return lease;
    }

    /// <summary>Takes a concurrency slot without calls-per-second pacing, as for a call the trunk sends us.</summary>
    /// <param name="lease">The lease; dispose it when the call ends.</param>
    /// <returns>False when the trunk is at its concurrency limit.</returns>
    public bool TryAcquire([NotNullWhen(true)] out SipCallLease? lease)
    {
        lock (gate)
        {
            if (MaxConcurrentCalls is { } max && active >= max)
            {
                refused++;
                lease = null;
                return false;
            }

            active++;
        }

        lease = new SipCallLease(this);
        return true;
    }

    internal void Release()
    {
        lock (gate)
        {
            active--;
        }
    }
}

/// <summary>A slot of a <see cref="SipCallLimiter"/>, held for the life of a call. Disposing it releases the slot once.</summary>
public sealed class SipCallLease : IDisposable
{
    private SipCallLimiter? limiter;

    internal SipCallLease(SipCallLimiter limiter)
    {
        this.limiter = limiter;
    }

    /// <summary>Gets whether the slot was released.</summary>
    public bool IsReleased => Volatile.Read(ref limiter) is null;

    /// <summary>Releases the slot; later calls do nothing.</summary>
    public void Dispose() => Interlocked.Exchange(ref limiter, null)?.Release();
}
