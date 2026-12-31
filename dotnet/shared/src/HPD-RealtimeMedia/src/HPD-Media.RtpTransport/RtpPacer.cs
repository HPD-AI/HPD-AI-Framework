#nullable enable

using System.Buffers;
using System.Buffers.Binary;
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
    /// The stream that queued the packet, or null for a packet the transport built (padding and probes, numbered when they are built). The send loop asks it
    /// to number the packet when it takes it (<see cref="RtpSendStream.TryRelease"/>) and to keep it for resending once it is protected (<see cref="RtpSendStream.Keep"/>).
    /// </summary>
    public RtpSendStream? Stream;

    /// <summary>
    /// What the packet's SSRC shares its turns with: the SSRCs of one sender with several encodings have one group, and one turn between them. Null
    /// for a stream that takes turns by itself.
    /// </summary>
    public object? Group;

    /// <summary>The rank within <see cref="Group"/>: of the queued lanes of a group, a lower rank leaves first.</summary>
    public int Rank;

    /// <summary>The sender's stream when the packet was queued: a packet of an earlier stream (a replaced SSRC, a removed sender) is not sent.</summary>
    public int Epoch;

    /// <summary>
    /// The sequence numbers to leave out before this one (design V-S4 section 3.2, rule 1): the new media packets of its lane that were dropped from the queue
    /// ahead of it, so the peer sees them as lost. The pacer sets it.
    /// </summary>
    public int Skip;

    /// <summary>The sequence number with its rollover cycles, set when a new media packet is numbered.</summary>
    public ulong ExtendedSequenceNumber;

    /// <summary>Whether the sender's padding goes on the media SSRC (no RTX): then a probe cluster waits while its video is inside a frame.</summary>
    public bool PadsOnMedia;

    /// <summary>Whether a frame whose end was refused ended right before this packet of its lane. The pacer sets it.</summary>
    public bool FollowsFrameEnd;

    /// <summary>For a packet of a keyframe: its sender's count of them in the pacer (design V-S4 section 3.4). Null for every other packet.</summary>
    public KeyFrameTally? KeyFrame;

    /// <summary>Whether the packet is new media: not a resend and not padding the transport built. Only its loss before sending leaves a gap.</summary>
    public readonly bool IsNewMedia => !Retransmission && !Generated;
}

/// <summary>
/// The keyframe packets of one sender in the pacer, and how the newest keyframe left. The sender owns it and marks its keyframe packets with it; every field
/// is read and written under the pacer's lock only, so the pacer never calls the sender.
/// </summary>
internal sealed class KeyFrameTally
{
    /// <summary>The keyframe packets queued now.</summary>
    public int Queued;

    /// <summary>The RTP timestamp of the newest keyframe offered.</summary>
    public uint Timestamp;

    /// <summary>Whether a keyframe was offered since the last reset.</summary>
    public bool Offered;

    /// <summary>Whether part of the newest keyframe was dropped or never queued.</summary>
    public bool Cut;

    /// <summary>Whether the count reached 0 by a release since the newest keyframe was first offered, at <see cref="LeftAt"/>.</summary>
    public bool Left;

    /// <summary>When the last packet left, in timestamp ticks.</summary>
    public long LeftAt;

    /// <summary>Notes a packet of the keyframe with <paramref name="timestamp"/>: a new timestamp is a new keyframe.</summary>
    public void Offer(uint timestamp)
    {
        if (!Offered || timestamp != Timestamp)
        {
            Offered = true;
            Timestamp = timestamp;
            Cut = false;
            Left = false;
        }
    }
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
/// lanes take turns, one packet each, so a sender with a deep queue cannot starve another. The lanes of a sender with several encodings share one
/// turn, and within it the lane of the lowest rank leaves first: a key frame of a large picture does not delay the small one everybody can fall
/// back to. Nor does a resend of a large one: new video of a lower rank of the group goes ahead of it.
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
/// <para>
/// <b>Drops leave gaps.</b> Packets are numbered when they leave, so a new media packet dropped from the queue would leave no trace: its lane remembers it, and the
/// next packet of the lane carries one number to skip (design V-S4 section 3.2, rule 1), whether the oldest packet was dropped or the new one refused. Dropped
/// resends and RTX packets skip nothing. <see cref="Discard"/> and <see cref="Clear"/> leave nothing behind: their stream ended, or a keyframe must follow. The pacer never calls a sender.
/// </para>
/// <para>
/// <b>Frames.</b> A video lane is inside a frame from a release without the marker until the packet with the marker is released, dropped or refused and
/// everything queued before it has left; a discard ends the frame at once. Padding on a media SSRC and a probe
/// cluster that would need it wait for the end of the frame (design V-S4 section 3.2, rule 2); a waiting cluster holds nothing and does not age.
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
    // A lane for the media and the RTX SSRC of every encoding of every sender.
    private const int MaxLanesPerClass = RtpTransportLimits.MaxOutboundContexts;
    private const int MaxPendingClusters = CongestionController.MaxPendingProbeClusters;
    private const int MaxPacketsPerCluster = 512;

