#nullable enable

using System.Buffers;
using HPD.Media.Congestion;

namespace HPD.Media.RtpTransport;

/// <summary>One packet waiting in the pacer: a leased buffer with the plaintext packet, and what the egress writer needs.</summary>
internal struct PacerItem
{
    /// <summary>The leased buffer (<see cref="ArrayPool{T}.Shared"/>, or <see cref="Slab"/> when that is set) that holds the plaintext RTP packet: header and payload, no extension.</summary>
    public byte[] Buffer;

    /// <summary>
    /// The transport's buffer slab the <see cref="Buffer"/> came from (RTX wrapping and padding, design section 10: a buffer rented on one thread and
    /// returned on another spills to the garbage collector under <see cref="ArrayPool{T}.Shared"/>), or null for a shared-pool buffer.
    /// </summary>
    public RtpBufferSlab? Slab;

    public int Length;

    public uint Ssrc;

    public RtpExtensionValues Values;

    public RtpPacketPriority Priority;

    public bool Retransmission;

    /// <summary>Whether the packet is a resend on the RTX stream (RFC 4588), for the <c>hpd.rtp.rtx.sent</c> metric: a resend on the media SSRC is not.</summary>
    public bool Rtx;

    /// <summary>The kind of media the packet belongs to: audio retransmissions are served before video ones (design section 5.2).</summary>
    public RtpMediaKind Kind;

    /// <summary>The probe cluster the packet is part of (<see cref="ProbeClusterConfig.Id"/>), or 0.</summary>
    public int ProbeClusterId;

    /// <summary>Whether the transport built the packet to fill the pacer's padding or probe request (design section 5.3), rather than a sender queueing it.</summary>
    public bool Generated;

    /// <summary>When the pacer took the packet, a <see cref="TimeProvider.GetTimestamp"/> value; the pacer sets it.</summary>
    public long EnqueuedAt;

    /// <summary>The transport values the egress writer puts into the packet: the media identifier and the stream identifier now.</summary>
    public RtpTransportValues Transport;

    /// <summary>
    /// For a resend on the media SSRC: the extension map the original was written with. When set, the writer uses it with
    /// <see cref="Transport"/> and <see cref="Values"/> as stored, so the header is byte for byte the original's (the same SRTP
    /// index, with a changed header, would reuse an AEAD nonce, RFC 7714 section 8.1). Null for every other packet.
    /// </summary>
    public RtpHeaderExtensionMap? PinnedMap;

    /// <summary>
    /// The sender that keeps this packet for resending, which hears the transport values the packet went out with, or null
    /// when the sender keeps nothing.
    /// </summary>
    public RtpSender? Recorder;
}

/// <summary>What <see cref="RtpPacer.TryDequeue"/> decided.</summary>
internal enum PacerOutcome
{
    /// <summary>A packet was dequeued.</summary>
    Released,

    /// <summary>Nothing is queued and nothing is due.</summary>
    Empty,

    /// <summary>Packets, a padding packet or a probe packet are due, but not yet; try again after the wait.</summary>
    Wait,

    /// <summary>
    /// Padding is due: the item describes what to build (its <see cref="PacerItem.Length"/> is the size wanted, in bytes of the RTP packet). The pacer
    /// only asks; the egress loop builds the packet outside the pacer's lock (design section 5.3) and reports it with <see cref="RtpPacer.PaddingSent"/>
    /// or <see cref="RtpPacer.PaddingUnavailable"/>.
    /// </summary>
    Padding,

    /// <summary>
    /// A probe packet of a cluster is due: the item names the cluster (<see cref="PacerItem.ProbeClusterId"/>) and the size wanted; the first packet
    /// of a cluster asks for one byte of padding. The egress loop builds it and reports it with <see cref="RtpPacer.ProbeSent"/> or <see cref="RtpPacer.ProbeFailed"/>.
    /// </summary>
    Probe
}

