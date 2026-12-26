#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtcp.Twcc;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>The kinds of early feedback the account schedules, in priority order (design section 3.8): the repair requests before congestion feedback.</summary>
internal enum EarlyFeedbackClass : byte
{
    /// <summary>A generic NACK (RFC 4585 section 6.2.1).</summary>
    Nack = 0,

    /// <summary>A picture loss indication (RFC 4585 section 6.3.1).</summary>
    PictureLoss = 1,

    /// <summary>A full intra request (RFC 5104 section 4.3.1).</summary>
    FullIntra = 2,

    /// <summary>Congestion feedback: transport-cc or RFC 8888 (built by the component, never queued as bytes).</summary>
    Congestion = 3
}

/// <summary>
/// The receive-feedback component of a transport (design sections 3.8, 3.9 and 10): the arrival record of the authenticated RTP packets,
/// the builders of transport-cc (draft-holmer-rmcat-transport-wide-cc-extensions-01 and its <c>-02</c> request form) and RFC 8888
/// congestion feedback and their timers, the queue of repair requests that share the account, and the RFC 3611 RRTR and DLRR state.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lock.</b> One lock, <c>feedbackGate</c>, a leaf below <c>receiveGate</c> and <c>scheduler.gate</c> (the receive path and the report builder
/// enter it with their own lock held). Under it the component takes only three leaves, none of which calls out: the RTCP account's lock,
/// the transport's control queue lock (through <see cref="RtpTransport.EnqueueRtcp"/>) and the buffer slab's lock. It never takes
/// <c>receiveGate</c>, <c>scheduler.gate</c>, a sender's lock or the congestion sink's. Its timer takes only <c>feedbackGate</c>.
/// </para>
/// <para>
/// <b>Allocation.</b> The record, the builders' scratch and the pending-request slots are made once and grow in steps; a packet's arrival,
/// a feedback build and a feedback parse allocate nothing.
/// </para>
/// </remarks>
internal sealed partial class RtpReceiveFeedback : IDisposable
{
    /// <summary>The shortest interval between periodic congestion feedback (design section 3.9: 50 ms bounds RTCP for audio).</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest interval between periodic congestion feedback.</summary>
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the arrival record keeps a packet after its report (libwebrtc's <c>kBackWindow</c>).</summary>
    public static readonly TimeSpan RecordWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>The largest transport-cc feedback packet in bytes (design section 3.9).</summary>
    public const int MaximumFeedbackPacketBytes = 1200;

    /// <summary>
    /// The most numbers one transport-cc feedback packet may span (design section 3.9: "never more than 0x7FFE missing numbers"). The
    /// arrival record never holds more than <see cref="RingCapacity"/>, which is below it, so no report can span more.
    /// </summary>
    public const int MaximumSpan = 0x7FFE;

    /// <summary>The most arrivals each arrival record keeps, a power of two below <see cref="MaximumSpan"/>.</summary>
    public const int RingCapacity = 16384;

    /// <summary>The most SSRCs RFC 8888 feedback is kept for.</summary>
    public const int MaximumTrackedSsrcs = 16;

    /// <summary>The most repair requests that wait for an early slot at once.</summary>
    public const int MaximumPendingEvents = 16;

    /// <summary>The most FCI entries one generic NACK carries: 64 entries cover up to 1088 numbers, above the list cap, in 268 bytes, which always fit an early compound.</summary>
    public const int MaximumEntriesPerNack = 64;

    /// <summary>The most media SSRCs of one receiver a key frame request names.</summary>
    public const int MaximumKeyFrameTargets = 8;

    /// <summary>The shortest interval between two NACK requests of one packet (design section 3.4): <c>max(RTT, 40 ms)</c>.</summary>
    public static readonly TimeSpan MinimumNackRetryInterval = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// The least time between two picture loss indications of one receiver, and the interval a standing full intra request is repeated at
    /// (<c>video_receive_stream2.h:75</c>, <c>kMaxWaitForKeyFrame</c>); an RTT above it is used instead.
    /// </summary>
    public static readonly TimeSpan KeyFrameRepeatInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>How long a standing full intra request is repeated before the consumer must ask again.</summary>
    public static readonly TimeSpan KeyFrameRequestLifetime = TimeSpan.FromSeconds(10);

    private const int MinimumTwccPacket = 28;
    private const int MaximumDatagramsPerSlot = 4;
    private const int MaximumLocalRrtrs = 4;
    private const int MaximumPendingRrtrs = 4;
    private const int LowerLayerOverhead = RtpRtcpScheduler.LowerLayerOverheadBytes;

    private readonly object gate = new();
    private readonly RtpTransport transport;
    private readonly TimeProvider time;
    private readonly RtpRtcpAccount account;
    private readonly RtpBufferSlab slab;
    private readonly long epoch;
    private readonly long frequency;
    private readonly long windowTicks;
    private readonly byte[] cname;
    private readonly RtcpSdesChunk[] sdesChunk = new RtcpSdesChunk[1];
    private readonly RtcpSdesItem[] sdesItems;
    private readonly PendingEvent[] events = new PendingEvent[MaximumPendingEvents];
    private readonly RtpArrivalRing[] ccfbRings = new RtpArrivalRing[MaximumTrackedSsrcs];
    private readonly uint[] ccfbSsrcs = new uint[MaximumTrackedSsrcs];
    private readonly LocalRrtr[] localRrtrs = new LocalRrtr[MaximumLocalRrtrs];
    private readonly PeerRrtr[] peerRrtrs = new PeerRrtr[MaximumPendingRrtrs];
    private readonly byte[] twccScratch = new byte[MaximumFeedbackPacketBytes];
    private readonly Dictionary<uint, RtpNackTracker> trackers = [];
    private readonly RtpRepairRequest[] requestScratch = new RtpRepairRequest[RtpNackTracker.MaximumListSize];
    private readonly int[] slotScratch = new int[RtpNackTracker.MaximumListSize];
    private readonly RtcpNackEntry[] entryScratch = new RtcpNackEntry[RtpNackTracker.MaximumListSize];
    private readonly byte[] nackScratch = new byte[12 + (MaximumEntriesPerNack * 4)];
    private readonly byte[] keyFrameScratch = new byte[12 + (MaximumKeyFrameTargets * 8)];
    private readonly List<KeyFrameRequestState> keyFrames = [];
    private readonly Dictionary<uint, byte> firSequences = [];
    private ITimer? repairTimer;
    private long repairDue = long.MaxValue;
    private int answeredRounds;
    private int unansweredRounds;
    private readonly RtcpDlrrSubBlock[] dlrrBuffer = new RtcpDlrrSubBlock[MaximumPendingRrtrs];
    private RtpArrivalRing? twccRing;
    private RtcpCongestionControlMetric[]? metricScratch;
    private ITimer? timer;
    private long timerDue = long.MaxValue;
    private bool disposed;
    private bool generate;
    private bool useCcfb;
    private bool v2;
    private bool reducedNegotiated;
    private bool periodicStopped;
    private int ccfbCount;
    private int eventCount;
    private long eventOrder;
    private int requestCount;
    private bool requestPending;
    private uint lastMediaSsrc;
    private byte feedbackCount;
    private long periodicNext;
    private long rxWindowStart;
    private long rxWindowBytes;
    private long rxBitsPerSecond;
    private double averageFeedbackBytes = 60;
    private int localRrtrCount;
    private int peerRrtrCount;
    private long congestionPackets;
    private long duplicates;
    private long tooOld;
    private long droppedNoBuffer;
    private long droppedEvents;

    private struct PendingEvent
    {
        public byte[]? Buffer;
        public int Length;
        public EarlyFeedbackClass Class;
        public long Order;
        public bool InUse;
    }

    private struct LocalRrtr
    {
        public uint Ssrc;
        public uint Middle32;
    }

    private struct PeerRrtr
    {
        public uint Ssrc;
        public uint Middle32;
        public long ReceivedTicks;
    }

    /// <summary>Creates the component.</summary>
    /// <param name="transport">The transport whose RTCP queue and SSRCs it uses.</param>
    /// <param name="time">The clock.</param>
    /// <param name="account">The RTCP account.</param>
    /// <param name="slab">The buffers for the packets it builds.</param>
    /// <param name="canonicalName">The CNAME of an early compound packet.</param>
    public RtpReceiveFeedback(RtpTransport transport, TimeProvider time, RtpRtcpAccount account, RtpBufferSlab slab, byte[] canonicalName)
    {
        this.transport = transport;
        this.time = time;
        this.account = account;
        this.slab = slab;
        cname = canonicalName;
        sdesItems = [new RtcpSdesItem { Type = 1, Utf8Value = cname }];
        for (int i = 0; i < events.Length; i++)
        {
            // The slots of the repair requests are made once, with the component: a request never allocates, whichever slot it takes.
            events[i].Buffer = new byte[MaximumFeedbackPacketBytes];
        }

        epoch = time.GetTimestamp();
        frequency = time.TimestampFrequency;
        windowTicks = (long)(RecordWindow.TotalSeconds * frequency);
        timer = time.CreateTimer(static state => ((RtpReceiveFeedback)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        repairTimer = time.CreateTimer(static state => ((RtpReceiveFeedback)state!).OnRepairTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Gets the congestion feedback packets built.</summary>
    public long CongestionPacketsSent
    {
        get
        {
            lock (gate)
            {
                return congestionPackets;
            }
        }
    }

    /// <summary>Gets the arrivals recorded twice (the first counted), and the ones older than the window, for tests and statistics.</summary>
    public (long Duplicates, long TooOld) ArrivalAnomalies
    {
        get
        {
            lock (gate)
            {
                return (duplicates, tooOld);
            }
        }
    }

    /// <summary>Gets the packets that arrived and no feedback has stated yet (all indexes), for tests.</summary>
    internal int PendingArrivals
    {
        get
        {
            lock (gate)
            {
                int count = twccRing?.UnreportedCount ?? 0;
                for (int i = 0; i < ccfbCount; i++)
                {
                    count += ccfbRings[i].UnreportedCount;
                }

                return count;
            }
        }
    }

    /// <summary>Gets the arrival time recorded for a transport-wide sequence number (the 16-bit number), or -1, for tests.</summary>
    internal long ArrivalOf(ushort transportSequence)
    {
        lock (gate)
        {
            if (twccRing is not { IsEmpty: false } ring)
            {
                return -1;
            }

            long ext = ring.Highest + (short)(ushort)(transportSequence - (ushort)ring.Highest);
            return ring.IsReceived(ext) ? ring.TicksOf(ext) : -1;
        }
    }

    /// <summary>Gets the feedback items dropped for lack of a buffer or a queue slot.</summary>
    public long Dropped
    {
        get
        {
            lock (gate)
            {
                return droppedNoBuffer + droppedEvents;
            }
        }
    }

    /// <summary>Gets a value indicating whether periodic feedback stopped because the peer asked for feedback with the <c>-02</c> request.</summary>
    public bool PeriodicStopped
    {
        get
        {
            lock (gate)
            {
                return periodicStopped;
            }
        }
    }

    /// <summary>Gets the periodic interval now.</summary>
    public TimeSpan Interval
    {
        get
        {
            lock (gate)
            {
                return IntervalLocked();
            }
        }
    }

    /// <summary>
    /// The periodic interval (design section 3.9): feedback is about 5% of the larger of the received rate and the session bandwidth,
    /// so the interval is the average feedback packet's bits over that rate, between 50 and 100 ms.
    /// </summary>
    /// <param name="averageFeedbackBytes">The average feedback packet in bytes, lower layers included.</param>
    /// <param name="receivedBitsPerSecond">The received media rate.</param>
    /// <param name="sessionBitsPerSecond">The session bandwidth.</param>
    public static TimeSpan IntervalFor(double averageFeedbackBytes, long receivedBitsPerSecond, long sessionBitsPerSecond)
    {
        double rate = Math.Max(receivedBitsPerSecond, sessionBitsPerSecond) * RtpRtcpTiming.RtcpBandwidthFraction;
        double seconds = rate <= 0 ? MaximumInterval.TotalSeconds : averageFeedbackBytes * 8.0 / rate;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, MinimumInterval.TotalSeconds, MaximumInterval.TotalSeconds));
    }

    /// <summary>
    /// Applies the negotiated feedback (<see cref="RtpTransport.Apply"/>): which mechanism generates congestion feedback, and whether
    /// early packets may go reduced-size. A change of mechanism starts the arrival record over.
    /// </summary>
    public void Configure(RtpFeedbackSet set, RtpHeaderExtensionKind? sequenceKind, bool reducedSizeNegotiated)
    {
        lock (gate)
        {
            bool wasCcfb = useCcfb;
            bool wasV2 = v2;
            bool wasGenerate = generate;
            generate = set.GenerateCongestionFeedback;
            useCcfb = generate && set.Mechanism == RtpCongestionMechanism.CongestionControlFeedback;
            v2 = generate && set.Mechanism == RtpCongestionMechanism.TransportCc && sequenceKind == RtpHeaderExtensionKind.TransportSequenceNumberV2;
            reducedNegotiated = reducedSizeNegotiated;
            if (!generate || wasCcfb != useCcfb || wasGenerate != generate)
            {
                ResetRecordLocked();
            }

            if (wasV2 != v2)
            {
                periodicStopped = false;
            }
        }
    }

    /// <summary>Forgets the arrivals, as for a new remote.</summary>
    public void Reset()
    {
        lock (gate)
        {
            ResetRecordLocked();
            trackers.Clear();
            keyFrames.Clear();
            repairDue = long.MaxValue;
            repairTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Records an authenticated RTP packet (design section 3.9): its arrival by transport sequence number when it carries one, or by
    /// SSRC and RTP sequence number for RFC 8888. A <c>-02</c> feedback request on the packet is served at once.
    /// </summary>
    /// <param name="ssrc">The packet's SSRC.</param>
    /// <param name="sequenceNumber">The packet's RTP sequence number.</param>
    /// <param name="extensions">What the packet's extension block holds.</param>
    /// <param name="arrivalTicks">When the datagram arrived.</param>
    /// <param name="wireSize">The datagram's length, for the received rate.</param>
    public void OnRtp(uint ssrc, ushort sequenceNumber, in RtpReceivedExtensions extensions, long arrivalTicks, int wireSize)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            // Counted whether or not congestion feedback is generated: the RTCP bandwidth of repair requests depends on it.
            CountReceivedLocked(arrivalTicks, wireSize);
            if (!generate)
            {
                return;
            }

            lastMediaSsrc = ssrc;
            ArrivalRecordResult result;
            if (useCcfb)
            {
                RtpArrivalRing? ring = RingForLocked(ssrc);
                if (ring is null)
                {
                    return;
                }

                result = ring.Record(sequenceNumber, arrivalTicks, windowTicks);
            }
            else if (extensions.HasTransportSequence)
            {
                twccRing ??= new RtpArrivalRing(RingCapacity);
                result = twccRing.Record(extensions.TransportSequence, arrivalTicks, windowTicks);
                if (extensions.FeedbackRequestCount > 0 && v2)
                {
                    // transport-wide-cc-02: the request is the sender asking for feedback now; periodic feedback ends for the session.
                    periodicStopped = true;
                    requestPending = true;
                    requestCount = extensions.FeedbackRequestCount;
                }
            }
            else
            {
                return;
            }

            if (result == ArrivalRecordResult.Duplicate)
            {
                duplicates++;
            }
            else if (result == ArrivalRecordResult.TooOld)
            {
                tooOld++;
            }

            if (periodicNext == 0)
            {
                periodicNext = arrivalTicks + IntervalTicksLocked();
            }

            if (requestPending)
            {
                ServiceLocked(time.GetTimestamp());
            }

            ArmLocked(time.GetTimestamp());
        }
    }

    /// <summary>
    /// Queues a repair request for the next early packet (RFC 4585 section 3.5.2): the packet is complete RTCP, such as a generic NACK.
    /// Requests go before congestion feedback; they are sent at once when the account allows early feedback, else at its next expiry.
    /// </summary>
    /// <param name="feedbackClass">The class, which sets the priority.</param>
    /// <param name="packet">One RTCP packet, at most <see cref="MaximumFeedbackPacketBytes"/> bytes.</param>
    /// <returns>False when the queue is full or the packet is too large.</returns>
    public bool TryEnqueue(EarlyFeedbackClass feedbackClass, ReadOnlySpan<byte> packet)
    {
        if (feedbackClass == EarlyFeedbackClass.Congestion || packet.Length is < 8 or > MaximumFeedbackPacketBytes)
        {
            return false;
        }

        lock (gate)
        {
            return TryEnqueueLocked(feedbackClass, packet, mergeIdentical: false);
        }
    }

    /// <summary>Queues a request for the next early slot; with <paramref name="mergeIdentical"/>, one that already waits unchanged is not queued twice.</summary>
    private bool TryEnqueueLocked(EarlyFeedbackClass feedbackClass, ReadOnlySpan<byte> packet, bool mergeIdentical)
    {
        if (disposed)
        {
            return false;
        }

        int slot = -1;
        for (int i = 0; i < events.Length; i++)
        {
            if (!events[i].InUse)
            {
                if (slot < 0)
                {
                    slot = i;
                }

                continue;
            }

            if (mergeIdentical && events[i].Class == feedbackClass && packet.SequenceEqual(events[i].Buffer.AsSpan(0, events[i].Length)))
            {
                // The same request already waits for its slot: one is enough (RFC 4585 section 3.5.2). A retry decided while the first still waits adds nothing.
                return true;
            }
        }

        if (slot < 0)
        {
            droppedEvents++;
            return false;
        }

        packet.CopyTo(events[slot].Buffer);
        events[slot].Length = packet.Length;
        events[slot].Class = feedbackClass;
        events[slot].Order = ++eventOrder;
        events[slot].InUse = true;
        eventCount++;
        long now = time.GetTimestamp();
        ServiceLocked(now);
        ArmLocked(now);
        return true;
    }

    /// <summary>Gets the number of repair requests waiting for an early slot.</summary>
    public int PendingEventCount
    {
        get
        {
            lock (gate)
            {
                return eventCount;
            }
        }
    }

    // RFC 3611 -----------------------------------------------------------------------------------------------------

    /// <summary>The bytes of the XR packet <see cref="TryWriteExtendedReport"/> would write now, or 0 when it has nothing to say.</summary>
    /// <param name="includeReceiverReferenceTime">Whether an RRTR block is wanted.</param>
    public int ExtendedReportLength(bool includeReceiverReferenceTime)
    {
        lock (gate)
        {
            return includeReceiverReferenceTime || peerRrtrCount > 0
                ? RtcpExtendedReportWriter.LengthOf(includeReceiverReferenceTime, peerRrtrCount)
                : 0;
        }
    }

    /// <summary>
    /// Writes the RFC 3611 XR packet of a regular compound: an RRTR block when the leg is receive-only (section 4.4), and a DLRR
    /// sub-block for each receiver reference time report received since (section 4.5). A sub-block that does not fit stays for the next one.
    /// </summary>
    /// <param name="destination">Where the packet goes.</param>
    /// <param name="reporterSsrc">The SSRC of the originator.</param>
    /// <param name="ntp">The NTP timestamp of now, for the RRTR block.</param>
    /// <param name="nowTicks">The time now, for the DLRR delay.</param>
    /// <param name="includeReceiverReferenceTime">Whether to write an RRTR block.</param>
    /// <returns>The bytes written, or 0.</returns>
    public int TryWriteExtendedReport(Span<byte> destination, uint reporterSsrc, ulong ntp, long nowTicks, bool includeReceiverReferenceTime)
    {
        lock (gate)
        {
            int fit = (destination.Length - 8 - (includeReceiverReferenceTime ? 12 : 0) - 4) / 12;
            int count = Math.Min(peerRrtrCount, Math.Max(0, fit));
            if (!includeReceiverReferenceTime && count == 0)
            {
                return 0;
            }

            for (int i = 0; i < count; i++)
            {
                PeerRrtr peer = peerRrtrs[i];
                long elapsed = Math.Max(0, nowTicks - peer.ReceivedTicks);
                dlrrBuffer[i] = new RtcpDlrrSubBlock
                {
                    Ssrc = peer.Ssrc,
                    LastReceiverReport = peer.Middle32,
                    DelaySinceLastReceiverReport = (uint)Math.Min(uint.MaxValue, Scale(elapsed, 65536))
                };
            }

            RtcpPacketStatus status = RtcpExtendedReportWriter.TryWrite(
                new RtcpExtendedReport
                {
                    SenderSsrc = reporterSsrc,
                    HasReceiverReferenceTime = includeReceiverReferenceTime,
                    ReceiverReferenceNtpTimestamp = ntp,
                    DelaySinceLastReceiverReports = dlrrBuffer.AsMemory(0, count)
                },
                destination,
                out int written);
            if (status != RtcpPacketStatus.Success)
            {
                return 0;
            }

            if (includeReceiverReferenceTime)
            {
                localRrtrs[localRrtrCount % MaximumLocalRrtrs] = new LocalRrtr { Ssrc = reporterSsrc, Middle32 = (uint)(ntp >> 16) };
                localRrtrCount++;
            }

            if (count > 0)
            {
                Array.Copy(peerRrtrs, count, peerRrtrs, 0, peerRrtrCount - count);
                peerRrtrCount -= count;
            }

            return written;
        }
    }

    /// <summary>
    /// Applies an XR packet received: the peer's RRTR is kept for a DLRR answer, and a DLRR sub-block that answers one of our own RRTR gives
    /// the round trip, <c>A - LRR - DLRR</c> (RFC 3611 section 4.5).
    /// </summary>
    /// <param name="report">The parsed packet.</param>
    /// <param name="arrivalTicks">When the packet arrived.</param>
    /// <param name="nowNtpMiddle32">The middle 32 bits of the NTP time now, 1/65536 s, on the clock the RRTR blocks use.</param>
    /// <param name="roundTrip">The round trip a DLRR gave.</param>
    /// <returns>True when <paramref name="roundTrip"/> was measured.</returns>
    public bool OnExtendedReport(in RtcpExtendedReport report, long arrivalTicks, uint nowNtpMiddle32, out TimeSpan roundTrip)
    {
        roundTrip = default;
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            if (report.HasReceiverReferenceTime)
            {
                int index = -1;
                for (int i = 0; i < peerRrtrCount; i++)
                {
                    if (peerRrtrs[i].Ssrc == report.SenderSsrc)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    if (peerRrtrCount == MaximumPendingRrtrs)
                    {
                        Array.Copy(peerRrtrs, 1, peerRrtrs, 0, MaximumPendingRrtrs - 1);
                        peerRrtrCount--;
                    }

                    index = peerRrtrCount++;
                }

                peerRrtrs[index] = new PeerRrtr
                {
                    Ssrc = report.SenderSsrc,
                    Middle32 = (uint)(report.ReceiverReferenceNtpTimestamp >> 16),
                    ReceivedTicks = arrivalTicks
                };
            }

            bool measured = false;
            foreach (RtcpDlrrSubBlock sub in report.DelaySinceLastReceiverReports.Span)
            {
                if (sub.LastReceiverReport == 0 || !IsOurRrtr(sub.Ssrc, sub.LastReceiverReport))
                {
                    continue;
                }

                int units = unchecked((int)(nowNtpMiddle32 - sub.LastReceiverReport - sub.DelaySinceLastReceiverReport));
                if (units >= 0)
                {
                    roundTrip = TimeSpan.FromTicks((long)(units * (TimeSpan.TicksPerSecond / 65536.0)));
                    measured = true;
                }
            }

            return measured;
        }
    }

    private bool IsOurRrtr(uint ssrc, uint middle32)
    {
        int count = Math.Min(localRrtrCount, MaximumLocalRrtrs);
        for (int i = 0; i < count; i++)
        {
            if (localRrtrs[i].Ssrc == ssrc && localRrtrs[i].Middle32 == middle32)
            {
                return true;
            }
        }

        return false;
    }

    // Timer ----------------------------------------------------------------------------------------------------------

    /// <summary>Runs one service step now, as the timer does when it fires.</summary>
    internal void Service()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            long now = time.GetTimestamp();
            ServiceLocked(now);
            ArmLocked(now);
        }
    }

