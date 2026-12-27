#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>What <see cref="RtpArrivalRing.Record"/> did with a packet.</summary>
internal enum ArrivalRecordResult
{
    /// <summary>The arrival was recorded.</summary>
    Recorded = 0,

    /// <summary>The sequence number was recorded already; the first arrival counts (RFC 8888 section 3.1).</summary>
    Duplicate = 1,

    /// <summary>The sequence number is older than the window the record keeps.</summary>
    TooOld = 2
}

/// <summary>
/// The arrival record of one 16-bit sequence space (design section 3.9): when each packet arrived, indexed by its extended sequence
/// number, for the last 500 ms or so. The transport keeps one for the transport-wide sequence numbers (transport-cc) and one for each
/// SSRC's RTP sequence numbers (RFC 8888).
/// </summary>
/// <remarks>
/// <para>
/// The ring holds entries from <see cref="Base"/> to <see cref="Highest"/>: the packets that arrived and, for numbers in between that
/// did not (yet), a "not received" entry stamped with the time the gap was seen. It keeps what no report covered yet, and what was
/// reported for as long as the window (<see cref="Record"/>'s <c>windowTicks</c>, libwebrtc's <c>kBackWindow</c>) after, so that a
/// packet that arrives late can be reported again with the numbers it reorders against. It grows in steps from a small start to a
/// limit, and an allocation happens only at a step. Not thread-safe: the receive-feedback component calls it under its lock.
/// </para>
/// </remarks>
internal sealed class RtpArrivalRing
{
    /// <summary>The first capacity, in packets.</summary>
    public const int InitialCapacity = 256;

    private const byte ReceivedFlag = 1;
    private const byte ReportedFlag = 2;

    private readonly int maxCapacity;
    private long[] ticks;
    private byte[] flags;
    private int mask;
    private bool empty = true;
    private long baseExt;
    private long highestExt;
    private long nextReport;
    private long lateMin = long.MaxValue;
    private int unreported;

    /// <summary>Creates a ring.</summary>
    /// <param name="maxCapacity">The most packets it holds; a power of two, at most 65536.</param>
    /// <param name="initialCapacity">The first capacity; a power of two, at most <paramref name="maxCapacity"/>.</param>
    public RtpArrivalRing(int maxCapacity = 16384, int initialCapacity = InitialCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCapacity, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCapacity, 65536);
        if (!System.Numerics.BitOperations.IsPow2(maxCapacity) || !System.Numerics.BitOperations.IsPow2(initialCapacity) || initialCapacity > maxCapacity)
        {
            throw new ArgumentException("The capacities must be powers of two, the first no larger than the limit.");
        }

