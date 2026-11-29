#nullable enable

namespace HPD.Media.Rtp.Audio;

/// <summary>A completed RFC 4733 DTMF event, reported once by <see cref="RtpTelephoneEventReceiver"/>.</summary>
/// <param name="Code">The event code, 0-15.</param>
/// <param name="StartedAt">
/// When the tone started: the arrival time of the first packet seen, less the duration that packet
/// reported, so a lost start packet does not move the start.
/// </param>
/// <param name="Duration">The total duration, across every segment of a long event, from the RTP clock of the event's payload type.</param>
/// <param name="EndSeen">True when a packet with the E bit completed the event; false when the end timeout, a newer event, or <see cref="RtpTelephoneEventReceiver.Flush"/> did.</param>
/// <param name="Ssrc">The SSRC that sent the event.</param>
/// <param name="RtpTimestamp">The RTP timestamp of the event (of its first segment).</param>
/// <param name="Volume">The volume of the last packet, in -dBm0.</param>
public readonly record struct RtpTelephoneEventObservation(
    byte Code,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    bool EndSeen,
    uint Ssrc,
    uint RtpTimestamp,
    byte Volume);

/// <summary>What <see cref="RtpTelephoneEventReceiver.Receive"/> did with one packet.</summary>
public enum RtpTelephoneEventPacketResult
{
    /// <summary>The packet started a new event.</summary>
    Started,

    /// <summary>The packet updated the open event's duration.</summary>
    Updated,

    /// <summary>The packet completed an event (possibly one it also started).</summary>
    Ended,

    /// <summary>The packet started the next segment of a long event (RFC 4733 section 2.5.1.3).</summary>
    SegmentContinued,

    /// <summary>The packet repeated one already processed: a retransmitted end packet or a duplicated packet.</summary>
    Duplicate,

    /// <summary>The packet arrived after newer information (older timestamp or reordered) and was dropped.</summary>
    Late,

    /// <summary>The event code is above 15; counted and ignored.</summary>
    UnsupportedEvent,

    /// <summary>The payload is shorter than four bytes.</summary>
    Malformed
}

/// <summary>Counters of a <see cref="RtpTelephoneEventReceiver"/>, read at one instant.</summary>
/// <param name="Packets">Packets passed to <see cref="RtpTelephoneEventReceiver.Receive"/>.</param>
/// <param name="MalformedPackets">Packets shorter than four bytes.</param>
/// <param name="UnsupportedEventPackets">Packets with an event code above 15.</param>
/// <param name="DuplicatePackets">Retransmitted end packets and duplicated packets.</param>
/// <param name="LatePackets">Packets older than the current or last event, or reordered within it.</param>
/// <param name="EventsReported">Observations delivered to the callback.</param>
/// <param name="EventsWithoutEnd">Reported observations no E-bit packet completed (timeout, newer event, flush).</param>
/// <param name="ShortEventsDropped">Events without an end shorter than the minimum, dropped unreported.</param>
public readonly record struct RtpTelephoneEventReceiverCounters(
    long Packets,
    long MalformedPackets,
    long UnsupportedEventPackets,
    long DuplicatePackets,
    long LatePackets,
    long EventsReported,
    long EventsWithoutEnd,
    long ShortEventsDropped);

