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
    /// Gets how long the buffer keeps producing playout steps after the last packet arrived. What it holds then still plays.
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
/// Reports what <see cref="RtpJitterBuffer.Insert"/> or <see cref="RtpJitterBuffer.MarkSkipped"/> did with a packet.
/// </summary>
public enum RtpJitterBufferInsertResult
{
    /// <summary>
    /// The packet is buffered for playout, or, for <see cref="RtpJitterBuffer.MarkSkipped"/>, its sequence
    /// number is recorded as one that playout steps over.
    /// </summary>
    Buffered,

    /// <summary>
    /// The packet arrived after its playout step (or, for <see cref="RtpJitterBuffer.MarkSkipped"/>, after
    /// playout passed its sequence number); it is dropped. Late audio packets are counted in
    /// <see cref="RtpJitterBufferStatistics.LatePackets"/>; late skipped sequence numbers are not.
    /// </summary>
    Late,

    /// <summary>The packet's sequence number is already buffered or already marked skipped; it is dropped.</summary>
    Duplicate,

    /// <summary>
    /// The packet starts a new stream (a new SSRC, or a forward sequence jump within 3000 that leaves every
    /// buffered packet more than the buffer's capacity behind): the buffer reset, then buffered the packet. The next playout step is a discontinuity.
    /// </summary>
    Restarted,

    /// <summary>
    /// The packet's sequence number is out of the stream's range (more than 3000 ahead of the highest one
    /// received or more than 100 behind it, RFC 3550 appendix A.1), or its timestamp is out of step with its
    /// arrival time by more than the larger of <see cref="RtpJitterBufferOptions.MaxDelay"/> and 100 ms. The
    /// buffer holds it as the possible first packet of a restarted sequence or timestamp space. When the next
    /// packet continues it, the stream resynchronizes (<see cref="Resynchronized"/>) and the held packet plays;
    /// when a packet of the current stream arrives first, the held packet is dropped and counted in
    /// <see cref="RtpJitterBufferStatistics.StrayPackets"/>.
    /// </summary>
    OutOfRange,

    /// <summary>
    /// The packet continues a held <see cref="OutOfRange"/> packet: the sender restarted its sequence or
    /// timestamp space (an SFU resuming a track, a B2BUA switching media). The buffer moved the new space onto
    /// its playout timeline after the packets it already holds, so the held packet and this one play without
    /// being late, and counted <see cref="RtpJitterBufferStatistics.Resyncs"/>. The first step of the new space
    /// is a discontinuity.
    /// </summary>
    Resynchronized,
}

/// <summary>
/// One playout step produced by <see cref="RtpJitterBuffer.TryDequeue"/>.
/// </summary>
/// <remarks>
/// <see cref="Payload"/> and <see cref="NextPayload"/> refer to the buffer's own storage and stay valid
/// only until the next call on the buffer (<see cref="RtpJitterBuffer.TryDequeue"/>,
/// <see cref="RtpJitterBuffer.Insert"/>, <see cref="RtpJitterBuffer.MarkSkipped"/>, or <see cref="RtpJitterBuffer.Reset"/>).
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
/// <param name="BufferedPackets">
/// The audio packets currently held. Sequence numbers recorded by <see cref="RtpJitterBuffer.MarkSkipped"/> are not counted.
/// </param>
/// <param name="PlayedPackets">The <see cref="RtpPlayoutKind.Packet"/> steps produced.</param>
/// <param name="LatePackets">
/// Packets dropped because they arrived after their playout step, or because newer ones needed their place in the
/// buffer (a burst after a stall, or a sequence jump).
/// </param>
/// <param name="ConcealedFrames">The <see cref="RtpPlayoutKind.Loss"/> steps produced.</param>
/// <param name="FecRecoveredFrames">Loss steps the caller recovered with forward error correction (<see cref="RtpJitterBuffer.ReportFecRecovered"/>).</param>
/// <param name="SilenceFrames">The <see cref="RtpPlayoutKind.Silence"/> steps produced.</param>
/// <param name="DiscardedPackets">The <see cref="RtpPlayoutKind.Discard"/> steps produced.</param>
/// <param name="Underruns">
/// Loss steps that stretched playout (a packet had not arrived yet, or the delay was below the target);
/// they are included in <paramref name="ConcealedFrames"/>.
/// </param>
/// <param name="Restarts">Times a packet restarted the buffer (<see cref="RtpJitterBufferInsertResult.Restarted"/>).</param>
/// <param name="Resyncs">
/// Times the stream resynchronized onto a restarted sequence or timestamp space of the same SSRC
/// (<see cref="RtpJitterBufferInsertResult.Resynchronized"/>).
/// </param>
/// <param name="StrayPackets">
/// Audio packets held as <see cref="RtpJitterBufferInsertResult.OutOfRange"/> that no packet continued; they
/// are dropped without playing.
/// </param>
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
    long Restarts,
    long Resyncs = 0,
    long StrayPackets = 0);