/// <summary>
/// The pacer (design section 5): four classes in release order (audio, retransmission, video, padding), each bounded by bytes with the oldest packet
/// dropped on overflow; a leaky bucket that budgets everything but audio; round-robin service per SSRC inside a class; a queue-time limit that
/// raises the rate when the queue cannot drain in time; padding; and probe clusters.
/// </summary>
/// <remarks>
/// <para>
/// <b>Audio</b> is released at once, ahead of everything else, and never waits for the budget. Its bytes are counted against the bucket, so the budget
/// and the estimate agree (design section 2.2); a debt audio causes is paid by the classes that wait, at most 500 ms of the rate.
/// </para>
/// <para>
/// <b>Service.</b> Within the retransmission class audio retransmissions go before video ones. Within a class each SSRC has its own FIFO lane, and the
/// lanes take turns, one packet each, so a sender with a deep queue cannot starve another.
/// </para>
/// <para>
/// <b>Queue-time limit.</b> When the queue could not drain within <see cref="RtpPacerOptions.MaxQueueTime"/>, the rate rises to
/// <c>queued / (limit - average queue time)</c> (libwebrtc's drain mode).
/// </para>
/// <para>
/// <b>Padding and probes</b> are only requested here; the egress loop builds them outside this lock. Padding is due only when nothing waits and the bucket
/// is not in debt, at <c>5 ms x padding rate</c> a time. A probe cluster runs one after another with the others: the pacer holds media while a cluster
/// runs, schedules each probe packet at <c>sent bytes / cluster rate</c> (up to 1 ms early), and discards a cluster that starts more than
/// <see cref="ProbeClusterConfig.MaxStartLateness"/> late.
/// </para>
/// <para>Time is the caller's: <see cref="TryDequeue"/> takes a <see cref="TimeProvider"/> timestamp, so the pacer is deterministic on fake time. Thread-safe; the lock is a leaf.</para>
/// </remarks>
internal sealed class RtpPacer
{
    /// <summary>The most bytes a burst may hold, whatever the rate (design section 5.1).</summary>
    internal const int MaxBurstBytes = 63_000;

    /// <summary>The longest debt the bucket keeps, as time at the rate (design section 5.1).</summary>
    internal static readonly TimeSpan MaxDebt = TimeSpan.FromMilliseconds(500);

    /// <summary>How much padding one request asks for, as time at the padding rate (design section 5.3).</summary>
    internal static readonly TimeSpan PaddingInterval = TimeSpan.FromMilliseconds(5);

    /// <summary>The least padding worth a packet, in bytes: smaller amounts accumulate.</summary>
    internal const int MinimumPaddingBytes = 50;

    /// <summary>How early a probe packet may go, against its schedule (design section 5.3).</summary>
    internal static readonly TimeSpan ProbeEarlyAllowance = TimeSpan.FromMilliseconds(1);

    /// <summary>How long the pacer waits before it asks for padding again after the egress loop could not build any (no sender can pad).</summary>
    internal static readonly TimeSpan PaddingRetryInterval = TimeSpan.FromMilliseconds(100);

    private const int ClassCount = 4;
    private const int MaxLanesPerClass = 128;
    private const int MaxPendingClusters = CongestionController.MaxPendingProbeClusters;
    private const int MaxPacketsPerCluster = 512;

    private readonly object gate = new();
    private readonly ClassState[] classes = new ClassState[ClassCount];
    private readonly double timestampFrequency;
    private readonly TimeSpan maxBurst;
    private readonly TimeSpan maxQueueTime;
    private readonly int probePacketLimit;
    private readonly ProbeState[] clusters = new ProbeState[MaxPendingClusters];
    private int clusterCount;
    private int clusterHead;
    private double bytesPerSecond;
    private double capacity;
    private double tokens;
    private double paddingBytesPerSecond;
    private double paddingCredit;
    private long nextPaddingAt;
    private long lastRefill;
    private long lastPaddingRefill;
    private bool started;
    private bool paddingStarted;
    private long nonAudioCount;
    private long nonAudioBytes;
    private long enqueuedSum;
    private long clustersDiscarded;