/// <summary>Configures a <see cref="RtpTelephoneEventReceiver"/>.</summary>
public sealed record RtpTelephoneEventReceiverOptions
{
    /// <summary>The floor of the default end timeout.</summary>
    public static readonly TimeSpan MinimumDefaultEndTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Gets how long an open event may go without a packet before it completes without an end (all
    /// end packets lost). The default is 250 ms; <see cref="GetDefaultEndTimeout"/> gives the value for
    /// a packet time.
    /// </summary>
    public TimeSpan EndTimeout { get; init; } = MinimumDefaultEndTimeout;

    /// <summary>
    /// Gets how often the end timeout is checked between packets while an event is open. The timer
    /// exists only while an event is open. The default is 50 ms.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Gets the shortest event without an end that is still reported; shorter ones are dropped as
    /// noise. The default is 10 ms.
    /// </summary>
    public TimeSpan MinimumDurationWithoutEnd { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>Gets the default end timeout for a packet time: five packet times, at least 250 ms.</summary>
    /// <param name="packetTime">The remote packet time; zero or negative means unknown.</param>
    public static TimeSpan GetDefaultEndTimeout(TimeSpan packetTime)
    {
        if (packetTime <= TimeSpan.Zero)
        {
            return MinimumDefaultEndTimeout;
        }

        TimeSpan five = packetTime.Ticks > TimeSpan.MaxValue.Ticks / 5 ? TimeSpan.MaxValue : packetTime * 5;
        return five > MinimumDefaultEndTimeout ? five : MinimumDefaultEndTimeout;
    }

    internal void Validate()
    {
        if (EndTimeout <= TimeSpan.Zero || EndTimeout > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(EndTimeout), EndTimeout, "The end timeout must be positive and at most one minute.");
        }

        if (PollInterval < TimeSpan.FromMilliseconds(1) || PollInterval > EndTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(PollInterval), PollInterval, "The poll interval must be at least 1 ms and at most the end timeout.");
        }

        if (MinimumDurationWithoutEnd < TimeSpan.Zero || MinimumDurationWithoutEnd > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumDurationWithoutEnd), MinimumDurationWithoutEnd, "The minimum duration without an end must be between 0 and 1 second.");
        }
    }
}

/// <summary>
/// Turns received RFC 4733 telephone-event packets (DTMF events 0-15) into one
/// <see cref="RtpTelephoneEventObservation"/> per key press, whatever the peer's retransmission,
/// loss, and reordering.
/// </summary>
/// <remarks>
/// <para>Rules, in order:</para>
/// <list type="number">
/// <item>The caller routes only packets of a negotiated telephone-event payload type here and passes
/// that payload type's RTP clock rate. Event codes above 15 are counted and ignored.</item>
/// <item>An event is keyed by (SSRC, RTP timestamp, code): devices reuse the previous digit's
/// timestamp for the next digit, so the code is part of the key (livekit/sip keys <c>ts&lt;&lt;8|code</c>,
/// <c>pkg/sip/media_pipeline.go:235-247</c>). The marker bit is not required.</item>
/// <item>Same key: the duration is the largest seen; the first E packet completes the event; later E
/// packets are duplicates; a packet without E after the end whose duration went down is a new press of
/// the same digit (pjmedia's duration regression, <c>pjmedia/stream.c:1538-1547</c>).</item>
/// <item>Long events (RFC 4733 section 2.5.1.3): the same code, not ended, at a timestamp equal to the
/// open segment's timestamp plus its duration (or plus 0xFFFF when that segment's last packets were
/// lost) continues the event; the durations add.</item>
/// <item>A newer timestamp (RFC 1982 serial arithmetic) completes the open event, if it never ended,
/// and starts a new one.</item>
/// <item>Packets older than the current event, or reordered within it (an older or repeated RTP
/// sequence number at the same timestamp), are dropped (pjmedia drops out-of-order and duplicate
/// event packets, <c>pjmedia/stream.c:1633-1641</c>).</item>
/// <item>An open event with no packet for <see cref="RtpTelephoneEventReceiverOptions.EndTimeout"/>
/// completes without an end. This is checked on each packet and by one timer, created on first use,
/// that runs only while an event is open.</item>
/// <item>Each event is reported once, when it completes. Events without an end shorter than
/// <see cref="RtpTelephoneEventReceiverOptions.MinimumDurationWithoutEnd"/> are dropped.</item>
/// </list>
/// <para>
/// Not copied: SIPSorcery's SSRC/E-only state (<c>app/SIPUserAgents/SIPUserAgent.cs:2417-2445</c>),
/// which merges two presses of a digit, and libre's event/E-only merging of repeats
/// (<c>re/src/telev/telev.c:252-269</c>).
/// </para>
/// <para>
/// Thread safety: <see cref="Receive"/>, <see cref="Poll"/>, <see cref="Flush"/>, <see cref="Reset"/>,
/// and the timer are serialized by an internal lock; the callback runs on the calling thread (or the
/// timer's) while that lock is held, after the receiver's state is updated, so reports arrive in order.
/// The callback must not block and must not call back into the receiver. <see cref="Receive"/> does
/// not allocate.
/// </para>
/// </remarks>
public sealed class RtpTelephoneEventReceiver : IDisposable
{
    // After this long with no open event the timestamp reference is forgotten, so a 32-bit wrap of the
    // RTP clock during a long quiet period cannot make a new event look older than the last one.
    private static readonly TimeSpan ReferenceLifetime = TimeSpan.FromSeconds(60);

