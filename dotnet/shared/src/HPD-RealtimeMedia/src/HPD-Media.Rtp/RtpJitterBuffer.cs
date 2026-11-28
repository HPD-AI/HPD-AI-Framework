#nullable enable

using System.Diagnostics;

namespace HPD.Media.Rtp;

/// <summary>
/// Configures an <see cref="RtpJitterBuffer"/>.
/// </summary>
/// <remarks>
/// The delays satisfy <c>0 &lt; MinDelay &lt;= InitialDelay &lt;= MaxDelay &lt;= 1 s</c> and
/// <see cref="IdleTimeout"/> is positive; <see cref="Validate"/> enforces this, and the
/// <see cref="RtpJitterBuffer"/> constructor calls it.
/// </remarks>
public sealed record RtpJitterBufferOptions
{
    /// <summary>The largest <see cref="MaxDelay"/> the buffer accepts.</summary>
    public static readonly TimeSpan MaxSupportedDelay = TimeSpan.FromSeconds(1);

    /// <summary>Gets the smallest playout delay the adaptive target can reach. The default is 20 ms.</summary>
    public TimeSpan MinDelay { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Gets the largest playout delay. The default is 200 ms.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets the playout delay applied when a stream starts, before any measurement. The default is 60 ms.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>
    /// Gets a value indicating whether the target delay follows the measured network jitter.
    /// When false, the target stays at <see cref="InitialDelay"/>. The default is true.
    /// </summary>
    public bool Adaptive { get; init; } = true;

    /// <summary>
    /// Gets how long the buffer keeps producing playout steps after the last packet arrived.
    /// After this, <see cref="RtpJitterBuffer.TryDequeue"/> returns false and the next packet
    /// restarts buffering. The default is 500 ms.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Throws when the options are out of range: <c>0 &lt; MinDelay &lt;= InitialDelay &lt;= MaxDelay &lt;= 1 s</c>
    /// and <c>IdleTimeout &gt; 0</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public void Validate()
    {
        if (MinDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinDelay), MinDelay, "MinDelay must be positive.");
        }

        if (InitialDelay < MinDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(InitialDelay), InitialDelay, "InitialDelay must be at least MinDelay.");
        }

        if (MaxDelay < InitialDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), MaxDelay, "MaxDelay must be at least InitialDelay.");
        }

        if (MaxDelay > MaxSupportedDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), MaxDelay, "MaxDelay must be at most 1 second.");
        }

        if (IdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout), IdleTimeout, "IdleTimeout must be positive.");
        }
    }
}

/// <summary>
/// Identifies what one playout step of an <see cref="RtpJitterBuffer"/> carries.
/// </summary>
public enum RtpPlayoutKind
{
    /// <summary>A received packet to decode and play.</summary>
    Packet,

    /// <summary>
    /// A frame with no packet to play: a lost packet, or a frame the buffer inserts to stretch playout
    /// (a packet has not arrived yet, or the delay is below the target). The caller conceals it, or recovers
    /// it from <see cref="RtpPlayoutItem.NextPayload"/> when that is present and the codec has forward error
    /// correction. A stretch frame never carries <see cref="RtpPlayoutItem.NextPayload"/>.
    /// </summary>
    Loss,

    /// <summary>
    /// A frame inside a transmission gap (discontinuous transmission or a sender pause) with no loss.
    /// The caller plays silence or comfort noise.
    /// </summary>
    Silence,

    /// <summary>
    /// A received packet the buffer drops to reduce the playout delay. The caller decodes it into a
    /// discard sink so stateful decoders stay in step, and plays nothing for it. It takes no playout time.
    /// </summary>
    Discard,
}

/// <summary>
/// Reports what <see cref="RtpJitterBuffer.Insert"/> did with a packet.
/// </summary>
public enum RtpJitterBufferInsertResult
{
    /// <summary>The packet is buffered for playout.</summary>
    Buffered,

    /// <summary>The packet arrived after its playout step; it is dropped and counted.</summary>
    Late,

    /// <summary>The packet's sequence number is already buffered; it is dropped.</summary>
    Duplicate,

    /// <summary>
    /// The packet starts a new stream (a new SSRC, or a sequence jump beyond the buffer's capacity):
    /// the buffer reset, then buffered the packet. The next playout step is a discontinuity.
    /// </summary>
    Restarted,
}

