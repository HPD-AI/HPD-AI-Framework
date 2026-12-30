#nullable enable

using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>What <see cref="RtpNackTracker.OnPacket"/> found about an arrival.</summary>
internal enum NackArrivalKind : byte
{
    /// <summary>The first packet of the stream: nothing is missing before it.</summary>
    First,

    /// <summary>A packet ahead of the newest: the sequence numbers between are missing now.</summary>
    Advanced,

    /// <summary>A packet behind the newest that was missing (requested or not yet): it is no longer missing.</summary>
    Recovered,

    /// <summary>A packet already seen: a duplicate.</summary>
    Duplicate,

    /// <summary>A packet so far behind the newest that nothing is known of it (more than <see cref="RtpNackTracker.WindowSize"/> behind).</summary>
    TooOld
}

/// <summary>The result of one arrival at a <see cref="RtpNackTracker"/>.</summary>
/// <param name="Kind">What the packet was.</param>
/// <param name="WasRequested">The packet had been requested at least once before it arrived.</param>
/// <param name="Overflow">The arrival made the list overflow: it was cleared, and the stream needs a key frame (design section 3.4).</param>
internal readonly record struct NackArrival(NackArrivalKind Kind, bool WasRequested, bool Overflow);

/// <summary>
/// The NACK state of one remote media SSRC (design section 3.4, RFC 4585 section 6.2.1): which sequence numbers are missing, when each was
/// first missed and last requested, and which have arrived (so that a recovered duplicate is known).
/// </summary>
/// <remarks>
/// <para>
/// <b>Detection.</b> A gap is found on the packet that reveals it (RFC 3550 appendix A.1 extends the 16-bit numbers), and its numbers are
/// <i>due at once</i>: libwebrtc's reorder delay is dead code (<c>is_retransmitted</c> is hard-coded, <c>nack_requester.cc:128-142</c>), so there
/// is none here. A number is requested again every <c>retry interval</c> (<c>max(RTT, 40 ms)</c>, chosen by the caller) until it arrives,
/// until the repair horizon since it was first missed (nothing is requested past it), or until it was requested
/// <see cref="MaximumRequests"/> times (the backstop, decision R6).
/// </para>
/// <para>
/// <b>Bounds.</b> Numbers more than <see cref="MaximumAge"/> behind the newest are forgotten, and a list of more than
/// <see cref="MaximumListSize"/> is cleared (<c>nack_requester.cc:34-41</c>); the clearing is an overflow the owner turns into a key frame
/// request. The list is kept in extended sequence order, so a NACK built from it is sorted and wrap-aware.
/// </para>
/// <para>
/// Not thread-safe: the receive-feedback component owns it under its lock. No arrival allocates once the arrays have grown to the largest list.
/// </para>
/// </remarks>
internal sealed class RtpNackTracker
{
    /// <summary>The most numbers the list holds (<c>kMaxNackPackets</c>).</summary>
    public const int MaximumListSize = 1000;

    /// <summary>The oldest a missing number may be, in sequence numbers behind the newest (<c>kMaxPacketAge</c>).</summary>
    public const int MaximumAge = 10_000;

    /// <summary>The most times one number is requested: a backstop under the repair horizon (design decision R6).</summary>
    public const int MaximumRequests = 25;

    /// <summary>How many sequence numbers behind the newest an arrival is recognized as a duplicate: a power of two, below 2^15.</summary>
    public const int WindowSize = 16384;

    private const int InitialCapacity = 64;

    // How many requested numbers are remembered, by their low bits: a power of two, above MaximumListSize, so that one full list fits.
    private const int RememberedRequests = 1024;

    private readonly ulong[] received = new ulong[WindowSize / 64];

    // In each slot the extended number last requested there, plus one, so that 0 is none.
    private readonly long[] asked = new long[RememberedRequests];
    private Entry[] entries = new Entry[InitialCapacity];
    private int count;
    private bool initialized;
    private long highest;

    /// <summary>Creates the tracker of one SSRC.</summary>
    /// <param name="ssrc">The remote media SSRC.</param>
    /// <param name="receiver">The receiver the SSRC is routed to: its repair horizon and counters apply.</param>
    public RtpNackTracker(uint ssrc, RtpReceiver receiver)
    {
        Ssrc = ssrc;
        Receiver = receiver;
    }

    /// <summary>Gets the SSRC the tracker is about.</summary>
    public uint Ssrc { get; }