    private void OnTimer()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            timerDue = long.MaxValue;
            long now = time.GetTimestamp();
            ServiceLocked(now);
            ArmLocked(now);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        ITimer? disposing;
        ITimer? disposingRepair;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            disposing = timer;
            timer = null;
            disposingRepair = repairTimer;
            repairTimer = null;
        }

        disposing?.Dispose();
        disposingRepair?.Dispose();
    }

    private TimeSpan IntervalLocked() => IntervalFor(averageFeedbackBytes + LowerLayerOverhead, rxBitsPerSecond, account.SessionBandwidth);

    private long IntervalTicksLocked() => (long)(IntervalLocked().TotalSeconds * frequency);

    private void CountReceivedLocked(long arrivalTicks, int wireSize)
    {
        if (rxWindowStart == 0)
        {
            rxWindowStart = arrivalTicks;
        }

        rxWindowBytes += wireSize;
        long elapsed = arrivalTicks - rxWindowStart;
        if (elapsed >= frequency)
        {
            rxBitsPerSecond = (long)(rxWindowBytes * 8.0 * frequency / elapsed);
            account.SetReceivedBitrate(rxBitsPerSecond);
            rxWindowStart = arrivalTicks;
            rxWindowBytes = 0;
        }
    }

    private void ResetRecordLocked()
    {
        twccRing?.Clear();
        for (int i = 0; i < ccfbCount; i++)
        {
            ccfbRings[i].Clear();
        }

        requestPending = false;
        periodicNext = 0;
        lastMediaSsrc = 0;
    }

    private RtpArrivalRing? RingForLocked(uint ssrc)
    {
        for (int i = 0; i < ccfbCount; i++)
        {
            if (ccfbSsrcs[i] == ssrc)
            {
                return ccfbRings[i];
            }
        }

        if (ccfbCount == MaximumTrackedSsrcs)
        {
            return null;
        }

        ccfbSsrcs[ccfbCount] = ssrc;
        return ccfbRings[ccfbCount++] ??= new RtpArrivalRing(RingCapacity);
    }

    /// <summary>
    /// Arms the timer: at the next periodic build, or, when something is ready now, at the account's next expiry (RFC 4585 section 3.5.2
    /// step 3a: what cannot go early waits for the regular slot).
    /// </summary>
    private void ArmLocked(long now)
    {
        if (disposed || timer is null)
        {
            return;
        }

        bool periodic = generate && !periodicStopped && periodicNext != 0 && HasArrivalsLocked();
        bool urgent = eventCount > 0 || (generate && requestPending);
        if (!urgent && !periodic)
        {
            return;
        }

        long due;
        if (urgent || periodicNext <= now)
        {
            // Ready now: the account says when. When it allows early feedback already, the step had no buffer or room: try again soon.
            due = account.CanSendEarly(now) ? now + (frequency / 100) : account.EarlyNextDue;
        }
        else
        {
            due = periodicNext;
        }

        due = Math.Max(due, now + 1);
        if (due >= timerDue)
        {
            // Never later than it is set: every packet comes here, and a timer that is a little late would be put off by each one for as long as
            // they keep coming. One that fires early finds nothing to do and is set again.
            return;
        }

        timerDue = due;
        timer.Change(TimeSpan.FromSeconds((due - now) / (double)frequency), Timeout.InfiniteTimeSpan);
    }

    private bool HasArrivalsLocked()
    {
        if (useCcfb)
        {
            for (int i = 0; i < ccfbCount; i++)
            {
                if (ccfbRings[i].UnreportedCount > 0)
                {
                    return true;
                }
            }

            return false;
        }

        return twccRing is { UnreportedCount: > 0 };
    }

    /// <summary>
    /// One service step: sends the early packet that is due, when the account allows it. Repair requests go first, then congestion
    /// feedback, merged into the same packet (RFC 4585 section 3.5.2 step 2a); what does not fit stays for the next slot.
    /// </summary>
    private void ServiceLocked(long now)
    {
        bool periodicDue = generate && !periodicStopped && periodicNext != 0 && now >= periodicNext;
        bool congestion = generate && (requestPending || periodicDue) && HasArrivalsLocked();
        if (periodicDue && !congestion)
        {
            periodicNext = now + IntervalTicksLocked();
        }

        if (eventCount == 0 && !congestion)
        {
            return;
        }

        if (!account.CanSendEarly(now))
        {
            return;
        }

        bool reduced = account.UseReducedSize(reducedNegotiated);
        bool first = true;
        for (int datagram = 0; datagram < MaximumDatagramsPerSlot; datagram++)
        {
            byte[]? buffer = slab.TryRent();
            if (buffer is null)
            {
                droppedNoBuffer++;
                break;
            }

            Span<byte> span = buffer.AsSpan(0, Math.Min(buffer.Length, transport.RtcpBudget));
            int written = reduced ? 0 : WriteCompoundPrefix(span);
            int prefix = written;
            written += WriteEventsLocked(span[written..]);
            bool more = false;
            if (congestion)
            {
                written += WriteCongestionLocked(span[written..], now, out more);
            }

            if (written == prefix)
            {
                slab.Return(buffer);
                break;
            }

            transport.EnqueueRtcp(buffer, written, final: false, fromSlab: true);
            averageFeedbackBytes = (written / 16.0) + (15.0 / 16.0 * averageFeedbackBytes);
            if (first)
            {
                // One early packet per slot: allow_early is false until the AVPF timer next expires (step 6).
                account.OnEarlySent(now, written + LowerLayerOverhead, compound: !reduced);
                first = false;
            }
            else
            {
                account.OnEarlyContinued(written + LowerLayerOverhead);
            }

            if (eventCount == 0 && !more)
            {
                break;
            }
        }

        if (congestion)
        {
            requestPending = false;
            periodicNext = now + IntervalTicksLocked();
        }
    }

    private int WriteCompoundPrefix(Span<byte> destination)
    {
        uint reporter = transport.ReporterSsrc;
        int written = 0;
        if (RtcpPacketWriter.TryWriteReceiverReport(new RtcpReceiverReport { ReporterSsrc = reporter, Reports = ReadOnlyMemory<RtcpReceptionReportBlock>.Empty }, destination, out int rr) != RtcpPacketStatus.Success)
        {
            return 0;
        }

        written += rr;
        sdesChunk[0] = new RtcpSdesChunk { Ssrc = reporter, Items = sdesItems };
        if (RtcpPacketWriter.TryWriteSourceDescription(new RtcpSourceDescription { Chunks = sdesChunk }, destination[written..], out int sdes) != RtcpPacketStatus.Success)
        {
            return 0;
        }

        return written + sdes;
    }

    private int WriteEventsLocked(Span<byte> destination)
    {
        int written = 0;
        for (int priority = 0; priority < 3 && eventCount > 0; priority++)
        {
            while (true)
            {
                int pick = -1;
                for (int i = 0; i < events.Length; i++)
                {
                    if (events[i].InUse && (int)events[i].Class == priority && (pick < 0 || events[i].Order < events[pick].Order))
                    {
                        pick = i;
                    }
                }

                if (pick < 0 || events[pick].Length > destination.Length - written)
                {
                    break;
                }

                events[pick].Buffer.AsSpan(0, events[pick].Length).CopyTo(destination[written..]);
                written += events[pick].Length;
                events[pick].InUse = false;
                eventCount--;
            }
        }

        return written;
    }

    // Congestion feedback ------------------------------------------------------------------------------------------

    private int WriteCongestionLocked(Span<byte> destination, long now, out bool more)
    {
        more = false;
        int written = useCcfb ? WriteCcfbLocked(destination, now) : WriteTransportCcLocked(destination);
        more = HasArrivalsLocked();
        return written;
    }

    private long ToUnits(long ticks)
    {
        // 250 microsecond units since the component started: exact floor, without overflow at any tick rate.
        long elapsed = Math.Max(0, ticks - epoch);
        return Scale(elapsed, 4000);
    }

    private long Scale(long ticks, long perSecond) => ((ticks / frequency) * perSecond) + (((ticks % frequency) * perSecond) / frequency);

    private int WriteTransportCcLocked(Span<byte> destination)
    {
        RtpArrivalRing? ring = twccRing;
        if (ring is null)
        {
            return 0;
        }

        int total = 0;
        bool firstOfSlot = true;
        while (destination.Length - total >= MinimumTwccPacket)
        {
            if (!ring.TryGetPending(out long from, out long to))
            {
                break;
            }

            if (firstOfSlot && requestPending && requestCount > 0)
            {
                // A -02 request: the last requestCount numbers, at most (the draft's seq count).
                from = Math.Max(Math.Max(from, ring.Base), ring.Highest - requestCount + 1);
            }

            firstOfSlot = false;
            long last = to;
            while (last >= from && !(ring.IsReceived(last) && !ring.IsReported(last)))
            {
                last--;
            }

            if (last < from)
            {
                // Nothing the sender has not seen: the span's arrivals were reported already.
                ring.MarkReported(from, to + 1);
                break;
            }

            to = last;

            long first = from;
            while (!(ring.IsReceived(first) && !ring.IsReported(first)))
            {
                first++;
            }

            long firstUnits = ToUnits(ring.TicksOf(first));
            long referenceUnits = (firstUnits >> 8) << 8;
            Span<byte> packet = destination.Slice(total, Math.Min(destination.Length - total, MaximumFeedbackPacketBytes));
            if (RtcpTwccFeedbackWriter.TryBegin(
                    packet,
                    twccScratch,
                    transport.ReporterSsrc,
                    lastMediaSsrc != 0 ? lastMediaSsrc : transport.ReporterSsrc,
                    (ushort)from,
                    (uint)((firstUnits >> 8) & 0x00FF_FFFF),
                    feedbackCount,
                    out RtcpTwccFeedbackWriter writer) != RtcpPacketStatus.Success)
            {
                break;
            }

            long previous = referenceUnits;
            long ext = from;
            for (; ext <= to; ext++)
            {
                RtcpTwccAddResult added;
                if (ring.IsReceived(ext) && !ring.IsReported(ext))
                {
                    long units = ToUnits(ring.TicksOf(ext));
                    long delta = units - previous;
                    added = delta is >= int.MinValue and <= int.MaxValue ? writer.TryAddReceived((int)delta) : RtcpTwccAddResult.DeltaOutOfRange;
                    if (added == RtcpTwccAddResult.Added)
                    {
                        previous = units;
                    }
                }
                else
                {
                    // Not received yet, or reported as received before: draft-01 section 3.1 states the overlap as "not received".
                    added = writer.TryAddNotReceived();
                }

                if (added != RtcpTwccAddResult.Added)
                {
                    break;
                }
            }

            if (writer.StatusCount == 0 || writer.TryFinish(out int written) != RtcpPacketStatus.Success)
            {
                break;
            }

            ring.MarkReported(from, ext);
            total += written;
            feedbackCount++;
            congestionPackets++;
            transport.CountFeedbackSent(v2 ? RtpFeedbackMechanism.TransportCcV2 : RtpFeedbackMechanism.TransportCc);
        }

        return total;
    }

    private int WriteCcfbLocked(Span<byte> destination, long now)
    {
        metricScratch ??= new RtcpCongestionControlMetric[RtcpCongestionControlFeedbackReader.MaximumMetricsPerBlock];
        if (RtcpCongestionControlFeedbackWriter.TryBegin(destination, transport.ReporterSsrc, out RtcpCongestionControlFeedbackWriter writer) != RtcpPacketStatus.Success)
        {
            return 0;
        }

        uint reportTimestamp = (uint)(RtpRtcpScheduler.ToNtp(transport.Rtcp.Now) >> 16);
        for (int index = 0; index < ccfbCount; index++)
        {
            RtpArrivalRing ring = ccfbRings[index];
            if (!ring.TryGetPending(out long from, out long to))
            {
                continue;
            }

            long count = to - from + 1;
            int room = (destination.Length - writer.Length - 8 - 4) / 2;
            if (room < 1)
            {
                break;
            }

            // The oldest numbers first, as many as the packet takes (RFC 8888 section 3.1: split a report that does not fit the path MTU);
            // the rest stays pending for the next packet.
            int take = (int)Math.Min(Math.Min(count, RtcpCongestionControlFeedbackReader.MaximumMetricsPerBlock), room);
            for (int i = 0; i < take; i++)
            {
                long ext = from + i;
                metricScratch[i] = ring.IsReceived(ext) ? Metric(ring.TicksOf(ext), now) : RtcpCongestionControlMetric.NotReceived;
            }

            if (writer.TryAddBlock(ccfbSsrcs[index], (ushort)from, metricScratch.AsSpan(0, take)) != RtcpPacketStatus.Success)
            {
                break;
            }

            ring.MarkReported(from, from + take);
        }

        if (writer.BlockCount == 0 || writer.TryFinish(reportTimestamp, out int written) != RtcpPacketStatus.Success)
        {
            return 0;
        }

        congestionPackets++;
        transport.CountFeedbackSent(RtpFeedbackMechanism.CongestionControlFeedback);
        return written;
    }

    /// <summary>The packet metric block of an arrival (RFC 8888 section 3.1): its offset before the report timestamp in 1/1024 s.</summary>
    private RtcpCongestionControlMetric Metric(long arrivalTicks, long reportTicks)
    {
        long age = reportTicks - arrivalTicks;
        if (age < 0)
        {
            return RtcpCongestionControlMetric.ReceivedPacket(RtcpCongestionControlMetric.UnavailableOffset);
        }

        long offset = Scale(age, 1024);
        return RtcpCongestionControlMetric.ReceivedPacket(offset > 8189 ? RtcpCongestionControlMetric.OverRangeOffset : (int)offset);
    }
}