/// <summary>
/// One playout step produced by <see cref="RtpJitterBuffer.TryDequeue"/>.
/// </summary>
/// <remarks>
/// <see cref="Payload"/> and <see cref="NextPayload"/> refer to the buffer's own storage and stay valid
/// only until the next call on the buffer (<see cref="RtpJitterBuffer.TryDequeue"/>,
/// <see cref="RtpJitterBuffer.Insert"/>, or <see cref="RtpJitterBuffer.Reset"/>).
/// </remarks>
public readonly ref struct RtpPlayoutItem
{
    internal RtpPlayoutItem(
        RtpPlayoutKind kind,
        RtpHeader header,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> nextPayload,
        int durationUnits,
        bool isDiscontinuity)
    {
        Kind = kind;
        Header = header;
        Payload = payload;
        NextPayload = nextPayload;
        DurationUnits = durationUnits;
        IsDiscontinuity = isDiscontinuity;
    }

    /// <summary>Gets what this step carries.</summary>
    public RtpPlayoutKind Kind { get; }

    /// <summary>
    /// Gets the RTP header. For <see cref="RtpPlayoutKind.Packet"/> and <see cref="RtpPlayoutKind.Discard"/>
    /// it is the received header. For <see cref="RtpPlayoutKind.Loss"/> and <see cref="RtpPlayoutKind.Silence"/>
    /// it is synthesized: the stream's SSRC and latest payload type, the expected sequence number, and the
    /// playout timestamp of the step.
    /// </summary>
    public RtpHeader Header { get; }

    /// <summary>Gets the payload of a <see cref="RtpPlayoutKind.Packet"/> or <see cref="RtpPlayoutKind.Discard"/> step; empty otherwise.</summary>
    public ReadOnlySpan<byte> Payload { get; }

    /// <summary>
    /// Gets, for a <see cref="RtpPlayoutKind.Loss"/> step that declares a packet lost, the payload of the
    /// following sequence number when it is buffered (for codecs with in-band forward error correction);
    /// empty otherwise.
    /// </summary>
    public ReadOnlySpan<byte> NextPayload { get; }

    /// <summary>Gets the duration of the step in RTP timestamp units (the buffer's current packet duration).</summary>
    public int DurationUnits { get; }

    /// <summary>Gets a value indicating whether this is the first step after a reset, restart, or idle pause.</summary>
    public bool IsDiscontinuity { get; }
}

/// <summary>
/// A snapshot of an <see cref="RtpJitterBuffer"/>'s delay and counters. Counters are cumulative across
/// <see cref="RtpJitterBuffer.Reset"/>.
/// </summary>
/// <param name="TargetDelay">The playout delay the buffer aims for.</param>
/// <param name="CurrentDelay">
/// The current playout delay: how long after the fastest recently observed arrival a packet is played.
/// Zero when no stream is active.
/// </param>
/// <param name="BufferedPackets">The packets currently held.</param>
/// <param name="PlayedPackets">The <see cref="RtpPlayoutKind.Packet"/> steps produced.</param>
/// <param name="LatePackets">Packets dropped because they arrived after their playout step.</param>
/// <param name="ConcealedFrames">The <see cref="RtpPlayoutKind.Loss"/> steps produced.</param>
/// <param name="FecRecoveredFrames">Loss steps the caller recovered with forward error correction (<see cref="RtpJitterBuffer.ReportFecRecovered"/>).</param>
/// <param name="SilenceFrames">The <see cref="RtpPlayoutKind.Silence"/> steps produced.</param>
/// <param name="DiscardedPackets">The <see cref="RtpPlayoutKind.Discard"/> steps produced.</param>
/// <param name="Underruns">
/// Loss steps that stretched playout (a packet had not arrived yet, or the delay was below the target);
/// they are included in <paramref name="ConcealedFrames"/>.
/// </param>
/// <param name="Restarts">Times a packet restarted the buffer (<see cref="RtpJitterBufferInsertResult.Restarted"/>).</param>
public readonly record struct RtpJitterBufferStatistics(
    TimeSpan TargetDelay,
    TimeSpan CurrentDelay,
    int BufferedPackets,
    long PlayedPackets,
    long LatePackets,
    long ConcealedFrames,
    long FecRecoveredFrames,
    long SilenceFrames,
    long DiscardedPackets,
    long Underruns,
    long Restarts);