    private readonly Lock gate = new();
    private readonly Action<RtpTelephoneEventObservation> completed;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan endTimeout;
    private readonly TimeSpan pollInterval;
    private readonly long minimumDurationTicks;

    private ITimer? timer;
    private bool timerArmed;
    private bool disposed;

    private bool hasEvent;
    private EventState current;
    private bool hasSequence;
    private ushort highestSequence;

    private long packets;
    private long malformedPackets;
    private long unsupportedEventPackets;
    private long duplicatePackets;
    private long latePackets;
    private long eventsReported;
    private long eventsWithoutEnd;
    private long shortEventsDropped;

    /// <summary>Initializes a new instance of the <see cref="RtpTelephoneEventReceiver"/> class.</summary>
    /// <param name="completed">Receives each completed event once. It must not throw, block, or call back into the receiver.</param>
    /// <param name="options">Timeouts; null uses the defaults.</param>
    /// <param name="timeProvider">The clock and timer source; null uses <see cref="TimeProvider.System"/>.</param>
    public RtpTelephoneEventReceiver(
        Action<RtpTelephoneEventObservation> completed,
        RtpTelephoneEventReceiverOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(completed);
        options ??= new RtpTelephoneEventReceiverOptions();
        options.Validate();
        this.completed = completed;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        endTimeout = options.EndTimeout;
        pollInterval = options.PollInterval;
        minimumDurationTicks = options.MinimumDurationWithoutEnd.Ticks;
    }

    /// <summary>Gets a value indicating whether an event is open: started and not yet completed.</summary>
    public bool HasOpenEvent
    {
        get
        {
            lock (gate)
            {
                return IsOpen;
            }
        }
    }

    /// <summary>Gets the counters.</summary>
    public RtpTelephoneEventReceiverCounters Counters
    {
        get
        {
            lock (gate)
            {
                return new RtpTelephoneEventReceiverCounters(
                    packets,
                    malformedPackets,
                    unsupportedEventPackets,
                    duplicatePackets,
                    latePackets,
                    eventsReported,
                    eventsWithoutEnd,
                    shortEventsDropped);
            }
        }
    }

    private bool IsOpen => hasEvent && !current.Ended;