/// <summary>
/// A codec-free adaptive jitter buffer for one RTP audio stream. It copies packets into preallocated
/// slots on arrival and releases them on a playout timeline as packet, loss, silence, and discard steps.
/// </summary>
/// <remarks>
/// <para>
/// Timestamps are <see cref="Stopwatch"/> ticks (<see cref="Stopwatch.GetTimestamp"/>) supplied by the caller.
/// The instance is not thread-safe; the owner serializes every call. After the first packets fix the
/// packet duration and the slot ring exists, <see cref="Insert"/>, <see cref="MarkSkipped"/>, and
/// <see cref="TryDequeue"/> do not allocate.
/// </para>
/// <para>
/// Packets of the same SSRC that carry no audio (RFC 4733 telephone events, RFC 3389 comfort noise, or an
/// unknown payload type) share the stream's sequence space. The caller reports each of them with
/// <see cref="MarkSkipped"/> so playout steps over its sequence number without a <see cref="RtpPlayoutKind.Loss"/>
/// step (see <see cref="MarkSkipped"/> for the rules).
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
/// empty buffer is a transmission gap (discontinuous transmission or a sender pause) that produces silence. When
/// the next packet shows that it was delayed instead (its timestamp continues the audio before the silence),
/// playout goes back to it, so a stalled sender or path raises the delay instead of losing its audio.</item>
/// <item>After 200 ms above the target by more than max(packet duration, 20 ms), one silence frame is
/// skipped; above it by more than max(2 x packet duration, 60 ms) with no silence to skip, one packet is
/// discarded (at most one adjustment per 200 ms).</item>
/// </list>
/// <para>
/// Sequence numbers are validated as in RFC 3550 appendix A.1 (MAX_DROPOUT 3000, MAX_MISORDER 100, two
/// sequential packets to accept a new space). A packet more than 3000 ahead of the highest sequence number or
/// more than 100 behind it, or an audio packet whose timestamp is out of step with its arrival time by more than
/// the larger of <see cref="RtpJitterBufferOptions.MaxDelay"/> and 100 ms (measured against the fastest recent
/// arrival), is held as <see cref="RtpJitterBufferInsertResult.OutOfRange"/>. When the next sequence number of
/// the new space arrives, the stream resynchronizes: the new sequence space continues after the highest
/// sequence number held, its timestamps keep their spacing and are moved, when they are out of step, to follow
/// the arrival time, and both packets play after the packets already buffered
/// (<see cref="RtpJitterBufferInsertResult.Resynchronized"/>). A held packet that nothing continues is dropped.
/// Validation applies while playout runs; after <see cref="RtpJitterBufferOptions.IdleTimeout"/> the next
/// packet starts a fresh timeline whatever its sequence number and timestamp.
/// </para>
/// <para>
/// A packet that is late by more than that, but whose timestamp is as far ahead as its sequence number, is not held:
/// the network held it back, or the sender paused without advancing its timestamps, and the stream resynchronizes to
/// it at once. When the burst that follows a stall holds more than the buffer does, the oldest packets are dropped as
/// late and playout goes on with the newest.
/// </para>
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
    private const long NoResync = long.MaxValue;

    // RFC 3550 appendix A.1.
    private const int MaxDropout = 3000;
    private const int MaxMisorder = 100;
    private const int SequenceModulus = 1 << 16;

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
    private readonly long timestampJumpTicks;
    private readonly long minFrameUnits;
    private readonly long maxFrameUnits;
    private readonly long fallbackFrameUnits;
    private readonly double[] histogram;
    private readonly long[] transitWindow = new long[TransitWindowSize];
    private readonly SlotRing staging;
    private readonly byte[] heldPayload;
    private SlotRing? main;

    // The mapping of the sender's current sequence and timestamp space onto the buffer's: added to every
    // received sequence number and timestamp. Zero until a resynchronization moves a new space onto the timeline.
    private ushort seqShift;
    private uint tsShift;
    private long resyncAtSeq = NoResync;

    // RFC 3550 appendix A.1 probation: the packet that may start a restarted space (bad_seq is heldNextSeq).
    private bool holdExpecting;
    private ushort heldNextSeq;
    private bool holdHasPacket;
    private bool heldIsAudio;
    private RtpHeader heldHeader;
    private int heldLength;
    private long heldArrival;

    // Stream state. A stream can exist before its first audio packet (hasAudio false): it then holds only
    // skipped sequence numbers and stays paused until audio arrives.
    private bool hasStream;
    private bool hasAudio;
    private uint ssrc;
    private byte payloadType;
    private long highestSeq;
    private long lastTs;
    private long lastTsSeq;
    private long referenceTs;
    private bool durationFixed;
    private long duration;
    private long candidateDuration;

    // Timeline: the next step is due at baseTick + UnitsToTicks(outputUnits).
    private bool started;
    private bool paused;
    private bool emittedAny;
    private bool pendingDiscontinuity;
    private bool inSkipRun;

    // How far silence on an empty buffer moved nextPlayTs since the last packet or loss step.
    private long gapUnits;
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
    private int skipsBuffered;
    private long played;
    private long late;
    private long concealed;
    private long fecRecovered;
    private long silence;
    private long discarded;
    private long underruns;
    private long restarts;
    private long resyncs;
    private long strays;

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
        timestampJumpTicks = Math.Max(maxDelayTicks, ringHeadroomTicks);
        minFrameUnits = Math.Max(1, clockRate / 400);  // 2.5 ms
        maxFrameUnits = Math.Max(minFrameUnits, clockRate * 120L / 1000);
        fallbackFrameUnits = Math.Max(minFrameUnits, clockRate / 50);  // 20 ms
        histogram = new double[(int)((maxDelayTicks + bucketTicks - 1) / bucketTicks) + 1];
        staging = new SlotRing(StagingCapacity, maxPayloadBytes);
        heldPayload = new byte[maxPayloadBytes];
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
        restarts,
        resyncs,
        strays);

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

        switch (Validate(header, audio: true, arrivalTimestamp, out bool sequenceJump))
        {
            case Verdict.Hold:
                Hold(header, payload, audio: true, arrivalTimestamp);
                return RtpJitterBufferInsertResult.OutOfRange;
            case Verdict.Resync:
                Resynchronize(header, payload, audio: true, sequenceJump, arrivalTimestamp);
                return RtpJitterBufferInsertResult.Resynchronized;
            default:
                return InsertCore(header, payload, arrivalTimestamp);
        }
    }

    private RtpJitterBufferInsertResult InsertCore(in RtpHeader header, ReadOnlySpan<byte> payload, long arrivalTimestamp)
    {
        RtpJitterBufferInsertResult result = RtpJitterBufferInsertResult.Buffered;
        payloadType = header.PayloadType;
        long seq = ExtendSeq(header.SequenceNumber);
        long ts = ExtendTs(header.Timestamp);

        if (paused)
        {
            // The stream went idle, or this is its first audio packet after skipped sequence numbers: this
            // packet starts buffering on a fresh timeline. Skipped sequence numbers that follow it are kept.
            paused = false;
            highestSeq = Math.Max(seq, KeepSkipsAfter(seq));
            if (!hasAudio)
            {
                hasAudio = true;
                referenceTs = ts;
            }

            // The sender's timestamps may not have kept pace with the pause (or restarted): the fastest
            // arrival is measured afresh on the new timeline. The delay histogram and target carry on.
            ResetTransitWindow();

            lastTs = ts;
            lastTsSeq = seq;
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
        else if (seq - nextSeq >= ring.Capacity && !TryMakeRoom(ring, seq))
        {
            late += buffered;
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

        Evict(ring, index);
        Store(seq, ts, header, payload);
        if (seq > highestSeq)
        {
            highestSeq = seq;
            lastTs = ts;
            lastTsSeq = seq;
        }

        ObserveNeighbors(seq, ts);
        FeedDelay(ts, arrivalTimestamp);
        lastArrival = arrivalTimestamp;
        return result;
    }

    /// <summary>
    /// Records that a packet of the stream carried no audio (an RFC 4733 telephone event, RFC 3389 comfort
    /// noise, or an unknown payload type sharing the stream's sequence space), so playout steps over its
    /// sequence number.
    /// </summary>
    /// <param name="header">The packet's RTP header. Only the SSRC and sequence number are used.</param>
    /// <param name="arrivalTimestamp">The arrival time in <see cref="Stopwatch"/> ticks.</param>
    /// <returns>What the buffer did with the sequence number.</returns>
    /// <remarks>
    /// <para>
    /// The sequence number takes a zero-length slot. When playout reaches it, <see cref="TryDequeue"/> steps
    /// over it without producing a step and without using playout time; it is never declared lost. The
    /// packet's timestamp, payload type, and arrival time do not feed the delay estimate or the packet
    /// duration, and the synthesized headers of later loss and silence steps keep the audio payload type.
    /// </para>
    /// <para>
    /// The packet counts as an arrival: a stream whose audio is suppressed while telephone events or comfort
    /// noise arrive does not pause after <see cref="RtpJitterBufferOptions.IdleTimeout"/>. While playout is
    /// inside a run of skipped sequence numbers (from a skipped sequence number until the next audio packet
    /// plays), a step that waits for a packet below the target delay is <see cref="RtpPlayoutKind.Silence"/>
    /// instead of a <see cref="RtpPlayoutKind.Loss"/> underrun. A missing sequence number that is followed by
    /// a skipped one, or that falls inside such a run, is stepped over as well instead of being declared lost:
    /// it presumably carried the same non-audio payload (for example a lost RFC 4733 end packet). A missing
    /// sequence number between two audio packets is still declared lost.
    /// </para>
    /// <para>
    /// Duplicates, late arrivals, wraparound, reordering, SSRC changes, sequence jumps beyond the buffer's
    /// capacity, and out-of-range sequence numbers (held, then resynchronized or dropped) are handled as by
    /// <see cref="Insert"/>; the timestamp is not validated. Before the stream's first audio packet (or while it is
    /// paused after <see cref="RtpJitterBufferOptions.IdleTimeout"/>) the skipped sequence numbers are kept
    /// without starting playout; the first audio packet starts playout and keeps those that follow it. A
    /// skipped sequence number changes no statistics counter except <see cref="RtpJitterBufferStatistics.Restarts"/>
    /// when it restarts the stream and <see cref="RtpJitterBufferStatistics.Resyncs"/> when it resynchronizes it.
    /// </para>
    /// </remarks>
    public RtpJitterBufferInsertResult MarkSkipped(in RtpHeader header, long arrivalTimestamp)
    {
        RtpJitterBufferInsertResult result = RtpJitterBufferInsertResult.Buffered;
        if (hasStream && header.Ssrc != ssrc)
        {
            ResetCore();
            restarts++;
            result = RtpJitterBufferInsertResult.Restarted;
        }

        if (!hasStream)
        {
            StartSkipOnlyStream(header, arrivalTimestamp);
            return result;
        }

        switch (Validate(header, audio: false, arrivalTimestamp, out bool sequenceJump))
        {
            case Verdict.Hold:
                Hold(header, default, audio: false, arrivalTimestamp);
                return RtpJitterBufferInsertResult.OutOfRange;
            case Verdict.Resync:
                Resynchronize(header, default, audio: false, sequenceJump, arrivalTimestamp);
                return RtpJitterBufferInsertResult.Resynchronized;
            default:
                return MarkSkippedCore(header, arrivalTimestamp);
        }
    }

    private RtpJitterBufferInsertResult MarkSkippedCore(in RtpHeader header, long arrivalTimestamp)
    {
        long seq = ExtendSeq(header.SequenceNumber);
        lastArrival = arrivalTimestamp;
        SlotRing ring = Ring;
        if (paused)
        {
            // No playout timeline: keep the skipped sequence numbers near the highest one seen.
            return highestSeq - seq >= ring.Capacity
                ? RtpJitterBufferInsertResult.Late
                : StoreSkip(seq);
        }

        if (seq < nextSeq)
        {
            if (started || highestSeq - seq >= ring.Capacity)
            {
                return RtpJitterBufferInsertResult.Late;
            }

            // Still buffering: kept in case an earlier audio packet moves the start of the timeline back.
        }
        else if (seq - nextSeq >= ring.Capacity && !TryMakeRoom(ring, seq))
        {
            late += buffered;
            ResetCore();
            restarts++;
            StartSkipOnlyStream(header, arrivalTimestamp);
            return RtpJitterBufferInsertResult.Restarted;
        }

        return StoreSkip(seq);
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

        // Not while audio is held: a receiver that stood still comes here before the packets that arrived meanwhile are inserted.
        if (buffered == 0 && nowTimestamp - lastArrival > idleTicks)
        {
            paused = true;
            ClearRing();
            DropHeld();
            holdExpecting = false;
            resyncAtSeq = NoResync;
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

            if (nextSeq >= resyncAtSeq)
            {
                // Playout reached the first sequence number of a resynchronized space.
                pendingDiscontinuity = true;
                resyncAtSeq = NoResync;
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
                SequenceNumber = (ushort)((ushort)nextSeq - seqShift),
                Timestamp = (uint)nextPlayTs - tsShift,
                Ssrc = ssrc,
            };

            int index = ring.Index(nextSeq);
            if (ring.Seq[index] == nextSeq && ring.Skip[index])
            {
                // A sequence number that carried no audio: step over it without using playout time.
                ring.Seq[index] = EmptySlot;
                skipsBuffered--;
                nextSeq++;
                inSkipRun = true;
                continue;
            }

            if (ring.Seq[index] == nextSeq)
            {
                long delta = ring.Ts[index] - nextPlayTs;
                if (delta < -half && -delta <= gapUnits + half &&
                    level - UnitsToTicks(delta) <= maxDelayTicks + frameTicks)
                {
                    // The silence that filled its step took an empty buffer for a sender pause, but this is the
                    // next sequence number and its timestamp says the sender never paused: it was delayed.
                    // Playout goes back to it, which raises the delay by the wait; nothing is lost.
                    nextPlayTs = ring.Ts[index];
                    gapUnits = 0;
                    continue;
                }

                if (delta < -half)
                {
                    // Its playout step already passed, and going back to it would exceed the maximum delay: drop
                    // it as late. A timestamp that jumped backwards never gets here: Insert holds it and
                    // resynchronizes on its successor.
                    ring.Seq[index] = EmptySlot;
                    buffered--;
                    late++;
                    nextSeq++;
                    continue;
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
                    gapUnits = 0;
                    ring.Seq[index] = EmptySlot;
                    buffered--;
                    nextSeq++;
                    inSkipRun = false;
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

            long earliest = buffered > 0 || skipsBuffered > 0 ? FindEarliestAfter(ring, nextSeq) : EmptySlot;
            bool earliestIsSkip = earliest != EmptySlot && ring.Skip[ring.Index(earliest)];
            if (below)
            {
                // Below target: wait for the packet by stretching playout one frame. Inside a run of
                // non-audio packets the stretch is silence, not a loss.
                outputUnits += frame;
                if (inSkipRun || earliestIsSkip)
                {
                    silence++;
                    item = Emit(RtpPlayoutKind.Silence, stepHeader, default, default, frame);
                    return true;
                }

                underruns++;
                concealed++;
                item = Emit(RtpPlayoutKind.Loss, stepHeader, default, default, frame);
                return true;
            }

            if (earliest != EmptySlot && (earliestIsSkip || inSkipRun))
            {
                // The missing sequence numbers lead into, or close, a run of non-audio packets: step over
                // them without a loss; playout time stays with the timestamps of the audio around them.
                nextSeq = earliest;
                continue;
            }

            if (buffered > 0)
            {
                if (earliest != EmptySlot && ring.Ts[ring.Index(earliest)] <= nextPlayTs + half)
                {
                    // The missing packets' time is already played out; continue at the earliest buffered packet.
                    nextSeq = earliest;
                    continue;
                }

                int nextIndex = ring.Index(nextSeq + 1);
                ReadOnlySpan<byte> nextPayload = ring.Seq[nextIndex] == nextSeq + 1 && !ring.Skip[nextIndex]
                    ? ring.Payload(nextIndex)
                    : default;
                nextSeq++;
                nextPlayTs += frame;
                gapUnits = 0;
                outputUnits += frame;
                concealed++;
                item = Emit(RtpPlayoutKind.Loss, stepHeader, default, nextPayload, frame);
                return true;
            }

            // Nothing buffered and the delay is at or above target: the sender paused (DTX or a gap),
            // or its next packet is late; gapUnits lets that packet undo the guess.
            if (sustained)
            {
                nextPlayTs += frame;
                gapUnits += frame;
                aboveSince = due;
                continue;
            }

            nextPlayTs += frame;
            gapUnits += frame;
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
        ClearRing();
        hasStream = false;
        hasAudio = false;
        inSkipRun = false;
        paused = false;
        started = false;
        pendingDiscontinuity = emittedAny;
        candidateDuration = 0;
        aboveSince = NoTime;
        holdExpecting = false;
        holdHasPacket = false;
        ResetDelayEstimation();
        targetTicks = initialDelayTicks;
    }

    private void StartStream(in RtpHeader header, ReadOnlySpan<byte> payload, long arrival)
    {
        hasStream = true;
        hasAudio = true;
        paused = false;
        ResetSpaceMapping();
        ssrc = header.Ssrc;
        payloadType = header.PayloadType;
        highestSeq = (1L << 16) + header.SequenceNumber;
        lastTs = (1L << 32) + header.Timestamp;
        lastTsSeq = highestSeq;
        referenceTs = lastTs;
        StartTimeline(highestSeq, lastTs, arrival + targetTicks);
        Store(highestSeq, lastTs, header, payload);
        FeedDelay(lastTs, arrival);
        lastArrival = arrival;
    }

    // A stream that has seen only skipped sequence numbers: no timeline until the first audio packet.
    private void StartSkipOnlyStream(in RtpHeader header, long arrival)
    {
        hasStream = true;
        hasAudio = false;
        paused = true;
        ResetSpaceMapping();
        ssrc = header.Ssrc;
        highestSeq = (1L << 16) + header.SequenceNumber;
        StoreSkip(highestSeq);
        lastArrival = arrival;
    }

    // A new stream takes the sender's sequence numbers and timestamps as they are, with nothing held.
    private void ResetSpaceMapping()
    {
        seqShift = 0;
        tsShift = 0;
        resyncAtSeq = NoResync;
        holdExpecting = false;
        holdHasPacket = false;
    }

    // The sequence number in the buffer's extended space, relative to the highest one received.
    private long ExtendSeq(ushort sequenceNumber) =>
        highestSeq + (short)((ushort)(sequenceNumber + seqShift) - (ushort)highestSeq);

    // The timestamp in the buffer's extended space, relative to the highest audio packet's.
    private long ExtendTs(uint timestamp)
    {
        uint mapped = timestamp + tsShift;
        return hasAudio ? lastTs + (int)(mapped - (uint)lastTs) : (1L << 32) + mapped;
    }

    // How far a packet's transit is from the fastest recent one; near zero, up to the network jitter, when the
    // sender's timestamps keep pace with its sending.
    private long TransitDeviation(long ts, long arrival) => arrival - UnitsToTicks(ts - referenceTs) - minTransit;

    /// <summary>
    /// RFC 3550 appendix A.1 for a packet of the stream's SSRC while playout runs: accepts it, holds it as the
    /// possible start of a restarted space (bad_seq), or resynchronizes when it is the next packet of the held one.
    /// An audio packet that is the new highest is also held when its timestamp is out of step with its arrival.
    /// </summary>
    private Verdict Validate(in RtpHeader header, bool audio, long arrival, out bool sequenceJump)
    {
        sequenceJump = false;
        if (paused)
        {
            return Verdict.Accept;
        }

        int udelta = (ushort)((ushort)(header.SequenceNumber + seqShift) - (ushort)highestSeq);
        sequenceJump = udelta >= MaxDropout && udelta <= SequenceModulus - MaxMisorder;

        // Within MAX_MISORDER behind (or equal to the highest), sequence numbers alone cannot tell a restart from
        // reordering; the timestamp can. A reordered or duplicated audio packet is no newer than the audio packet
        // with the highest sequence number; a packet of a restarted space that landed at or behind it is newer.
        sequenceJump |= audio && hasAudio && (udelta == 0 || udelta > SequenceModulus - MaxMisorder) &&
            highestSeq + (short)udelta <= lastTsSeq && ExtendTs(header.Timestamp) > lastTs;
        bool timestampJump = !sequenceJump && audio && hasAudio && transitCount > 0 && udelta is > 0 and < MaxDropout &&
            Math.Abs(TransitDeviation(ExtendTs(header.Timestamp), arrival)) > timestampJumpTicks;
        if (timestampJump && IsInStep(header))
        {
            // Late, but its sequence number and timestamp both continue the stream: the network held it back, or the
            // sender paused without advancing its timestamps. It is no stray, so nothing needs to vouch for it.
            DropHeld();
            holdExpecting = false;
            return Verdict.Resync;
        }

        if (!sequenceJump && !timestampJump)
        {
            // A packet of the current space: a held packet that nothing continued is a stray. The expected
            // sequence number stays (RFC 3550 bad_seq), so a restart interleaved with late packets still resynchronizes.
            DropHeld();
            return Verdict.Accept;
        }

        return holdExpecting && header.SequenceNumber == heldNextSeq && ContinuesHeld(header, audio, arrival)
            ? Verdict.Resync
            : Verdict.Hold;
    }

    // The timestamp is as far after the highest audio packet's as the sequence number is.
    private bool IsInStep(in RtpHeader header) =>
        durationFixed && ExtendTs(header.Timestamp) - lastTs == (ExtendSeq(header.SequenceNumber) - lastTsSeq) * duration;

    // Two audio packets belong to one space when their timestamp spacing matches their arrival spacing.
    private bool ContinuesHeld(in RtpHeader header, bool audio, long arrival)
    {
        if (!holdHasPacket || !audio || !heldIsAudio)
        {
            return true;
        }

        long spacing = UnitsToTicks((int)(header.Timestamp - heldHeader.Timestamp));
        return Math.Abs(arrival - heldArrival - spacing) <= timestampJumpTicks;
    }

    private void Hold(in RtpHeader header, ReadOnlySpan<byte> payload, bool audio, long arrival)
    {
        DropHeld();
        holdExpecting = true;
        heldNextSeq = (ushort)(header.SequenceNumber + 1);
        holdHasPacket = true;
        heldIsAudio = audio;
        heldHeader = header;
        heldLength = payload.Length;
        heldArrival = arrival;
        payload.CopyTo(heldPayload);
        lastArrival = arrival;
    }

    private void DropHeld()
    {
        if (holdHasPacket && heldIsAudio)
        {
            strays++;
        }

        holdHasPacket = false;
    }

    /// <summary>
    /// Moves the sender's restarted space onto the timeline after the highest sequence number held, then
    /// inserts the held packet (when still held) and <paramref name="header"/>'s packet.
    /// </summary>
    private void Resynchronize(in RtpHeader header, ReadOnlySpan<byte> payload, bool audio, bool sequenceJump, long arrival)
    {
        bool replay = holdHasPacket;
        holdExpecting = false;
        holdHasPacket = false;

        // The first sequence number of the new space is the held packet's (this packet continues it). When the
        // held packet was dropped, its sequence number still takes its place and plays as a loss.
        ushort anchor = (ushort)(header.SequenceNumber - 1);
        if (sequenceJump)
        {
            seqShift = (ushort)((ushort)(highestSeq + 1) - anchor);
        }

        long anchorSeq = ExtendSeq(anchor);
        if (replay && heldIsAudio)
        {
            RebaseTimestamp(heldHeader.Timestamp, heldArrival, anchorSeq);
        }
        else if (audio)
        {
            RebaseTimestamp(header.Timestamp, arrival, anchorSeq + 1);
        }

        resyncs++;
        resyncAtSeq = anchorSeq;
        if (replay)
        {
            if (heldIsAudio)
            {
                InsertCore(heldHeader, heldPayload.AsSpan(0, heldLength), heldArrival);
            }
            else
            {
                MarkSkippedCore(heldHeader, heldArrival);
            }
        }

        if (audio)
        {
            InsertCore(header, payload, arrival);
        }
        else
        {
            MarkSkippedCore(header, arrival);
        }
    }

    /// <summary>
    /// Keeps the sender's timestamps when the packet at <paramref name="seq"/> is in step with its arrival;
    /// otherwise moves them so that packet's transit matches the latest packet's, on the frame grid after the
    /// highest audio timestamp. The delay measurements then carry on undisturbed.
    /// </summary>
    private void RebaseTimestamp(uint timestamp, long arrival, long seq)
    {
        if (!hasAudio || transitCount == 0 ||
            Math.Abs(TransitDeviation(ExtendTs(timestamp), arrival)) <= timestampJumpTicks)
        {
            return;
        }

        long frame = durationFixed ? duration : fallbackFrameUnits;
        long latestTransit = transitWindow[(transitIndex - 1) & (TransitWindowSize - 1)];
        long wanted = referenceTs + TicksToUnits(arrival - latestTransit);
        long frames = Math.Max(Math.Max(1, seq - highestSeq), (long)Math.Round((double)(wanted - lastTs) / frame));
        tsShift = (uint)(lastTs + (frames * frame)) - timestamp;
    }

    /// <summary>
    /// A burst after a stall can hold more than the ring does. Drops the oldest packets as late, so playout goes on with
    /// the newest ones. Returns false, changing nothing, when no buffered packet would be left: the sequence jumped.
    /// </summary>
    private bool TryMakeRoom(SlotRing ring, long seq)
    {
        long first = seq - ring.Capacity + 1;
        long earliest = long.MaxValue;
        for (int i = 0; i < ring.Capacity; i++)
        {
            if (ring.Seq[i] >= first && !ring.Skip[i])
            {
                earliest = Math.Min(earliest, ring.Seq[i]);
            }
        }

        if (earliest == long.MaxValue)
        {
            return false;
        }

        for (int i = 0; i < ring.Capacity; i++)
        {
            if (ring.Seq[i] != EmptySlot && ring.Seq[i] < first)
            {
                late += ring.Skip[i] ? 0 : 1;
                Evict(ring, i);
            }
        }

        // The steps before the earliest packet are kept for packets still to come.
        nextSeq = first;
        nextPlayTs = ring.Ts[ring.Index(earliest)] - ((earliest - first) * (durationFixed ? duration : fallbackFrameUnits));
        gapUnits = 0;
        pendingDiscontinuity |= emittedAny;
        return true;
    }

    private RtpJitterBufferInsertResult StoreSkip(long seq)
    {
        SlotRing ring = Ring;
        int index = ring.Index(seq);
        if (ring.Seq[index] == seq)
        {
            return RtpJitterBufferInsertResult.Duplicate;
        }

        Evict(ring, index);
        ring.Seq[index] = seq;
        ring.Ts[index] = 0;
        ring.Length[index] = 0;
        ring.Skip[index] = true;
        skipsBuffered++;
        if (seq > highestSeq)
        {
            highestSeq = seq;
        }

        return RtpJitterBufferInsertResult.Buffered;
    }

    // Before a fresh timeline starts at seq: drops every slot except skipped sequence numbers in
    // (seq, seq + capacity) and returns the highest one kept, or seq when none is kept.
    private long KeepSkipsAfter(long seq)
    {
        SlotRing ring = Ring;
        long highest = seq;
        for (int i = 0; i < ring.Capacity; i++)
        {
            long slotSeq = ring.Seq[i];
            if (slotSeq == EmptySlot)
            {
                continue;
            }

            if (ring.Skip[i] && slotSeq > seq && slotSeq - seq < ring.Capacity)
            {
                highest = Math.Max(highest, slotSeq);
                continue;
            }

            Evict(ring, i);
        }

        return highest;
    }

    private void Evict(SlotRing ring, int index)
    {
        if (ring.Seq[index] == EmptySlot)
        {
            return;
        }

        if (ring.Skip[index])
        {
            skipsBuffered--;
        }
        else
        {
            buffered--;
        }

        ring.Seq[index] = EmptySlot;
    }

    private void ClearRing()
    {
        Ring.Clear();
        buffered = 0;
        skipsBuffered = 0;
    }

    private void StartTimeline(long seq, long ts, long dueTick)
    {
        nextSeq = seq;
        nextPlayTs = ts;
        gapUnits = 0;
        baseTick = dueTick;
        outputUnits = 0;
        started = false;
        inSkipRun = false;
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
        ring.Skip[index] = false;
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

    // The earliest occupied slot (audio or skipped) after seq within the ring's window.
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
        if (ring.Seq[previous] == seq - 1 && !ring.Skip[previous])
        {
            ObserveDelta(ts - ring.Ts[previous]);
        }

        // Observing may have replaced the staging ring with the main ring.
        ring = Ring;
        int next = ring.Index(seq + 1);
        if (ring.Seq[next] == seq + 1 && !ring.Skip[next])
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
            ring.Skip[index] = staging.Skip[i];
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
        ResetTransitWindow();
    }

    private void ResetTransitWindow()
    {
        transitCount = 0;
        transitIndex = 0;
        minTransit = 0;
    }

    private long UnitsToTicks(long units) => (long)((Int128)units * frequency / ClockRate);

    private long TicksToUnits(long ticks) => (long)((Int128)ticks * ClockRate / frequency);

    private long ToStopwatchTicks(TimeSpan value) => (long)((Int128)value.Ticks * frequency / TimeSpan.TicksPerSecond);

    private TimeSpan ToTimeSpan(long stopwatchTicks) => TimeSpan.FromTicks((long)((Int128)stopwatchTicks * TimeSpan.TicksPerSecond / frequency));

    private enum Verdict
    {
        Accept,
        Hold,
        Resync,
    }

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
            Skip = new bool[capacity];
            Data = new byte[capacity * stride];
            Array.Fill(Seq, EmptySlot);
        }

        public int Capacity { get; }

        public long[] Seq { get; }

        public long[] Ts { get; }

        public int[] Length { get; }

        public RtpHeader[] Header { get; }

        // True for a zero-length slot recorded by MarkSkipped.
        public bool[] Skip { get; }

        public byte[] Data { get; }

        public int Index(long seq) => (int)(seq & mask);

        public Span<byte> Slot(int index) => Data.AsSpan(index * stride, stride);

        public ReadOnlySpan<byte> Payload(int index) => new(Data, index * stride, Length[index]);

        public void Clear() => Array.Fill(Seq, EmptySlot);
    }
}