/// <summary>
/// A codec-free adaptive jitter buffer for one RTP audio stream. It copies packets into preallocated
/// slots on arrival and releases them on a playout timeline as packet, loss, silence, and discard steps.
/// </summary>
/// <remarks>
/// <para>
/// Timestamps are <see cref="Stopwatch"/> ticks (<see cref="Stopwatch.GetTimestamp"/>) supplied by the caller.
/// The instance is not thread-safe; the owner serializes every call. After the first packets fix the
/// packet duration and the slot ring exists, <see cref="Insert"/> and <see cref="TryDequeue"/> do not allocate.
/// </para>
/// <para>
/// The caller drives playout by calling <see cref="TryDequeue"/> periodically (for example every 10 ms)
/// and handling every step it returns until it returns false:
/// <see cref="RtpPlayoutKind.Packet"/> decodes and plays; <see cref="RtpPlayoutKind.Loss"/> conceals
/// (or recovers from <see cref="RtpPlayoutItem.NextPayload"/>); <see cref="RtpPlayoutKind.Silence"/> plays
/// silence or comfort noise; <see cref="RtpPlayoutKind.Discard"/> decodes into a discard sink and plays nothing.
/// </para>
/// <para>
/// The target delay is the 95th percentile of the measured delay variation plus one packet duration,
/// clamped to <see cref="RtpJitterBufferOptions.MinDelay"/>..<see cref="RtpJitterBufferOptions.MaxDelay"/>,
/// and moves only when it changes by more than 10 ms. The current delay follows the target:
/// </para>
/// <list type="bullet">
/// <item>Below the target, a missing packet stretches playout by one frame instead of being declared lost,
/// a transmission gap is lengthened by one frame per step, and, after 200 ms below the target with packets
/// on hand, one stretch frame is inserted (at most one per 200 ms).</item>
/// <item>At or above the target, a missing packet with later packets buffered is declared lost, and an
/// empty buffer is a transmission gap (discontinuous transmission or a sender pause) that produces silence.</item>
/// <item>After 200 ms above the target by more than max(packet duration, 20 ms), one silence frame is
/// skipped; above it by more than max(2 x packet duration, 60 ms) with no silence to skip, one packet is
/// discarded (at most one adjustment per 200 ms).</item>
/// </list>
/// <para>
/// The slot ring holds the next power of two of (MaxDelay + 100 ms) / packet duration slots (at least 8)
/// and is allocated once, when two consecutive packets fix the packet duration (or at the first playout
/// step, which assumes 20 ms). Later duration changes are adopted after two consecutive agreeing
/// observations; the ring keeps its size.
/// </para>
/// </remarks>
public sealed class RtpJitterBuffer
{
    private const int StagingCapacity = 8;
    private const int TransitWindowSize = 128;
    private const int WarmupPackets = 50;
    private const double Forgetting = 0.995;
    private const double Quantile = 0.95;
    private const long EmptySlot = long.MinValue;
    private const long NoTime = long.MinValue;

    private readonly RtpJitterBufferOptions options;
    private readonly int maxPayloadBytes;
    private readonly long frequency;
    private readonly long minDelayTicks;
    private readonly long maxDelayTicks;
    private readonly long initialDelayTicks;
    private readonly long idleTicks;
    private readonly long bucketTicks;
    private readonly long hysteresisTicks;
    private readonly long sustainTicks;
    private readonly long ticks20ms;
    private readonly long ticks60ms;
    private readonly long ringHeadroomTicks;
    private readonly long maxDelayUnits;
    private readonly long minFrameUnits;
    private readonly long maxFrameUnits;
    private readonly long fallbackFrameUnits;
    private readonly double[] histogram;
    private readonly long[] transitWindow = new long[TransitWindowSize];
    private readonly SlotRing staging;
    private SlotRing? main;

    // Stream state.
    private bool hasStream;
    private uint ssrc;
    private byte payloadType;
    private long highestSeq;
    private long lastTs;
    private long referenceTs;
    private bool durationFixed;
    private long duration;
    private long candidateDuration;

    // Timeline: the next step is due at baseTick + UnitsToTicks(outputUnits).
    private bool started;
    private bool paused;
    private bool emittedAny;
    private bool pendingDiscontinuity;
    private long nextSeq;
    private long nextPlayTs;
    private long baseTick;
    private long outputUnits;
    private long lastArrival;
    private long aboveSince = NoTime;
    private long belowSince = NoTime;