    /// <summary>Gets the receiver the SSRC is routed to.</summary>
    public RtpReceiver Receiver { get; }

    /// <summary>Gets or sets the SSRC of the stream's RTX stream when it is known (signaled or learned), else 0.</summary>
    public uint RtxSsrc { get; set; }

    /// <summary>Gets the numbers missing now.</summary>
    public int MissingCount => count;

    /// <summary>Records an arrival and returns what it was.</summary>
    /// <param name="sequenceNumber">The packet's sequence number (the OSN, for a recovered packet).</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    public NackArrival OnPacket(ushort sequenceNumber, long now)
    {
        if (!initialized)
        {
            initialized = true;
            highest = sequenceNumber;
            SetBit(highest);
            return new NackArrival(NackArrivalKind.First, false, false);
        }

        long extended = RtpDemultiplexer.Extend(highest, sequenceNumber);
        if (extended > highest)
        {
            bool overflow = AddGap(highest + 1, extended, now);
            AdvanceWindow(extended);
            highest = extended;
            return new NackArrival(NackArrivalKind.Advanced, false, overflow);
        }

        if (extended == highest)
        {
            return new NackArrival(NackArrivalKind.Duplicate, false, false);
        }

        if (highest - extended >= WindowSize)
        {
            return new NackArrival(NackArrivalKind.TooOld, false, false);
        }

        if (GetBit(extended))
        {
            return new NackArrival(NackArrivalKind.Duplicate, false, false);
        }

        SetBit(extended);
        int index = IndexOf(extended);
        if (index < 0)
        {
            // Not in the list: never missed (the list was cleared, or it is older than the age cap).
            return new NackArrival(NackArrivalKind.Recovered, false, false);
        }

        bool requested = entries[index].Requests > 0;
        RemoveAt(index);
        return new NackArrival(NackArrivalKind.Recovered, requested, false);
    }

    /// <summary>Whether the sequence number was requested at least once and is still missing.</summary>
    public bool HasOutstandingRequest(ushort sequenceNumber)
    {
        if (!initialized)
        {
            return false;
        }

        int index = IndexOf(RtpDemultiplexer.Extend(highest, sequenceNumber));
        return index >= 0 && entries[index].Requests > 0;
    }

    /// <summary>
    /// Whether the sequence number was requested, whether or not it has arrived or been given up since: an answer to it may still come, twice
    /// or late (RFC 4588 section 6.3 allows a request to be answered more than once). The newest thousand requests are remembered.
    /// </summary>
    public bool WasRequested(ushort sequenceNumber)
    {
        if (!initialized)
        {
            return false;
        }

        long extended = RtpDemultiplexer.Extend(highest, sequenceNumber);
        return asked[extended & (RememberedRequests - 1)] == extended + 1;
    }

    /// <summary>Forgets the missing numbers before <paramref name="sequenceNumber"/>: they are no longer requested.</summary>
    public void RemoveBefore(ushort sequenceNumber)
    {
        if (!initialized)
        {
            return;
        }

        long first = RtpDemultiplexer.Extend(highest, sequenceNumber);
        int drop = 0;
        while (drop < count && entries[drop].Extended < first)
        {
            drop++;
        }

        if (drop > 0)
        {
            Array.Copy(entries, drop, entries, 0, count - drop);
            count -= drop;
        }
    }

    /// <summary>Forgets what is missing and what was seen, as for a new remote.</summary>
    public void Clear()
    {
        count = 0;
        initialized = false;
        Array.Clear(received);
        Array.Clear(asked);
    }