    /// <summary>Processes one telephone-event packet.</summary>
    /// <param name="header">The packet's RTP header (SSRC, sequence number, timestamp).</param>
    /// <param name="clockRate">The RTP clock rate of the packet's telephone-event payload type, from its rtpmap.</param>
    /// <param name="payload">The RTP payload.</param>
    /// <returns>What the packet did.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="clockRate"/> is not positive.</exception>
    /// <exception cref="ObjectDisposedException">The receiver is disposed.</exception>
    public RtpTelephoneEventPacketResult Receive(in RtpHeader header, int clockRate, ReadOnlySpan<byte> payload)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockRate);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            packets++;
            long now = timeProvider.GetTimestamp();
            Pending pending = default;
            ExpireLocked(now, ref pending);

            RtpTelephoneEventPacketResult result = ProcessLocked(header, clockRate, payload, now, ref pending);
            UpdateTimerLocked();
            DeliverLocked(ref pending);
            return result;
        }
    }

    /// <summary>
    /// Completes the open event without an end when no packet came for the end timeout. The internal
    /// timer calls this every <see cref="RtpTelephoneEventReceiverOptions.PollInterval"/> while an
    /// event is open; a caller that drives its own clock may call it too.
    /// </summary>
    public void Poll()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            Pending pending = default;
            ExpireLocked(timeProvider.GetTimestamp(), ref pending);
            UpdateTimerLocked();
            DeliverLocked(ref pending);
        }
    }

    /// <summary>Completes the open event now, without an end, for example when the stream closes.</summary>
    public void Flush()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            Pending pending = default;
            if (IsOpen)
            {
                CompleteLocked(endSeen: false, ref pending);
            }

            UpdateTimerLocked();
            DeliverLocked(ref pending);
        }
    }

    /// <summary>Forgets every event, the open one included, without reporting it (for example on a new remote source).</summary>
    public void Reset()
    {
        lock (gate)
        {
            hasEvent = false;
            current = default;
            hasSequence = false;
            highestSequence = 0;
            if (!disposed)
            {
                UpdateTimerLocked();
            }
        }
    }

    /// <summary>Stops the timer. The open event, if any, is not reported; call <see cref="Flush"/> first to report it.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            timer?.Dispose();
            timer = null;
            timerArmed = false;
        }
    }

    private RtpTelephoneEventPacketResult ProcessLocked(
        in RtpHeader header,
        int clockRate,
        ReadOnlySpan<byte> payload,
        long now,
        ref Pending pending)
    {
        if (!RtpTelephoneEvent.TryRead(payload, out RtpTelephoneEvent ev))
        {
            malformedPackets++;
            return RtpTelephoneEventPacketResult.Malformed;
        }

        if (ev.Event > RtpTelephoneEvent.MaxDtmfEvent)
        {
            unsupportedEventPackets++;
            return RtpTelephoneEventPacketResult.UnsupportedEvent;
        }

        if (hasEvent &&
            (current.Ssrc != header.Ssrc ||
             (current.Ended && timeProvider.GetElapsedTime(current.LastUpdate, now) > ReferenceLifetime)))
        {
            // A new source, or a reference too old to compare with: start over.
            if (IsOpen)
            {
                CompleteLocked(endSeen: false, ref pending);
            }

            hasEvent = false;
            hasSequence = false;
        }

        RtpTelephoneEventPacketResult result;
        if (!hasEvent)
        {
            result = StartLocked(header, clockRate, ev, now, ref pending);
        }
        else
        {
            int timestampDelta = (int)(header.Timestamp - current.SegmentTimestamp);
            int sequenceDelta = hasSequence ? (short)(ushort)(header.SequenceNumber - highestSequence) : 1;
            if (timestampDelta < 0)
            {
                latePackets++;
                result = RtpTelephoneEventPacketResult.Late;
            }
            else if (timestampDelta == 0)
            {
                result = SameTimestampLocked(header, clockRate, ev, sequenceDelta, now, ref pending);
            }
            else if (!current.Ended && ev.Event == current.Code && IsSegmentContinuation(timestampDelta))
            {
                current.CompletedSegmentUnits += timestampDelta;
                current.SegmentTimestamp = header.Timestamp;
                current.SegmentDuration = ev.Duration;
                current.Volume = ev.Volume;
                current.LastUpdate = now;
                if (ev.End)
                {
                    CompleteLocked(endSeen: true, ref pending);
                    result = RtpTelephoneEventPacketResult.Ended;
                }
                else
                {
                    result = RtpTelephoneEventPacketResult.SegmentContinued;
                }
            }
            else
            {
                if (IsOpen)
                {
                    CompleteLocked(endSeen: false, ref pending);
                }

                result = StartLocked(header, clockRate, ev, now, ref pending);
            }
        }

        if (!hasSequence || (short)(ushort)(header.SequenceNumber - highestSequence) > 0)
        {
            highestSequence = header.SequenceNumber;
            hasSequence = true;
        }

        return result;
    }

    private RtpTelephoneEventPacketResult SameTimestampLocked(
        in RtpHeader header,
        int clockRate,
        RtpTelephoneEvent ev,
        int sequenceDelta,
        long now,
        ref Pending pending)
    {
        if (sequenceDelta <= 0)
        {
            // Sent before a packet already processed: everything it says is already known.
            if (sequenceDelta == 0)
            {
                duplicatePackets++;
                return RtpTelephoneEventPacketResult.Duplicate;
            }

            latePackets++;
            return RtpTelephoneEventPacketResult.Late;
        }

        if (ev.Event != current.Code)
        {
            // Another digit reusing the timestamp.
            if (IsOpen)
            {
                CompleteLocked(endSeen: false, ref pending);
            }

            return StartLocked(header, clockRate, ev, now, ref pending);
        }

        if (!current.Ended)
        {
            if (ev.Duration > current.SegmentDuration)
            {
                current.SegmentDuration = ev.Duration;
            }

            current.Volume = ev.Volume;
            current.LastUpdate = now;
            if (ev.End)
            {
                CompleteLocked(endSeen: true, ref pending);
                return RtpTelephoneEventPacketResult.Ended;
            }

            return RtpTelephoneEventPacketResult.Updated;
        }

        if (ev.End)
        {
            duplicatePackets++;
            return RtpTelephoneEventPacketResult.Duplicate;
        }

        if (ev.Duration < current.SegmentDuration)
        {
            // Duration regression after the end: the same digit pressed again at the same timestamp.
            return StartLocked(header, clockRate, ev, now, ref pending);
        }

        latePackets++;
        return RtpTelephoneEventPacketResult.Late;
    }

    private RtpTelephoneEventPacketResult StartLocked(
        in RtpHeader header,
        int clockRate,
        RtpTelephoneEvent ev,
        long now,
        ref Pending pending)
    {
        long reportedTicks = ev.Duration * TimeSpan.TicksPerSecond / clockRate;
        current = new EventState
        {
            Ssrc = header.Ssrc,
            StartTimestamp = header.Timestamp,
            SegmentTimestamp = header.Timestamp,
            Code = ev.Event,
            Volume = ev.Volume,
            ClockRate = clockRate,
            SegmentDuration = ev.Duration,
            CompletedSegmentUnits = 0,
            Ended = false,
            StartedAt = timeProvider.GetUtcNow() - TimeSpan.FromTicks(reportedTicks),
            LastUpdate = now
        };
        hasEvent = true;
        if (ev.End)
        {
            CompleteLocked(endSeen: true, ref pending);
            return RtpTelephoneEventPacketResult.Ended;
        }

        return RtpTelephoneEventPacketResult.Started;
    }

    private void ExpireLocked(long now, ref Pending pending)
    {
        if (IsOpen && timeProvider.GetElapsedTime(current.LastUpdate, now) >= endTimeout)
        {
            CompleteLocked(endSeen: false, ref pending);
        }
    }

    private void CompleteLocked(bool endSeen, ref Pending pending)
    {
        current.Ended = true;
        long units = current.CompletedSegmentUnits + current.SegmentDuration;
        var duration = TimeSpan.FromTicks(units * TimeSpan.TicksPerSecond / current.ClockRate);
        if (!endSeen && duration.Ticks < minimumDurationTicks)
        {
            shortEventsDropped++;
            return;
        }

        eventsReported++;
        if (!endSeen)
        {
            eventsWithoutEnd++;
        }

        pending.Add(new RtpTelephoneEventObservation(
            current.Code,
            current.StartedAt,
            duration,
            endSeen,
            current.Ssrc,
            current.StartTimestamp,
            current.Volume));
    }

    private bool IsSegmentContinuation(int timestampDelta)
    {
        int segment = current.SegmentDuration;
        return timestampDelta <= ushort.MaxValue &&
            timestampDelta >= segment &&
            (timestampDelta == segment || timestampDelta == ushort.MaxValue);
    }

    private void UpdateTimerLocked()
    {
        bool open = IsOpen;
        if (open == timerArmed)
        {
            return;
        }

        if (open)
        {
            if (timer is null)
            {
                timer = timeProvider.CreateTimer(
                    static state => ((RtpTelephoneEventReceiver)state!).Poll(),
                    this,
                    pollInterval,
                    pollInterval);
            }
            else
            {
                timer.Change(pollInterval, pollInterval);
            }
        }
        else
        {
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        timerArmed = open;
    }

    private void DeliverLocked(ref Pending pending)
    {
        if (pending.Count > 0)
        {
            completed(pending.First);
        }

        if (pending.Count > 1)
        {
            completed(pending.Second);
        }
    }

    private struct EventState
    {
        public uint Ssrc;
        public uint StartTimestamp;
        public uint SegmentTimestamp;
        public byte Code;
        public byte Volume;
        public int ClockRate;
        public ushort SegmentDuration;
        public long CompletedSegmentUnits;
        public bool Ended;
        public DateTimeOffset StartedAt;
        public long LastUpdate;
    }

    // One packet completes at most two events: the open one (timeout or a newer event) and the one it
    // starts and ends itself.
    private struct Pending
    {
        public int Count;
        public RtpTelephoneEventObservation First;
        public RtpTelephoneEventObservation Second;

        public void Add(in RtpTelephoneEventObservation observation)
        {
            if (Count == 0)
            {
                First = observation;
            }
            else
            {
                Second = observation;
            }

            Count++;
        }
    }
}