    /// <summary>
    /// The most numbers one packet skips. Any gap tells the peer of the loss; one of 2^15 or more would make the SRTP index of the packet ambiguous
    /// (RFC 3711 section 3.3.1).
    /// </summary>
    internal const int MaxSkip = 1 << 14;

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

        public object? Group { get; set; }

        public int Rank { get; set; }

        public Queue<PacerItem> Queue { get; } = new();

        public long Bytes { get; set; }

        /// <summary>Numbers to skip before the packet at the head, or before the next one queued when the lane is empty.</summary>
        public int HeadSkip { get; set; }

        /// <summary>Numbers to skip after the packet at the tail: refused packets that were newer than everything queued.</summary>
        public int TailSkip { get; set; }

        /// <summary>Whether the lane carries new video media.</summary>
        public bool Video { get; set; }

        public bool PadsOnMedia { get; set; }

        /// <summary>Whether the last video packet released did not end its frame.</summary>
        public bool MidFrame { get; set; }

        /// <summary>Whether the frame ends after the packet at the tail: its marker packet, newer than everything queued, was refused.</summary>
        public bool TailEndsFrame { get; set; }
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

            // There is a lane for every live SSRC: a class holds more lanes than the transport has senders, and Discard removes those of an ended stream.
            Lane? lane = FindOrCreateLane(state, item.Ssrc, item.Kind == RtpMediaKind.Audio);
            if (lane is not null)
            {
                lane.Group = item.Group;
                lane.Rank = item.Rank;
            }

            if (lane is not null && item.IsNewMedia && item.Kind == RtpMediaKind.Video)
            {
                lane.Video = true;
                lane.PadsOnMedia = item.PadsOnMedia;
            }

