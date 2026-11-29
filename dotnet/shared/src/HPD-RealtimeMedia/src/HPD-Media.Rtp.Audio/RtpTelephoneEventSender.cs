#nullable enable

namespace HPD.Media.Rtp.Audio;

/// <summary>One telephone-event packet a <see cref="RtpTelephoneEventSender"/> produced for one packet-time slot.</summary>
/// <param name="Event">The payload.</param>
/// <param name="Timestamp">The RTP timestamp: the event's start, or the start of the current segment of a long event.</param>
/// <param name="Marker">True for the first packet of the event only (RFC 4733 section 2.5.1.2).</param>
/// <param name="IsLast">True for the last end packet; the sender is idle after it.</param>
public readonly record struct RtpTelephoneEventPacket(RtpTelephoneEvent Event, uint Timestamp, bool Marker, bool IsLast);

/// <summary>
/// The RFC 4733 sending state machine for one event at a time. It does no I/O and keeps no clock: the
/// caller asks for one packet per packet-time slot (from its pacer) and sends it with the audio
/// stream's SSRC and next sequence number.
/// </summary>
/// <remarks>
/// <para>With packet time <c>P</c> and tone duration <c>D</c> in event-clock units, the packets are:</para>
/// <list type="number">
/// <item>Slot 0: marker set, E clear, duration <c>P</c> (pjmedia <c>stream.c:894-900</c>, libre
/// <c>telev.c:299</c>); a tone no longer than one packet time is clamped to <c>D</c> with E set.</item>
/// <item>Each next slot: duration grows by <c>P</c> until it reaches <c>D</c>, where it is clamped
/// to <c>D</c> and E is set.</item>
/// <item>That end packet is sent <c>endPacketCount</c> times in all, one slot apart (RFC 4733 section
/// 2.5.1.4; libre <c>TXC_END = 3</c>, <c>telev.c:48,324-334</c>; pjmedia spaces them too,
/// <c>stream.c:911-926</c>).</item>
/// <item>Every packet carries the event's start timestamp. When a segment's duration reaches 0xFFFF
/// before the event ends, one packet reports 0xFFFF and the next slot starts a new segment at the old segment's
/// timestamp plus 0xFFFF, without a marker (RFC 4733 section 2.5.1.3; a 5 s tone at 48 kHz needs it).</item>
/// <item>After the last end packet the audio timeline continues at <see cref="NextTimestamp"/>, the
/// start plus slots used times <c>P</c> (pjmedia <c>stream.c:1183-1190</c>).</item>
/// </list>
/// <para>An instance is reused for every digit and does not allocate. It is not thread-safe; the caller
/// drives it under its own send gate.</para>
/// </remarks>
public sealed class RtpTelephoneEventSender
{
    /// <summary>The default number of end packets (RFC 4733 section 2.5.1.4: a total of three).</summary>
    public const int DefaultEndPacketCount = 3;

    /// <summary>The largest number of end packets accepted.</summary>
    public const int MaxEndPacketCount = 16;

    /// <summary>The default volume, 10 (-10 dBm0; libre <c>telev.c:51</c>, pjmedia <c>stream.c:2206</c>).</summary>
    public const byte DefaultVolume = 10;

    private Phase phase;
    private byte code;
    private byte volume;
    private uint startTimestamp;
    private int packetUnits;
    private long durationUnits;
    private int endPacketCount;
    private int slots;
    private long segmentOffset;
    private int endsSent;
    private ushort endDuration;
    private uint endTimestamp;
    private ushort lastDuration;
    private uint lastTimestamp;

    private enum Phase
    {
        Idle,
        Growing,
        Ending
    }

    /// <summary>Gets a value indicating whether an event is being sent: started and its last end packet not yet produced.</summary>
    public bool IsActive => phase != Phase.Idle;

    /// <summary>Gets the event code of the current or last event.</summary>
    public byte EventCode => code;

    /// <summary>Gets the RTP timestamp of the current or last event's start.</summary>
    public uint StartTimestamp => startTimestamp;

    /// <summary>Gets the packet time in event-clock units of the current or last event.</summary>
    public int PacketUnits => packetUnits;

    /// <summary>Gets the number of slots (packets) the current or last event has used.</summary>
    public int SlotsUsed => slots;

    /// <summary>
    /// Gets where the audio timeline continues after the event: <see cref="StartTimestamp"/> plus
    /// <see cref="SlotsUsed"/> times <see cref="PacketUnits"/>. Final once the last packet is produced.
    /// </summary>
    public uint NextTimestamp => unchecked(startTimestamp + (uint)((long)slots * packetUnits));