    /// <summary>Creates the pacer.</summary>
    /// <param name="options">The queues, the burst, and the queue-time limit.</param>
    /// <param name="timestampFrequency">The ticks of the clock per second.</param>
    /// <param name="initialBitsPerSecond">The rate before the first <see cref="SetTargetRate"/>: the start bitrate times the pacing factor.</param>
    /// <param name="probePacketLimit">The most bytes one probe packet may ask for.</param>
    public RtpPacer(RtpPacerOptions options, long timestampFrequency, long initialBitsPerSecond, int probePacketLimit)
    {
        this.timestampFrequency = timestampFrequency;
        maxBurst = options.MaxBurst;
        maxQueueTime = options.MaxQueueTime;
        this.probePacketLimit = probePacketLimit;
        for (int i = 0; i < ClassCount; i++)
        {
            classes[i] = new ClassState { Limit = options.QueueBytes((RtpPacketPriority)i) };
        }

        ApplyRate(initialBitsPerSecond);
        tokens = capacity;
    }

    private sealed class Lane(uint ssrc, bool audio)
    {
        public uint Ssrc { get; set; } = ssrc;

        public bool Audio { get; set; } = audio;

        public Queue<PacerItem> Queue { get; } = new();

        public long Bytes { get; set; }
    }

    private sealed class ClassState
    {
        public List<Lane> Lanes { get; } = [];

        public int Cursor { get; set; }

        public long Limit { get; init; }

        public long Bytes { get; set; }

        public int Count { get; set; }

        public long Dropped { get; set; }
    }

    private struct ProbeState
    {
        public ProbeClusterConfig Config;
        public bool Started;
        public long StartTicks;
        public int SentPackets;
        public long SentBytes;
        public int PacketBytes;
    }

    /// <summary>Gets the budget rate in bits per second (before the queue-time limit raises it).</summary>
    public long Rate
    {
        get
        {
            lock (gate)
            {
                return (long)(bytesPerSecond * 8);
            }
        }
    }

    /// <summary>Gets the padding rate in bits per second.</summary>
    public long PaddingRate
    {
        get
        {
            lock (gate)
            {
                return (long)(paddingBytesPerSecond * 8);
            }
        }
    }

    /// <summary>Gets the probe clusters waiting or running now.</summary>
    public int PendingClusters
    {
        get
        {
            lock (gate)
            {
                return clusterCount;
            }
        }
    }

    /// <summary>Gets the probe clusters discarded because they started more than <see cref="ProbeClusterConfig.MaxStartLateness"/> late, or could not be built.</summary>
    public long ClustersDiscarded
    {
        get
        {
            lock (gate)
            {
                return clustersDiscarded;
            }
        }
    }