            item.KeyFrame?.Offer(BinaryPrimitives.ReadUInt32BigEndian(item.Buffer.AsSpan(4, 4)));
            if (lane is null || item.Length > state.Limit)
            {
                CutKeyFrameLocked(item);
                accepted = false;
                droppedBytes = item.Length;
                if (lane is not null && item.IsNewMedia)
                {
                    Refused(lane, item);
                }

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
            queued.Skip = lane.TailSkip;
            lane.TailSkip = 0;
            queued.FollowsFrameEnd = lane.TailEndsFrame;
            lane.TailEndsFrame = false;
            if (queued.KeyFrame is { } tally)
            {
                tally.Queued++;
            }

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
                item = Release(audio, lane, now);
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

                // A resend of a larger encoding does not go ahead of new media of a smaller one of its sender.
                if (from is { Group: { } group } && SmallerOfGroup(classes[(int)RtpPacketPriority.Video], group, from.Rank) is { } smaller)
                {
                    next = classes[(int)RtpPacketPriority.Video];
                    from = smaller;
                }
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

            item = Release(next, from, now);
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

    /// <summary>
    /// Drops everything queued for <paramref name="ssrc"/> and <paramref name="otherSsrc"/>, resends included, and forgets their lanes: their stream ended
    /// (a replaced SSRC, a removed sender, an RTX stream that moved or went), or their sender discards to send a keyframe. Nothing is skipped.
    /// </summary>
    /// <param name="ssrc">The SSRC.</param>
    /// <param name="otherSsrc">A second SSRC, or 0.</param>
    /// <param name="droppedBytes">The bytes dropped, by class.</param>
    /// <param name="unlessQueued">A sender's keyframe count: nothing is dropped while it is above 0. Null drops in any case.</param>
    /// <returns>How many packets were dropped, or -1 when a keyframe is queued and nothing was.</returns>
    public int Discard(uint ssrc, uint otherSsrc, Span<long> droppedBytes, KeyFrameTally? unlessQueued = null)
    {
        int count = 0;
        droppedBytes.Clear();
        lock (gate)
        {
            if (unlessQueued is { Queued: > 0 })
            {
                return -1;
            }

            for (int i = 0; i < ClassCount; i++)
            {
                ClassState state = classes[i];
                for (int index = state.Lanes.Count - 1; index >= 0; index--)
                {
                    Lane lane = state.Lanes[index];
                    if (lane.Ssrc != ssrc && (otherSsrc == 0 || lane.Ssrc != otherSsrc))
                    {
                        continue;
                    }

                    while (lane.Queue.Count > 0)
                    {
                        PacerItem item = Take(state, lane);
                        droppedBytes[i] += item.Length;
                        Forget(i, item);
                        CutKeyFrameLocked(item);
                        LeaveKeyFrameLocked(item);
                        ReturnBuffer(item);
                        count++;
                    }

                    state.Lanes.RemoveAt(index);
                    state.Cursor = 0;
                }
            }
        }

        return count;
    }

    /// <summary>Says whether a keyframe is queued, and when the newest one left whole, in timestamp ticks (null when it did not, or part of it was lost here).</summary>
    public (bool Queued, long? LeftAt) ReadKeyFrame(KeyFrameTally tally)
    {
        lock (gate)
        {
            return (tally.Queued > 0, tally.Left && !tally.Cut ? tally.LeftAt : null);
        }
    }

    /// <summary>Notes that a packet of the keyframe with <paramref name="timestamp"/> never reached the pacer: the keyframe is cut.</summary>
    public void CutKeyFrame(KeyFrameTally tally, uint timestamp)
    {
        lock (gate)
        {
            tally.Offer(timestamp);
            tally.Cut = true;
        }
    }

    /// <summary>Forgets the keyframe of a stream that ended.</summary>
    public void ResetKeyFrame(KeyFrameTally tally)
    {
        lock (gate)
        {
            tally.Offered = false;
            tally.Cut = false;
            tally.Left = false;
        }
    }

    private static void CutKeyFrameLocked(in PacerItem item)
    {
        if (item.KeyFrame is { } tally && tally.Timestamp == BinaryPrimitives.ReadUInt32BigEndian(item.Buffer.AsSpan(4, 4)))
        {
            tally.Cut = true;
        }
    }

    private static void LeaveKeyFrameLocked(in PacerItem item)
    {
        if (item.KeyFrame is { } tally)
        {
            tally.Queued--;
        }
    }

    /// <summary>Says whether the video of <paramref name="ssrc"/> is inside a frame: released without its end.</summary>
    /// <param name="ssrc">The media SSRC.</param>
    public bool IsMidFrame(uint ssrc)
    {
        lock (gate)
        {
            foreach (ClassState state in classes)
            {
                foreach (Lane lane in state.Lanes)
                {
                    if (lane.Ssrc == ssrc && lane.MidFrame)
                    {
                        return true;
                    }
                }
            }

            return false;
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
                CutKeyFrameLocked(item);
                LeaveKeyFrameLocked(item);
                ReturnBuffer(item);
                count++;
            }
        }

        state.Lanes.Clear();
        state.Cursor = 0;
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
            if (existing.Queue.Count == 0 && existing.HeadSkip == 0 && existing.TailSkip == 0)
            {
                existing.Ssrc = ssrc;
                existing.Audio = audio;
                existing.Video = false;
                existing.PadsOnMedia = false;
                existing.MidFrame = false;
                existing.TailEndsFrame = false;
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
            Lane? lane = state.Lanes[index];
            if (lane.Group is { } group)
            {
                // A group's turn is at its first lane; the others are passed over.
                lane = IsFirstOfGroup(state, index, group) ? NextOfGroup(state, index, group, audio) : null;
            }
            else if (lane.Queue.Count == 0 || (audio is not null && lane.Audio != audio.Value))
            {
                lane = null;
            }

            if (lane is not null)
            {
                state.Cursor = (index + 1) % count;
                return lane;
            }
        }

        return null;
    }

    private static bool IsFirstOfGroup(ClassState state, int index, object group)
    {
        for (int i = 0; i < index; i++)
        {
            if (ReferenceEquals(state.Lanes[i].Group, group))
            {
                return false;
            }
        }

        return true;
    }