    /// <summary>Converts a duration to RTP clock units, rounded to the nearest unit.</summary>
    /// <param name="duration">The duration; not negative.</param>
    /// <param name="clockRate">The clock rate; positive.</param>
    public static long ToUnits(TimeSpan duration, int clockRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockRate);
        return (long)Math.Round(duration.Ticks * (double)clockRate / TimeSpan.TicksPerSecond, MidpointRounding.AwayFromZero);
    }

    /// <summary>Starts sending one event. The next <see cref="TryGetNextPacket"/> returns its first packet.</summary>
    /// <param name="eventCode">The event code, for example a DTMF digit 0-15.</param>
    /// <param name="startTimestamp">The RTP timestamp of the event: the audio timeline at the event's first slot.</param>
    /// <param name="packetUnits">The packet time in event-clock units (<c>ptime x clock</c>), 1-65535.</param>
    /// <param name="durationUnits">The tone duration in event-clock units, at least 1.</param>
    /// <param name="volume">The volume in -dBm0, 0-63.</param>
    /// <param name="endPacketCount">The number of end packets, 1-16; RFC 4733 recommends 3.</param>
    /// <exception cref="InvalidOperationException">An event is already being sent.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is outside its range.</exception>
    public void Start(
        byte eventCode,
        uint startTimestamp,
        int packetUnits,
        long durationUnits,
        byte volume = DefaultVolume,
        int endPacketCount = DefaultEndPacketCount)
    {
        if (phase != Phase.Idle)
        {
            throw new InvalidOperationException("An event is already being sent; wait for its last packet or call EndNow.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(packetUnits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(packetUnits, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(durationUnits, 1L);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(durationUnits, (long)uint.MaxValue);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, RtpTelephoneEvent.MaxVolume);
        ArgumentOutOfRangeException.ThrowIfLessThan(endPacketCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(endPacketCount, MaxEndPacketCount);

        code = eventCode;
        this.volume = volume;
        this.startTimestamp = startTimestamp;
        this.packetUnits = packetUnits;
        this.durationUnits = durationUnits;
        this.endPacketCount = endPacketCount;
        slots = 0;
        segmentOffset = 0;
        endsSent = 0;
        endDuration = 0;
        endTimestamp = startTimestamp;
        lastDuration = 0;
        lastTimestamp = startTimestamp;
        phase = Phase.Growing;
    }

    /// <summary>Produces the packet for the next slot.</summary>
    /// <param name="packet">The packet when the sender is active.</param>
    /// <returns>False when idle: no event, or the last end packet was already produced.</returns>
    public bool TryGetNextPacket(out RtpTelephoneEventPacket packet)
    {
        switch (phase)
        {
            case Phase.Growing:
                packet = NextGrowingPacket();
                return true;
            case Phase.Ending:
                packet = NextEndPacket(marker: slots == 0);
                return true;
            default:
                packet = default;
                return false;
        }
    }

    /// <summary>
    /// Ends the event early, for example on close or when the direction stops sending (pjmedia
    /// <c>forced_last</c>, <c>stream.c:865,907-909</c>): the remaining packets are the end packets,
    /// carrying the duration already reported, and the caller sends them without waiting for slots.
    /// Before the first packet the event is dropped instead and the sender becomes idle.
    /// </summary>
    public void EndNow()
    {
        if (phase == Phase.Growing)
        {
            if (slots == 0)
            {
                phase = Phase.Idle;
                return;
            }

            endDuration = lastDuration;
            endTimestamp = lastTimestamp;
            phase = Phase.Ending;
        }
    }

    /// <summary>Drops the current event without end packets. The receiver's end timeout completes it.</summary>
    public void Cancel()
    {
        phase = Phase.Idle;
    }

    private RtpTelephoneEventPacket NextGrowingPacket()
    {
        bool marker = slots == 0;
        long elapsed = Math.Min((long)(slots + 1) * packetUnits, durationUnits);
        long segment = elapsed - segmentOffset;
        uint timestamp = unchecked(startTimestamp + (uint)segmentOffset);
        if (segment > ushort.MaxValue || (segment == ushort.MaxValue && elapsed < durationUnits))
        {
            // The segment is full: report its maximum; the next slot opens a new segment.
            segmentOffset += ushort.MaxValue;
            return Emit(new RtpTelephoneEvent(code, false, volume, ushort.MaxValue), timestamp, marker, isLast: false);
        }

        if (elapsed >= durationUnits)
        {
            endDuration = (ushort)segment;
            endTimestamp = timestamp;
            phase = Phase.Ending;
            return NextEndPacket(marker);
        }

        return Emit(new RtpTelephoneEvent(code, false, volume, (ushort)segment), timestamp, marker, isLast: false);
    }

    private RtpTelephoneEventPacket NextEndPacket(bool marker)
    {
        endsSent++;
        bool last = endsSent >= endPacketCount;
        if (last)
        {
            phase = Phase.Idle;
        }

        return Emit(new RtpTelephoneEvent(code, true, volume, endDuration), endTimestamp, marker, last);
    }

    private RtpTelephoneEventPacket Emit(RtpTelephoneEvent ev, uint timestamp, bool marker, bool isLast)
    {
        slots++;
        lastDuration = ev.Duration;
        lastTimestamp = timestamp;
        return new RtpTelephoneEventPacket(ev, timestamp, marker, isLast);
    }
}