    /// <summary>Gets the packets dropped from the queue of <paramref name="priority"/> because it was full.</summary>
    public long Dropped(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return classes[(int)priority].Dropped;
        }
    }

    /// <summary>Gets the bytes queued in the class <paramref name="priority"/>.</summary>
    public long QueuedBytes(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return classes[(int)priority].Bytes;
        }
    }

    /// <summary>Gets the packets queued in the class <paramref name="priority"/>.</summary>
    public int QueuedPackets(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return classes[(int)priority].Count;
        }
    }

    /// <summary>Gets the bytes queued for <paramref name="ssrc"/> in every class.</summary>
    public long QueuedBytesOf(uint ssrc)
    {
        long total = 0;
        lock (gate)
        {
            foreach (ClassState state in classes)
            {
                foreach (Lane lane in state.Lanes)
                {
                    if (lane.Ssrc == ssrc)
                    {
                        total += lane.Bytes;
                    }
                }
            }
        }

        return total;
    }

    /// <summary>Gets the time the packets queued for <paramref name="ssrc"/> and <paramref name="otherSsrc"/> need at the rate in force (the queue-time limit's included).</summary>
    /// <param name="ssrc">The SSRC.</param>
    /// <param name="otherSsrc">A second SSRC, the RTX stream's, or 0.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    public TimeSpan QueuedDuration(uint ssrc, uint otherSsrc, long now)
    {
        lock (gate)
        {
            long bytes = 0;
            foreach (ClassState state in classes)
            {
                foreach (Lane lane in state.Lanes)
                {
                    if (lane.Ssrc == ssrc || (otherSsrc != 0 && lane.Ssrc == otherSsrc))
                    {
                        bytes += lane.Bytes;
                    }
                }
            }

            if (bytes == 0)
            {
                return TimeSpan.Zero;
            }

            return TimeSpan.FromSeconds(bytes / EffectiveBytesPerSecond(now));
        }
    }

    /// <summary>Sets the budget rate in bits per second: the controller's pacing rate (design section 5.1).</summary>
    /// <param name="bitsPerSecond">The rate, at least 8 kbit/s.</param>
    public void SetTargetRate(long bitsPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bitsPerSecond, 8_000L);
        lock (gate)
        {
            ApplyRate(bitsPerSecond);
            tokens = Math.Min(tokens, capacity);
        }
    }

    /// <summary>Sets the padding rate in bits per second; zero stops padding.</summary>
    /// <param name="bitsPerSecond">The rate.</param>
    public void SetPaddingRate(long bitsPerSecond)
    {
        lock (gate)
        {
            paddingBytesPerSecond = Math.Max(bitsPerSecond, 0) / 8.0;
            if (paddingBytesPerSecond == 0)
            {
                paddingCredit = 0;
            }
        }
    }

    /// <summary>Adds a probe cluster behind the pending ones. At most five wait; one past that is dropped and counted.</summary>
    /// <param name="cluster">The cluster the controller asks for.</param>
    /// <returns>False when the cluster was dropped.</returns>
    public bool AddProbeCluster(in ProbeClusterConfig cluster)
    {
        lock (gate)
        {
            if (clusterCount == MaxPendingClusters)
            {
                clustersDiscarded++;
                return false;
            }

            int packetBytes = (int)Math.Clamp((long)(cluster.TargetBitrate * cluster.MinPacketDelta.TotalSeconds / 8.0), 100, probePacketLimit);
            clusters[(clusterHead + clusterCount) % MaxPendingClusters] = new ProbeState { Config = cluster, PacketBytes = packetBytes };
            clusterCount++;
            return true;
        }
    }

    /// <summary>Drops every pending probe cluster.</summary>
    public void ClearClusters()
    {
        lock (gate)
        {
            clusterCount = 0;
        }
    }

    /// <summary>
    /// Queues a packet in its class. When the class's queue is full the oldest packets are dropped and counted until it fits;
    /// a packet larger than the whole queue is dropped itself.
    /// </summary>
    /// <param name="item">The packet.</param>
    /// <param name="now">The time, in timestamp ticks: the packet's queue time starts here.</param>
    /// <param name="droppedBytes">The bytes of the packets dropped, the new one included when it was dropped.</param>
    /// <param name="accepted">False when the packet itself was dropped.</param>
    /// <returns>How many packets were dropped, the new one included.</returns>
    public int Enqueue(in PacerItem item, long now, out long droppedBytes, out bool accepted)
    {
        int index = (int)item.Priority;
        int droppedNow = 0;
        droppedBytes = 0;
        accepted = true;
        lock (gate)
        {
            ClassState state = classes[index];
            if (item.Length > state.Limit)
            {
                accepted = false;
                droppedBytes = item.Length;
                ReturnBuffer(item);
                state.Dropped++;
                return 1;
            }

            Lane? lane = FindOrCreateLane(state, item.Ssrc, item.Kind == RtpMediaKind.Audio);
            if (lane is null)
            {
                accepted = false;
                droppedBytes = item.Length;
                ReturnBuffer(item);
                state.Dropped++;
                return 1;
            }

            while (state.Count > 0 && state.Bytes + item.Length > state.Limit)
            {
                DropOldest(state, index, ref droppedBytes);
                droppedNow++;
            }

            PacerItem queued = item;
            queued.EnqueuedAt = now;
            lane.Queue.Enqueue(queued);
            lane.Bytes += item.Length;
            state.Bytes += item.Length;
            state.Count++;
            if (item.Priority != RtpPacketPriority.Audio)
            {
                nonAudioCount++;
                nonAudioBytes += item.Length;
                enqueuedSum += now;
            }
        }

        return droppedNow;
    }

    /// <summary>Releases the next packet that may go out at <paramref name="now"/>, asks for padding or a probe packet, or says how long to wait.</summary>
    /// <param name="now">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="item">The released packet; for <see cref="PacerOutcome.Padding"/> and <see cref="PacerOutcome.Probe"/>, a description of what to build.</param>
    /// <param name="waitTicks">When the outcome is <see cref="PacerOutcome.Wait"/>, the ticks until the pacer has something to do.</param>
    public PacerOutcome TryDequeue(long now, out PacerItem item, out long waitTicks)
    {
        waitTicks = 0;
        lock (gate)
        {
            Refill(now);

            // Audio first and never waiting; its bytes count against the budget.
            ClassState audio = classes[(int)RtpPacketPriority.Audio];
            if (audio.Count > 0)
            {
                Lane lane = PickLane(audio, null)!;
                item = Take(audio, lane);
                tokens = Math.Max(tokens - item.Length, -DebtLimit());
                return PacerOutcome.Released;
            }

            // A probe cluster that runs holds the media until it ends.
            if (clusterCount > 0)
            {
                PacerOutcome probe = NextProbe(now, out item, out waitTicks);
                if (probe != PacerOutcome.Empty)
                {
                    return probe;
                }
            }

            ClassState? next = null;
            Lane? from = null;
            ClassState retransmission = classes[(int)RtpPacketPriority.Retransmission];
            if (retransmission.Count > 0)
            {
                next = retransmission;
                from = PickLane(retransmission, true) ?? PickLane(retransmission, false);
            }
            else if (classes[(int)RtpPacketPriority.Video].Count > 0)
            {
                next = classes[(int)RtpPacketPriority.Video];
                from = PickLane(next, null);
            }
            else if (classes[(int)RtpPacketPriority.Padding].Count > 0)
            {
                next = classes[(int)RtpPacketPriority.Padding];
                from = PickLane(next, null);
            }

            if (next is null || from is null)
            {
                return NextPadding(now, out item, out waitTicks);
            }

            if (tokens <= 0)
            {
                item = default;
                waitTicks = Math.Max(1, (long)Math.Ceiling(-tokens / EffectiveBytesPerSecond(now) * timestampFrequency) + 1);
                return PacerOutcome.Wait;
            }

            item = Take(next, from);
            tokens -= item.Length;
            nonAudioCount--;
            nonAudioBytes -= item.Length;
            enqueuedSum -= item.EnqueuedAt;
            return PacerOutcome.Released;
        }
    }

    /// <summary>Reports a padding packet the egress loop sent, so the padding budget is charged.</summary>
    /// <param name="bytes">The packet's size.</param>
    public void PaddingSent(int bytes)
    {
        lock (gate)
        {
            paddingCredit = Math.Max(paddingCredit - bytes, 0);
            tokens = Math.Max(tokens - bytes, -DebtLimit());
        }
    }

    /// <summary>Reports that no padding could be built (no sender can pad): the pacer asks again after a while.</summary>
    /// <param name="now">The time, in timestamp ticks.</param>
    public void PaddingUnavailable(long now)
    {
        lock (gate)
        {
            nextPaddingAt = now + (long)(PaddingRetryInterval.TotalSeconds * timestampFrequency);
            paddingCredit = 0;
        }
    }

    /// <summary>Reports a probe packet the egress loop sent.</summary>
    /// <param name="clusterId">The cluster.</param>
    /// <param name="bytes">The packet's size.</param>
    public void ProbeSent(int clusterId, int bytes)
    {
        lock (gate)
        {
            if (clusterCount == 0 || clusters[clusterHead].Config.Id != clusterId)
            {
                return;
            }

            ref ProbeState cluster = ref clusters[clusterHead];
            cluster.SentPackets++;
            cluster.SentBytes += bytes;
            if ((cluster.SentPackets >= cluster.Config.MinPacketCount && cluster.SentBytes >= cluster.Config.MinBytes) || cluster.SentPackets >= MaxPacketsPerCluster)
            {
                PopCluster();
            }
        }
    }

    /// <summary>Reports that a probe packet could not be built (no sender can pad): the cluster is discarded.</summary>
    /// <param name="clusterId">The cluster.</param>
    public void ProbeFailed(int clusterId)
    {
        lock (gate)
        {
            if (clusterCount > 0 && clusters[clusterHead].Config.Id == clusterId)
            {
                clustersDiscarded++;
                PopCluster();
            }
        }
    }

    /// <summary>Drops everything queued outside the audio class, as when the transport ends.</summary>
    /// <returns>How many packets were dropped.</returns>
    public int ClearNonAudio()
    {
        int count = 0;
        lock (gate)
        {
            for (int i = (int)RtpPacketPriority.Retransmission; i < ClassCount; i++)
            {
                count += ClearClass(classes[i]);
            }

            nonAudioCount = 0;
            nonAudioBytes = 0;
            enqueuedSum = 0;
            clusterCount = 0;
        }

        return count;
    }

    /// <summary>Drops everything queued.</summary>
    public void Clear()
    {
        lock (gate)
        {
            for (int i = 0; i < ClassCount; i++)
            {
                ClearClass(classes[i]);
            }

            nonAudioCount = 0;
            nonAudioBytes = 0;
            enqueuedSum = 0;
            clusterCount = 0;
        }
    }

    internal static void ReturnBuffer(in PacerItem item)
    {
        if (item.Slab is { } slab)
        {
            slab.Return(item.Buffer);
        }
        else
        {
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }
    }

    private static int ClearClass(ClassState state)
    {
        int count = 0;
        foreach (Lane lane in state.Lanes)
        {
            while (lane.Queue.TryDequeue(out PacerItem item))
            {
                ReturnBuffer(item);
                count++;
            }

            lane.Bytes = 0;
        }

        state.Bytes = 0;
        state.Count = 0;
        return count;
    }

    private static Lane? FindOrCreateLane(ClassState state, uint ssrc, bool audio)
    {
        foreach (Lane existing in state.Lanes)
        {
            if (existing.Ssrc == ssrc)
            {
                existing.Audio = audio;
                return existing;
            }
        }

        if (state.Lanes.Count < MaxLanesPerClass)
        {
            var created = new Lane(ssrc, audio);
            state.Lanes.Add(created);
            return created;
        }

        // The lanes of SSRCs that ended are empty: one of them serves the new SSRC.
        foreach (Lane existing in state.Lanes)
        {
            if (existing.Queue.Count == 0)
            {
                existing.Ssrc = ssrc;
                existing.Audio = audio;
                return existing;
            }
        }

        return null;
    }

    private static Lane? PickLane(ClassState state, bool? audio)
    {
        int count = state.Lanes.Count;
        for (int i = 0; i < count; i++)
        {
            int index = (state.Cursor + i) % count;
            Lane lane = state.Lanes[index];
            if (lane.Queue.Count > 0 && (audio is null || lane.Audio == audio.Value))
            {
                state.Cursor = (index + 1) % count;
                return lane;
            }
        }

        return null;
    }

    private static PacerItem Take(ClassState state, Lane lane)
    {
        PacerItem item = lane.Queue.Dequeue();
        lane.Bytes -= item.Length;
        state.Bytes -= item.Length;
        state.Count--;
        return item;
    }

    private void DropOldest(ClassState state, int index, ref long droppedBytes)
    {
        Lane? oldest = null;
        long oldestAt = long.MaxValue;
        foreach (Lane lane in state.Lanes)
        {
            if (lane.Queue.Count > 0 && lane.Queue.Peek().EnqueuedAt < oldestAt)
            {
                oldest = lane;
                oldestAt = lane.Queue.Peek().EnqueuedAt;
            }
        }

        if (oldest is null)
        {
            return;
        }

        PacerItem dropped = Take(state, oldest);
        droppedBytes += dropped.Length;
        state.Dropped++;
        if (index != (int)RtpPacketPriority.Audio)
        {
            nonAudioCount--;
            nonAudioBytes -= dropped.Length;
            enqueuedSum -= dropped.EnqueuedAt;
        }

        ReturnBuffer(dropped);
    }

    private double DebtLimit() => bytesPerSecond * MaxDebt.TotalSeconds;

    private void ApplyRate(long bitsPerSecond)
    {
        bytesPerSecond = bitsPerSecond / 8.0;
        capacity = Math.Min(bytesPerSecond * maxBurst.TotalSeconds, MaxBurstBytes);
    }

    /// <summary>The rate now: the budget rate, or the rate that drains the queue within the limit when that is higher (design section 5.2).</summary>
    private double EffectiveBytesPerSecond(long now)
    {
        double rate = bytesPerSecond;
        if (nonAudioCount > 0)
        {
            double averageSeconds = Math.Max(0, ((double)now * nonAudioCount - enqueuedSum) / nonAudioCount / timestampFrequency);
            double left = Math.Max(0.001, maxQueueTime.TotalSeconds - averageSeconds);
            double needed = nonAudioBytes / left;
            if (needed > rate)
            {
                rate = needed;
            }
        }

        return rate;
    }

    private void Refill(long now)
    {
        if (!started)
        {
            started = true;
            lastRefill = now;
            return;
        }

        if (now > lastRefill)
        {
            double elapsed = (now - lastRefill) / timestampFrequency;
            tokens = Math.Min(capacity, tokens + (elapsed * EffectiveBytesPerSecond(lastRefill)));
            lastRefill = now;
        }
    }

    private void PopCluster()
    {
        clusterHead = (clusterHead + 1) % MaxPendingClusters;
        clusterCount--;
    }

    /// <summary>The next probe packet of the cluster that runs: asks for it, waits for its schedule, or discards a cluster that is too late.</summary>
    private PacerOutcome NextProbe(long now, out PacerItem item, out long waitTicks)
    {
        item = default;
        waitTicks = 0;
        long maxLate = (long)(ProbeClusterConfig.MaxStartLateness.TotalSeconds * timestampFrequency);
        long early = (long)(ProbeEarlyAllowance.TotalSeconds * timestampFrequency);
        while (clusterCount > 0)
        {
            ref ProbeState cluster = ref clusters[clusterHead];
            if (!cluster.Started)
            {
                cluster.Started = true;
                cluster.StartTicks = now;
            }

            long due = cluster.StartTicks + (long)(cluster.SentBytes * 8.0 / Math.Max(cluster.Config.TargetBitrate, 1) * timestampFrequency);
            if (now - due > maxLate)
            {
                // The egress loop was held up: a probe this late no longer measures what the controller asked for.
                clustersDiscarded++;
                PopCluster();
                continue;
            }

            if (now + early < due)
            {
                waitTicks = Math.Max(1, due - early - now);
                return PacerOutcome.Wait;
            }

            bool first = cluster.SentPackets == 0;
            item = new PacerItem
            {
                Priority = RtpPacketPriority.Padding,
                Length = first ? 1 : cluster.PacketBytes,
                ProbeClusterId = cluster.Config.Id
            };
            return PacerOutcome.Probe;
        }

        return PacerOutcome.Empty;
    }

    /// <summary>Padding is due when nothing waits and the bucket is not in debt: <c>5 ms x padding rate</c> at a time.</summary>
    private PacerOutcome NextPadding(long now, out PacerItem item, out long waitTicks)
    {
        item = default;
        waitTicks = 0;
        if (paddingBytesPerSecond <= 0)
        {
            paddingStarted = false;
            return PacerOutcome.Empty;
        }

        if (!paddingStarted)
        {
            paddingStarted = true;
            lastPaddingRefill = now;
            nextPaddingAt = now;
        }

        if (now > lastPaddingRefill)
        {
            double cap = paddingBytesPerSecond * PaddingInterval.TotalSeconds * 2;
            paddingCredit = Math.Min(cap, paddingCredit + ((now - lastPaddingRefill) / timestampFrequency * paddingBytesPerSecond));
            lastPaddingRefill = now;
        }

        long interval = (long)(PaddingInterval.TotalSeconds * timestampFrequency);
        if (now < nextPaddingAt)
        {
            waitTicks = nextPaddingAt - now;
            return PacerOutcome.Wait;
        }

        if (tokens <= 0)
        {
            waitTicks = Math.Max(1, (long)Math.Ceiling(-tokens / EffectiveBytesPerSecond(now) * timestampFrequency) + 1);
            return PacerOutcome.Wait;
        }

        if (paddingCredit < MinimumPaddingBytes)
        {
            waitTicks = Math.Max(1, (long)Math.Ceiling((MinimumPaddingBytes - paddingCredit) / paddingBytesPerSecond * timestampFrequency));
            return PacerOutcome.Wait;
        }

        nextPaddingAt = now + interval;
        item = new PacerItem
        {
            Priority = RtpPacketPriority.Padding,
            Length = (int)Math.Min(paddingCredit, probePacketLimit)
        };
        return PacerOutcome.Padding;
    }
}