    /// <summary>
    /// Takes the numbers due now: never requested, or last requested at least <paramref name="retryTicks"/> ago. Numbers whose horizon passed
    /// (<paramref name="horizonTicks"/> since first missed), or that were requested <see cref="MaximumRequests"/> times, are forgotten first.
    /// </summary>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <param name="retryTicks">The interval between two requests of one number.</param>
    /// <param name="horizonTicks">How long a number is worth requesting.</param>
    /// <param name="requests">Where the due numbers go, in ascending extended order; it holds at least <see cref="MaximumListSize"/>.</param>
    /// <param name="slots">The entry index of each request, for <see cref="MarkRequested"/> (valid until the list changes).</param>
    /// <param name="retried">Set when a due number had been requested before: an earlier round got no answer.</param>
    /// <param name="expired">The numbers dropped for the horizon or the backstop.</param>
    /// <returns>The number of requests written.</returns>
    public int CollectDue(long now, long retryTicks, long horizonTicks, Span<RtpRepairRequest> requests, Span<int> slots, out bool retried, out int expired)
    {
        retried = false;
        expired = 0;
        int taken = 0;
        int kept = 0;
        for (int i = 0; i < count; i++)
        {
            Entry entry = entries[i];
            if (now - entry.FirstAt >= horizonTicks || entry.Requests >= MaximumRequests)
            {
                expired++;
                continue;
            }

            entries[kept] = entry;
            if (entry.LastRequestAt == long.MinValue || now - entry.LastRequestAt >= retryTicks)
            {
                requests[taken] = new RtpRepairRequest { MediaSsrc = Ssrc, SequenceNumber = (ushort)entry.Extended };
                slots[taken] = kept;
                retried |= entry.Requests > 0;
                taken++;
            }

            kept++;
        }

        count = kept;
        return taken;
    }

    /// <summary>Records that the numbers at <paramref name="slots"/> were requested at <paramref name="now"/>.</summary>
    public void MarkRequested(ReadOnlySpan<int> slots, long now)
    {
        foreach (int slot in slots)
        {
            asked[entries[slot].Extended & (RememberedRequests - 1)] = entries[slot].Extended + 1;
            entries[slot].Requests++;
            entries[slot].LastRequestAt = now;
        }
    }

    /// <summary>Gets the time the earliest number is next due, or <see cref="long.MaxValue"/> when none is missing.</summary>
    /// <param name="retryTicks">The interval between two requests of one number.</param>
    /// <param name="now">The time now: a number never requested is due now.</param>
    public long NextDue(long retryTicks, long now)
    {
        long due = long.MaxValue;
        for (int i = 0; i < count; i++)
        {
            long at = entries[i].LastRequestAt == long.MinValue ? now : entries[i].LastRequestAt + retryTicks;
            if (at < due)
            {
                due = at;
            }
        }

        return due;
    }

    private bool AddGap(long from, long to, long now)
    {
        // Forget what is too old, then check the bound before adding (nack_requester.cc: AddPacketsToNack).
        long oldest = to - MaximumAge;
        int drop = 0;
        while (drop < count && entries[drop].Extended < oldest)
        {
            drop++;
        }

        if (drop > 0)
        {
            Array.Copy(entries, drop, entries, 0, count - drop);
            count -= drop;
        }

        long missing = to - from;
        if (count + missing > MaximumListSize)
        {
            count = 0;
            return true;
        }

        EnsureCapacity(count + (int)missing);
        for (long number = from; number < to; number++)
        {
            entries[count++] = new Entry { Extended = number, FirstAt = now, LastRequestAt = long.MinValue };
        }

        return false;
    }

    private void AdvanceWindow(long extended)
    {
        long gap = extended - highest;
        if (gap >= WindowSize)
        {
            Array.Clear(received);
        }
        else
        {
            for (long number = highest + 1; number < extended; number++)
            {
                ClearBit(number);
            }
        }

        SetBit(extended);
    }

    private int IndexOf(long extended)
    {
        int low = 0;
        int high = count - 1;
        while (low <= high)
        {
            int middle = (low + high) >> 1;
            long value = entries[middle].Extended;
            if (value == extended)
            {
                return middle;
            }

            if (value < extended)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    private void RemoveAt(int index)
    {
        Array.Copy(entries, index + 1, entries, index, count - index - 1);
        count--;
    }

    private void EnsureCapacity(int needed)
    {
        if (entries.Length >= needed)
        {
            return;
        }

        int size = entries.Length;
        while (size < needed)
        {
            size *= 2;
        }

        Array.Resize(ref entries, size);
    }

    private bool GetBit(long extended)
    {
        int bit = (int)(extended & (WindowSize - 1));
        return (received[bit >> 6] & (1UL << (bit & 63))) != 0;
    }

    private void SetBit(long extended)
    {
        int bit = (int)(extended & (WindowSize - 1));
        received[bit >> 6] |= 1UL << (bit & 63);
    }

    private void ClearBit(long extended)
    {
        int bit = (int)(extended & (WindowSize - 1));
        received[bit >> 6] &= ~(1UL << (bit & 63));
    }

    private struct Entry
    {
        public long Extended;
        public long FirstAt;
        public long LastRequestAt;
        public int Requests;
    }
}