    private static Lane? NextOfGroup(ClassState state, int first, object group, bool? audio)
    {
        Lane? best = null;
        for (int i = first; i < state.Lanes.Count; i++)
        {
            Lane lane = state.Lanes[i];
            if (ReferenceEquals(lane.Group, group) && lane.Queue.Count > 0 && (audio is null || lane.Audio == audio.Value) &&
                (best is null || lane.Rank < best.Rank))
            {
                best = lane;
            }
        }

        return best;
    }

    // The lane of the group with the lowest rank below the given one that has something to send.
    private static Lane? SmallerOfGroup(ClassState state, object group, int rank) =>
        NextOfGroup(state, 0, group, audio: null) is { } lane && lane.Rank < rank ? lane : null;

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
        Forget(index, dropped);

        // What was to be skipped before the dropped packet is skipped before the one that follows it, and new media adds one for itself.
        oldest.HeadSkip = Math.Min(oldest.HeadSkip + dropped.Skip + (dropped.IsNewMedia ? 1 : 0), MaxSkip);

        // It was the oldest of its lane, so everything queued before it has left: a frame that ended with it, or around it, is over.
        if (dropped.IsNewMedia && dropped.Kind == RtpMediaKind.Video && (EndsFrame(dropped) || dropped.FollowsFrameEnd || FrameEndsBeforeNext(oldest)))
        {
            oldest.MidFrame = false;
        }

        CutKeyFrameLocked(dropped);
        LeaveKeyFrameLocked(dropped);

        ReturnBuffer(dropped);
    }

    /// <summary>Takes a packet that left the queue without being released out of the queue-time sums.</summary>
    private void Forget(int index, in PacerItem item)
    {
        if (index != (int)RtpPacketPriority.Audio)
        {
            nonAudioCount--;
            nonAudioBytes -= item.Length;
            enqueuedSum -= item.EnqueuedAt;
        }
    }

    /// <summary>Notes a new media packet that was not queued: it is newer than everything in its lane, so its gap follows the last one there.</summary>
    private static void Refused(Lane lane, in PacerItem item)
    {
        bool endsFrame = item.Kind == RtpMediaKind.Video && EndsFrame(item);
        if (lane.Queue.Count == 0)
        {
            lane.HeadSkip = Math.Min(lane.HeadSkip + 1, MaxSkip);
            lane.MidFrame &= !endsFrame;
        }
        else
        {
            lane.TailSkip = Math.Min(lane.TailSkip + 1, MaxSkip);
            lane.TailEndsFrame |= endsFrame;
        }
    }

    /// <summary>Whether the packet carries the RTP marker, which ends a video frame.</summary>
    private static bool EndsFrame(in PacerItem item) => (item.Buffer[1] & 0x80) != 0;

    /// <summary>Whether a refused marker ended the frame between what has left the lane and what it holds.</summary>
    private static bool FrameEndsBeforeNext(Lane lane) => lane.Queue.TryPeek(out PacerItem next) ? next.FollowsFrameEnd : lane.TailEndsFrame;

    /// <summary>Takes the head of a lane to be sent: it carries the numbers to skip ahead of it.</summary>
    private static PacerItem Release(ClassState state, Lane lane, long now)
    {
        PacerItem item = Take(state, lane);
        if (item.KeyFrame is { } tally && --tally.Queued == 0)
        {
            tally.Left = true;
            tally.LeftAt = now;
        }

        item.Skip = Math.Min(item.Skip + lane.HeadSkip, MaxSkip);
        lane.HeadSkip = 0;
        if (item.IsNewMedia && item.Kind == RtpMediaKind.Video)
        {
            lane.MidFrame = !EndsFrame(item) && !FrameEndsBeforeNext(lane);
        }

        return item;
    }

    /// <summary>
    /// Whether no video sender could pad now: every video lane that needs its media SSRC for padding is inside a frame, and there is no other.
    /// </summary>
    private bool ProbeMustWait()
    {
        bool inside = false;
        foreach (ClassState state in classes)
        {
            foreach (Lane lane in state.Lanes)
            {
                if (!lane.Video)
                {
                    continue;
                }

                if (!lane.MidFrame || !lane.PadsOnMedia)
                {
                    return false;
                }

                inside = true;
            }
        }

        return inside;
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
                if (ProbeMustWait())
                {
                    // Not started, so it does not age: media goes on, and the cluster starts after the frame (design V-S4 section 3.2, rule 2).
                    return PacerOutcome.Empty;
                }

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