    // Delay estimation.
    private int transitCount;
    private int transitIndex;
    private long minTransit;
    private double histogramTotal;
    private int samples;
    private long targetTicks;

    // Counters.
    private int buffered;
    private long played;
    private long late;
    private long concealed;
    private long fecRecovered;
    private long silence;
    private long discarded;
    private long underruns;
    private long restarts;

    /// <summary>
    /// Initializes a new instance of the <see cref="RtpJitterBuffer"/> class.
    /// </summary>
    /// <param name="options">The buffer options; validated with <see cref="RtpJitterBufferOptions.Validate"/>.</param>
    /// <param name="clockRate">The RTP clock rate of the stream, in Hz.</param>
    /// <param name="maxPayloadBytes">The largest payload the buffer accepts; each slot holds this many bytes.</param>
    public RtpJitterBuffer(RtpJitterBufferOptions options, int clockRate, int maxPayloadBytes = 1500)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        this.options = options;
        ClockRate = clockRate;
        this.maxPayloadBytes = maxPayloadBytes;
        frequency = Stopwatch.Frequency;
        minDelayTicks = ToStopwatchTicks(options.MinDelay);
        maxDelayTicks = ToStopwatchTicks(options.MaxDelay);
        initialDelayTicks = ToStopwatchTicks(options.InitialDelay);
        idleTicks = ToStopwatchTicks(options.IdleTimeout);
        bucketTicks = ToStopwatchTicks(TimeSpan.FromMilliseconds(5));
        hysteresisTicks = ToStopwatchTicks(TimeSpan.FromMilliseconds(10));
        sustainTicks = ToStopwatchTicks(TimeSpan.FromMilliseconds(200));
        ticks20ms = ToStopwatchTicks(TimeSpan.FromMilliseconds(20));
        ticks60ms = ToStopwatchTicks(TimeSpan.FromMilliseconds(60));
        ringHeadroomTicks = ToStopwatchTicks(TimeSpan.FromMilliseconds(100));
        maxDelayUnits = TicksToUnits(maxDelayTicks);
        minFrameUnits = Math.Max(1, clockRate / 400);  // 2.5 ms
        maxFrameUnits = Math.Max(minFrameUnits, clockRate * 120L / 1000);
        fallbackFrameUnits = Math.Max(minFrameUnits, clockRate / 50);  // 20 ms
        histogram = new double[(int)((maxDelayTicks + bucketTicks - 1) / bucketTicks) + 1];
        staging = new SlotRing(StagingCapacity, maxPayloadBytes);
        targetTicks = initialDelayTicks;
    }

    /// <summary>Gets the RTP clock rate of the stream, in Hz.</summary>
    public int ClockRate { get; }

    /// <summary>Gets a snapshot of the buffer's delay and counters.</summary>
    public RtpJitterBufferStatistics Statistics => new(
        ToTimeSpan(targetTicks),
        hasStream && !paused ? ToTimeSpan(CurrentDelayTicks()) : TimeSpan.Zero,
        buffered,
        played,
        late,
        concealed,
        fecRecovered,
        silence,
        discarded,
        underruns,
        restarts);

    private SlotRing Ring => main ?? staging;

    /// <summary>
    /// Copies a received packet into the buffer.
    /// </summary>
    /// <param name="header">The packet's RTP header.</param>
    /// <param name="payload">The packet's payload; copied, not retained.</param>
    /// <param name="arrivalTimestamp">The arrival time in <see cref="Stopwatch"/> ticks.</param>
    /// <returns>What the buffer did with the packet.</returns>
    /// <exception cref="ArgumentException"><paramref name="payload"/> is larger than the buffer's maximum payload size.</exception>
    public RtpJitterBufferInsertResult Insert(in RtpHeader header, ReadOnlySpan<byte> payload, long arrivalTimestamp)
    {
        if (payload.Length > maxPayloadBytes)
        {
            throw new ArgumentException("The payload is larger than the buffer's maximum payload size.", nameof(payload));
        }

        RtpJitterBufferInsertResult result = RtpJitterBufferInsertResult.Buffered;
        if (hasStream && header.Ssrc != ssrc)
        {
            ResetCore();
            restarts++;
            result = RtpJitterBufferInsertResult.Restarted;
        }

        if (!hasStream)
        {
            StartStream(header, payload, arrivalTimestamp);
            return result;
        }

        payloadType = header.PayloadType;
        long seq = highestSeq + (short)(header.SequenceNumber - (ushort)highestSeq);
        long ts = lastTs + (int)(header.Timestamp - (uint)lastTs);

        if (paused)
        {
            // The stream went idle; this packet starts buffering again on a fresh timeline.
            Ring.Clear();
            buffered = 0;
            paused = false;
            highestSeq = seq;
            lastTs = ts;
            StartTimeline(seq, ts, arrivalTimestamp + targetTicks);
            Store(seq, ts, header, payload);
            FeedDelay(ts, arrivalTimestamp);
            lastArrival = arrivalTimestamp;
            return result;
        }

        SlotRing ring = Ring;
        if (seq < nextSeq)
        {
            if (started || highestSeq - seq >= ring.Capacity)
            {
                late++;
                FeedDelay(ts, arrivalTimestamp);
                lastArrival = arrivalTimestamp;
                return RtpJitterBufferInsertResult.Late;
            }

            // Still buffering: an earlier packet moves the start of the timeline back.
            baseTick -= UnitsToTicks(nextPlayTs - ts);
            nextPlayTs = ts;
            nextSeq = seq;
        }
        else if (seq - nextSeq >= ring.Capacity)
        {
            ResetCore();
            restarts++;
            StartStream(header, payload, arrivalTimestamp);
            return RtpJitterBufferInsertResult.Restarted;
        }

        int index = ring.Index(seq);
        long occupant = ring.Seq[index];
        if (occupant == seq)
        {
            lastArrival = arrivalTimestamp;
            return RtpJitterBufferInsertResult.Duplicate;
        }

        if (occupant != EmptySlot)
        {
            buffered--;
        }

        Store(seq, ts, header, payload);
        if (seq > highestSeq)
        {
            highestSeq = seq;
            lastTs = ts;
        }

        ObserveNeighbors(seq, ts);
        FeedDelay(ts, arrivalTimestamp);
        lastArrival = arrivalTimestamp;
        return result;
    }

    /// <summary>
    /// Produces the next playout step that is due at <paramref name="nowTimestamp"/>.
    /// </summary>
    /// <param name="nowTimestamp">The current time in <see cref="Stopwatch"/> ticks.</param>
    /// <param name="item">The step; its spans stay valid until the next call on the buffer.</param>
    /// <returns>
    /// True when a step is due; false when nothing is due yet, no stream is active, or the stream has been
    /// idle longer than <see cref="RtpJitterBufferOptions.IdleTimeout"/>.
    /// </returns>
    public bool TryDequeue(long nowTimestamp, out RtpPlayoutItem item)
    {
        item = default;
        if (!hasStream || paused)
        {
            return false;
        }

        if (nowTimestamp - lastArrival > idleTicks)
        {
            paused = true;
            Ring.Clear();
            buffered = 0;
            aboveSince = NoTime;
            return false;
        }

        while (true)
        {
            long due = baseTick + UnitsToTicks(outputUnits);
            if (nowTimestamp < due)
            {
                return false;
            }

            if (!durationFixed)
            {
                FixDuration(fallbackFrameUnits);
            }

            SlotRing ring = Ring;
            long frame = duration;
            long half = frame / 2;
            long frameTicks = UnitsToTicks(frame);
            long level = CurrentDelayTicks();
            bool sustained = UpdateAbove(level, due, frameTicks);
            bool below = level < targetTicks && level < maxDelayTicks;
            bool belowSustained = UpdateBelow(below, due);
            RtpHeader stepHeader = new()
            {
                PayloadType = payloadType,
                SequenceNumber = (ushort)nextSeq,
                Timestamp = (uint)nextPlayTs,
                Ssrc = ssrc,
            };

            int index = ring.Index(nextSeq);
            if (ring.Seq[index] == nextSeq)
            {
                long delta = ring.Ts[index] - nextPlayTs;
                if (delta < -half)
                {
                    if (-delta <= maxDelayUnits)
                    {
                        // Its playout step already passed (filled by silence): drop it as late.
                        ring.Seq[index] = EmptySlot;
                        buffered--;
                        late++;
                        nextSeq++;
                        continue;
                    }

                    // The timestamp moved backwards beyond any plausible lateness: resynchronize on it.
                    nextPlayTs = ring.Ts[index];
                    ResetDelayEstimation();
                    pendingDiscontinuity = true;
                    delta = 0;
                }

                if (delta <= half && belowSustained)
                {
                    // Below target for a while with the packet on hand: stretch playout one frame.
                    outputUnits += frame;
                    underruns++;
                    concealed++;
                    belowSince = due;
                    item = Emit(RtpPlayoutKind.Loss, stepHeader, default, default, frame);
                    return true;
                }

                if (delta <= half)
                {
                    bool discard = sustained && level > targetTicks + Math.Max(2 * frameTicks, ticks60ms);
                    RtpHeader header = ring.Header[index];
                    ReadOnlySpan<byte> payload = ring.Payload(index);
                    nextPlayTs = ring.Ts[index] + frame;
                    ring.Seq[index] = EmptySlot;
                    buffered--;
                    nextSeq++;
                    if (discard)
                    {
                        discarded++;
                        aboveSince = due;
                        item = Emit(RtpPlayoutKind.Discard, header, payload, default, frame);
                    }
                    else
                    {
                        outputUnits += frame;
                        played++;
                        item = Emit(RtpPlayoutKind.Packet, header, payload, default, frame);
                    }

                    return true;
                }

                // The next packet is further ahead with no sequence gap: a transmission gap.
                if (sustained)
                {
                    nextPlayTs += frame;
                    aboveSince = due;
                    continue;
                }

                if (!below)
                {
                    nextPlayTs += frame;
                }

                outputUnits += frame;
                silence++;
                item = Emit(RtpPlayoutKind.Silence, stepHeader, default, default, frame);
                return true;
            }

            if (below)
            {
                // Below target: wait for the packet by stretching playout one frame.
                outputUnits += frame;
                underruns++;
                concealed++;
                item = Emit(RtpPlayoutKind.Loss, stepHeader, default, default, frame);
                return true;
            }

            if (buffered > 0)
            {
                long earliest = FindEarliestAfter(ring, nextSeq);
                if (earliest != EmptySlot && ring.Ts[ring.Index(earliest)] <= nextPlayTs + half)
                {
                    // The missing packets' time is already played out; continue at the earliest buffered packet.
                    nextSeq = earliest;
                    continue;
                }

                int nextIndex = ring.Index(nextSeq + 1);
                ReadOnlySpan<byte> nextPayload = ring.Seq[nextIndex] == nextSeq + 1 ? ring.Payload(nextIndex) : default;
                nextSeq++;
                nextPlayTs += frame;
                outputUnits += frame;
                concealed++;
                item = Emit(RtpPlayoutKind.Loss, stepHeader, default, nextPayload, frame);
                return true;
            }

            // Nothing buffered and the delay is at or above target: the sender paused (DTX or a gap).
            if (sustained)
            {
                nextPlayTs += frame;
                aboveSince = due;
                continue;
            }

            nextPlayTs += frame;
            outputUnits += frame;
            silence++;
            item = Emit(RtpPlayoutKind.Silence, stepHeader, default, default, frame);
            return true;
        }
    }

    /// <summary>
    /// Records that the caller recovered a <see cref="RtpPlayoutKind.Loss"/> step with forward error correction.
    /// </summary>
    public void ReportFecRecovered() => fecRecovered++;

    /// <summary>
    /// Drops every buffered packet and the delay measurements and returns the target delay to
    /// <see cref="RtpJitterBufferOptions.InitialDelay"/>. The next packet starts a new stream, and the next
    /// step after it is a discontinuity. Counters are kept; the slot storage is reused.
    /// </summary>
    public void Reset() => ResetCore();

    private void ResetCore()
    {
        Ring.Clear();
        buffered = 0;
        hasStream = false;
        paused = false;
        started = false;
        pendingDiscontinuity = emittedAny;
        candidateDuration = 0;
        aboveSince = NoTime;
        ResetDelayEstimation();
        targetTicks = initialDelayTicks;
    }

    private void StartStream(in RtpHeader header, ReadOnlySpan<byte> payload, long arrival)
    {
        hasStream = true;
        paused = false;
        ssrc = header.Ssrc;
        payloadType = header.PayloadType;
        highestSeq = (1L << 16) + header.SequenceNumber;
        lastTs = (1L << 32) + header.Timestamp;
        referenceTs = lastTs;
        StartTimeline(highestSeq, lastTs, arrival + targetTicks);
        Store(highestSeq, lastTs, header, payload);
        FeedDelay(lastTs, arrival);
        lastArrival = arrival;
    }

    private void StartTimeline(long seq, long ts, long dueTick)
    {
        nextSeq = seq;
        nextPlayTs = ts;
        baseTick = dueTick;
        outputUnits = 0;
        started = false;
        aboveSince = NoTime;
        belowSince = NoTime;
        if (emittedAny)
        {
            pendingDiscontinuity = true;
        }
    }

    private void Store(long seq, long ts, in RtpHeader header, ReadOnlySpan<byte> payload)
    {
        SlotRing ring = Ring;
        int index = ring.Index(seq);
        ring.Seq[index] = seq;
        ring.Ts[index] = ts;
        ring.Header[index] = header;
        ring.Length[index] = payload.Length;
        payload.CopyTo(ring.Slot(index));
        buffered++;
    }

    private RtpPlayoutItem Emit(RtpPlayoutKind kind, RtpHeader header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> nextPayload, long frame)
    {
        bool discontinuity = pendingDiscontinuity;
        pendingDiscontinuity = false;
        started = true;
        emittedAny = true;
        return new RtpPlayoutItem(kind, header, payload, nextPayload, (int)frame, discontinuity);
    }

    private bool UpdateBelow(bool below, long due)
    {
        if (!below)
        {
            belowSince = NoTime;
            return false;
        }

        if (belowSince == NoTime)
        {
            belowSince = due;
        }

        return due - belowSince >= sustainTicks;
    }

    private bool UpdateAbove(long level, long due, long frameTicks)
    {
        if (level > targetTicks + Math.Max(frameTicks, ticks20ms))
        {
            if (aboveSince == NoTime)
            {
                aboveSince = due;
            }

            return due - aboveSince >= sustainTicks;
        }

        aboveSince = NoTime;
        return false;
    }

    // The playout delay relative to the fastest arrival in the transit window:
    // (due time of nextPlayTs) - (arrival time a packet with timestamp nextPlayTs would have on the fastest path).
    private long CurrentDelayTicks()
    {
        if (transitCount == 0)
        {
            return targetTicks;
        }

        long due = baseTick + UnitsToTicks(outputUnits);
        return due - UnitsToTicks(nextPlayTs - referenceTs) - minTransit;
    }

    private static long FindEarliestAfter(SlotRing ring, long seq)
    {
        for (long candidate = seq + 1; candidate < seq + ring.Capacity; candidate++)
        {
            if (ring.Seq[ring.Index(candidate)] == candidate)
            {
                return candidate;
            }
        }

        return EmptySlot;
    }

    private void ObserveNeighbors(long seq, long ts)
    {
        SlotRing ring = Ring;
        int previous = ring.Index(seq - 1);
        if (ring.Seq[previous] == seq - 1)
        {
            ObserveDelta(ts - ring.Ts[previous]);
        }

        // Observing may have replaced the staging ring with the main ring.
        ring = Ring;
        int next = ring.Index(seq + 1);
        if (ring.Seq[next] == seq + 1)
        {
            ObserveDelta(ring.Ts[next] - ts);
        }
    }

    private void ObserveDelta(long delta)
    {
        if (delta < minFrameUnits || delta > maxFrameUnits)
        {
            return;
        }

        if (!durationFixed)
        {
            FixDuration(delta);
            return;
        }

        if (delta == duration)
        {
            candidateDuration = 0;
            return;
        }

        // A different duration is adopted once two consecutive observations agree.
        if (delta == candidateDuration)
        {
            duration = delta;
            candidateDuration = 0;
        }
        else
        {
            candidateDuration = delta;
        }
    }

    private void FixDuration(long units)
    {
        durationFixed = true;
        duration = units;
        candidateDuration = 0;
        if (main is not null)
        {
            return;
        }

        long spanUnits = TicksToUnits(maxDelayTicks + ringHeadroomTicks);
        long slots = Math.Max(StagingCapacity, (spanUnits + units - 1) / units);
        int capacity = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)slots);
        SlotRing ring = new(capacity, maxPayloadBytes);
        for (int i = 0; i < staging.Capacity; i++)
        {
            long seq = staging.Seq[i];
            if (seq == EmptySlot)
            {
                continue;
            }

            int index = ring.Index(seq);
            ring.Seq[index] = seq;
            ring.Ts[index] = staging.Ts[i];
            ring.Header[index] = staging.Header[i];
            ring.Length[index] = staging.Length[i];
            staging.Payload(i).CopyTo(ring.Slot(index));
            staging.Seq[i] = EmptySlot;
        }

        main = ring;
    }

    private void FeedDelay(long ts, long arrival)
    {
        long transit = arrival - UnitsToTicks(ts - referenceTs);
        if (transitCount < TransitWindowSize)
        {
            transitWindow[transitIndex] = transit;
            transitIndex = (transitIndex + 1) & (TransitWindowSize - 1);
            minTransit = transitCount == 0 ? transit : Math.Min(minTransit, transit);
            transitCount++;
        }
        else
        {
            long evicted = transitWindow[transitIndex];
            transitWindow[transitIndex] = transit;
            transitIndex = (transitIndex + 1) & (TransitWindowSize - 1);
            if (transit <= minTransit)
            {
                minTransit = transit;
            }
            else if (evicted == minTransit)
            {
                long min = long.MaxValue;
                for (int i = 0; i < TransitWindowSize; i++)
                {
                    min = Math.Min(min, transitWindow[i]);
                }

                minTransit = min;
            }
        }

        if (!options.Adaptive)
        {
            return;
        }

        long variation = transit - minTransit;
        double[] buckets = histogram;
        for (int i = 0; i < buckets.Length; i++)
        {
            double value = buckets[i] * Forgetting;
            buckets[i] = value < 1e-9 ? 0 : value;
        }

        int bucket = (int)Math.Min(variation / bucketTicks, buckets.Length - 1);
        buckets[bucket] += 1;
        histogramTotal = (histogramTotal * Forgetting) + 1;
        samples++;
        if (samples < WarmupPackets)
        {
            return;
        }

        long frameTicks = UnitsToTicks(durationFixed ? duration : fallbackFrameUnits);
        long candidate = Math.Clamp(QuantileTicks() + frameTicks, minDelayTicks, maxDelayTicks);
        if (Math.Abs(candidate - targetTicks) > hysteresisTicks)
        {
            targetTicks = candidate;
        }
    }

    private long QuantileTicks()
    {
        double[] buckets = histogram;
        double needed = Quantile * histogramTotal;
        double cumulative = 0;
        for (int i = 0; i < buckets.Length; i++)
        {
            double weight = buckets[i];
            if (weight > 0 && cumulative + weight >= needed)
            {
                double fraction = (needed - cumulative) / weight;
                return (long)((i + fraction) * bucketTicks);
            }

            cumulative += weight;
        }

        return maxDelayTicks;
    }

    private void ResetDelayEstimation()
    {
        Array.Clear(histogram);
        histogramTotal = 0;
        samples = 0;
        transitCount = 0;
        transitIndex = 0;
        minTransit = 0;
    }

    private long UnitsToTicks(long units) => (long)((Int128)units * frequency / ClockRate);

    private long TicksToUnits(long ticks) => (long)((Int128)ticks * ClockRate / frequency);

    private long ToStopwatchTicks(TimeSpan value) => (long)((Int128)value.Ticks * frequency / TimeSpan.TicksPerSecond);

    private TimeSpan ToTimeSpan(long stopwatchTicks) => TimeSpan.FromTicks((long)((Int128)stopwatchTicks * TimeSpan.TicksPerSecond / frequency));

    private sealed class SlotRing
    {
        private readonly int stride;
        private readonly int mask;

        public SlotRing(int capacity, int stride)
        {
            Capacity = capacity;
            mask = capacity - 1;
            this.stride = stride;
            Seq = new long[capacity];
            Ts = new long[capacity];
            Length = new int[capacity];
            Header = new RtpHeader[capacity];
            Data = new byte[capacity * stride];
            Array.Fill(Seq, EmptySlot);
        }

        public int Capacity { get; }

        public long[] Seq { get; }

        public long[] Ts { get; }

        public int[] Length { get; }

        public RtpHeader[] Header { get; }

        public byte[] Data { get; }

        public int Index(long seq) => (int)(seq & mask);

        public Span<byte> Slot(int index) => Data.AsSpan(index * stride, stride);

        public ReadOnlySpan<byte> Payload(int index) => new(Data, index * stride, Length[index]);

        public void Clear() => Array.Fill(Seq, EmptySlot);
    }
}