        this.maxCapacity = maxCapacity;
        ticks = new long[initialCapacity];
        flags = new byte[initialCapacity];
        mask = initialCapacity - 1;
    }

    /// <summary>Gets a value indicating whether nothing was recorded.</summary>
    public bool IsEmpty => empty;

    /// <summary>Gets the extended sequence number of the oldest entry kept.</summary>
    public long Base => baseExt;

    /// <summary>Gets the highest extended sequence number recorded.</summary>
    public long Highest => highestExt;

    /// <summary>Gets the extended sequence number the next report starts at, when no packet arrived late: the first one no report covered.</summary>
    public long NextReport => nextReport;

    /// <summary>Gets the current capacity.</summary>
    public int Capacity => ticks.Length;

    /// <summary>Gets the number of packets that arrived and no report has stated yet.</summary>
    public int UnreportedCount => unreported;

    /// <summary>Gets the number of entries held, from the oldest to the highest.</summary>
    public int Count => empty ? 0 : (int)(highestExt - baseExt + 1);

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        Array.Clear(flags);
        empty = true;
        unreported = 0;
        lateMin = long.MaxValue;
        baseExt = highestExt = nextReport = 0;
    }

    /// <summary>Records the arrival of the packet numbered <paramref name="sequence"/>.</summary>
    /// <param name="sequence">The 16-bit number, as on the wire; it is extended against the highest so far (the nearer of the two readings).</param>
    /// <param name="arrivalTicks">The arrival time, a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <param name="windowTicks">How long a reported entry is kept, in the same ticks.</param>
    public ArrivalRecordResult Record(ushort sequence, long arrivalTicks, long windowTicks)
    {
        if (empty)
        {
            empty = false;
            baseExt = highestExt = nextReport = sequence;
            lateMin = long.MaxValue;
            Set(sequence, arrivalTicks, received: true);
            unreported = 1;
            return ArrivalRecordResult.Recorded;
        }

        long ext = highestExt + (short)(ushort)(sequence - (ushort)highestExt);
        if (ext > highestExt)
        {
            Extend(ext, arrivalTicks);
        }
        else if (ext >= baseExt)
        {
            int slot = (int)(ext & mask);
            if ((flags[slot] & ReceivedFlag) != 0)
            {
                return ArrivalRecordResult.Duplicate;
            }

            flags[slot] = ReceivedFlag;
            ticks[slot] = arrivalTicks;
            unreported++;
            if (ext < nextReport && ext < lateMin)
            {
                lateMin = ext;
            }
        }
        else if (nextReport == baseExt && ExtendBackwards(ext, arrivalTicks))
        {
            // Nothing was reported yet and the packet precedes the first one seen (a reordering at the start): it joins the first report.
        }
        else
        {
            return ArrivalRecordResult.TooOld;
        }

        Prune(arrivalTicks, windowTicks);
        return ArrivalRecordResult.Recorded;
    }

    /// <summary>Gets a value indicating whether the entry exists and the packet arrived.</summary>
    public bool IsReceived(long ext) => ext >= baseExt && ext <= highestExt && !empty && (flags[(int)(ext & mask)] & ReceivedFlag) != 0;

    /// <summary>Gets a value indicating whether a report stated the packet as received.</summary>
    public bool IsReported(long ext) => ext >= baseExt && ext <= highestExt && !empty && (flags[(int)(ext & mask)] & ReportedFlag) != 0;

    /// <summary>Gets the arrival time of an entry (for a missing packet, when the gap was seen).</summary>
    public long TicksOf(long ext) => ticks[(int)(ext & mask)];

    /// <summary>
    /// Gets where the next report starts: the first number no report covered, or an earlier one a late packet reordered against, and
    /// where it ends: the highest. False when no arrival awaits a report.
    /// </summary>
    /// <param name="from">The first extended sequence number of the report, at least <see cref="Base"/>.</param>
    /// <param name="to">The last extended sequence number of the report.</param>
    public bool TryGetPending(out long from, out long to)
    {
        from = 0;
        to = 0;
        if (empty || unreported == 0)
        {
            return false;
        }

        from = Math.Max(Math.Min(nextReport, lateMin), baseExt);
        to = highestExt;
        return true;
    }

    /// <summary>
    /// States that a report covered <paramref name="from"/> up to but not including <paramref name="through"/>: the packets that arrived in
    /// it are marked reported, and the next report starts at <paramref name="through"/>.
    /// </summary>
    /// <param name="from">The first extended sequence number covered.</param>
    /// <param name="through">One past the last.</param>
    public void MarkReported(long from, long through)
    {
        long start = Math.Max(from, baseExt);
        long end = Math.Min(through, highestExt + 1);
        for (long ext = start; ext < end; ext++)
        {
            int slot = (int)(ext & mask);
            if ((flags[slot] & (ReceivedFlag | ReportedFlag)) == ReceivedFlag)
            {
                flags[slot] |= ReportedFlag;
                unreported--;
            }
        }

        if (through > nextReport)
        {
            nextReport = Math.Min(through, highestExt + 1);
        }

        if (lateMin != long.MaxValue && from <= lateMin)
        {
            // Late arrivals the report covered are stated. Those beyond it, below the old next-report mark, remain: the next report
            // starts where this one ended and finds them.
            lateMin = through >= nextReport ? long.MaxValue : Math.Max(lateMin, through);
        }
    }

    private bool ExtendBackwards(long ext, long arrival)
    {
        long needed = highestExt - ext + 1;
        if (needed > maxCapacity)
        {
            return false;
        }

        while (needed > ticks.Length)
        {
            Grow();
        }

        for (long gap = ext + 1; gap < baseExt; gap++)
        {
            Set(gap, arrival, received: false);
        }

        Set(ext, arrival, received: true);
        baseExt = ext;
        nextReport = ext;
        unreported++;
        return true;
    }

    private void Set(long ext, long arrival, bool received)
    {
        int slot = (int)(ext & mask);
        ticks[slot] = arrival;
        flags[slot] = received ? ReceivedFlag : (byte)0;
    }

    private void Extend(long ext, long arrival)
    {
        long gap = ext - highestExt;
        if (gap >= maxCapacity)
        {
            // A jump past the whole window: nothing before it can be reported with it.
            Array.Clear(flags);
            baseExt = highestExt = nextReport = ext;
            lateMin = long.MaxValue;
            unreported = 0;
            Set(ext, arrival, received: true);
            unreported = 1;
            return;
        }

        long needed = ext - baseExt + 1;
        while (needed > ticks.Length && ticks.Length < maxCapacity)
        {
            Grow();
        }

        if (needed > ticks.Length)
        {
            long newBase = ext - ticks.Length + 1;
            for (long drop = baseExt; drop < newBase; drop++)
            {
                if ((flags[(int)(drop & mask)] & (ReceivedFlag | ReportedFlag)) == ReceivedFlag)
                {
                    unreported--;
                }
            }

            baseExt = newBase;
            if (nextReport < baseExt)
            {
                nextReport = baseExt;
            }

            if (lateMin != long.MaxValue && lateMin < baseExt)
            {
                lateMin = long.MaxValue;
            }
        }

        for (long gapExt = highestExt + 1; gapExt < ext; gapExt++)
        {
            Set(gapExt, arrival, received: false);
        }

        Set(ext, arrival, received: true);
        unreported++;
        highestExt = ext;
    }

    private void Grow()
    {
        int capacity = ticks.Length * 2;
        long[] newTicks = new long[capacity];
        byte[] newFlags = new byte[capacity];
        int newMask = capacity - 1;
        for (long ext = baseExt; ext <= highestExt; ext++)
        {
            int from = (int)(ext & mask);
            int to = (int)(ext & newMask);
            newTicks[to] = ticks[from];
            newFlags[to] = flags[from];
        }

        ticks = newTicks;
        flags = newFlags;
        mask = newMask;
    }

    /// <summary>Drops entries older than the window from the front, never one no report stated yet.</summary>
    private void Prune(long now, long windowTicks)
    {
        while (baseExt < nextReport && baseExt < highestExt)
        {
            int slot = (int)(baseExt & mask);
            if ((flags[slot] & (ReceivedFlag | ReportedFlag)) == ReceivedFlag || now - ticks[slot] <= windowTicks)
            {
                break;
            }

            baseExt++;
        }

        if (lateMin != long.MaxValue && lateMin < baseExt)
        {
            lateMin = long.MaxValue;
        }
    }
}
