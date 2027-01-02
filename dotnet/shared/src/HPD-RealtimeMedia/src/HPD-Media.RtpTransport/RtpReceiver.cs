#nullable enable

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks.Sources;
using HPD.Media.Rtp;

namespace HPD.Media.RtpTransport;

/// <summary>
/// One received RTP packet, leased from its <see cref="RtpReceiver"/>: the plaintext header, the payload, the header
/// extension values, and the arrival time. Dispose it to return its buffer; the memory is valid until then.
/// </summary>
public readonly struct RtpIncomingPacket : IDisposable
{
    private readonly RtpPacketLease? lease;
    private readonly int version;

    internal RtpIncomingPacket(
        RtpPacketLease lease,
        int version,
        RtpHeader header,
        ReadOnlyMemory<byte> payload,
        ReadOnlyMemory<byte> extensionData,
        RtpExtensionValues extensions,
        ReadOnlyMemory<byte> dependencyDescriptor,
        DateTimeOffset arrivalTime,
        bool skipped,
        bool recovered)
    {
        this.lease = lease;
        IsSkipped = skipped;
        IsRecovered = recovered;
        this.version = version;
        Header = header;
        Payload = payload;
        ExtensionData = extensionData;
        Extensions = extensions;
        DependencyDescriptor = dependencyDescriptor;
        ArrivalTime = arrivalTime;
    }

    /// <summary>
    /// Gets a value indicating whether the transport dropped this packet before decoding because its payload type is not one the
    /// section receives (RFC 9143 section 9.2). Only <see cref="Header"/> and <see cref="ArrivalTime"/> are set; the reader steps over the sequence number
    /// without treating it as a loss.
    /// </summary>
    public bool IsSkipped { get; }

    /// <summary>
    /// Gets a value indicating whether the packet is a retransmission the transport recovered from an RTX packet (RFC 4588 section 4): its
    /// header is the original's (SSRC, sequence number and payload type restored), but <see cref="ArrivalTime"/> is the retransmission's, not the
    /// original's, so it is late by a round trip and no sample of the network's jitter (RFC 3550 section 6.4.1).
    /// </summary>
    public bool IsRecovered { get; }

    /// <summary>Gets the RTP header; <see cref="RtpHeader.ExtensionProfile"/> says how <see cref="ExtensionData"/> is laid out.</summary>
    public RtpHeader Header { get; }

    /// <summary>Gets the payload, without padding.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>Gets the raw header extension block, or empty.</summary>
    public ReadOnlyMemory<byte> ExtensionData { get; }

    /// <summary>Gets the header extension values the transport understood (the audio level, when negotiated and present).</summary>
    public RtpExtensionValues Extensions { get; }

    /// <summary>Gets the dependency descriptor of a video packet, unread, or empty when none was negotiated or the packet has none.</summary>
    public ReadOnlyMemory<byte> DependencyDescriptor { get; }

    /// <summary>Gets when the packet arrived, by the transport's <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset ArrivalTime { get; }

    /// <summary>Returns the packet's buffer. Disposing twice, or a copy of the struct, is harmless.</summary>
    public void Dispose() => lease?.Release(version);
}

/// <summary>A reusable packet slot of a receiver: it holds one pooled buffer while a packet is queued or leased.</summary>
internal sealed class RtpPacketLease
{
    private readonly RtpReceiver owner;
    private int version;

    public RtpPacketLease(RtpReceiver owner) => this.owner = owner;

    public byte[]? Buffer { get; set; }

    public int Length { get; set; }

    public RtpWireView View { get; set; }

    public RtpExtensionValues Extensions { get; set; }

    /// <summary>Where the dependency descriptor lies in <see cref="Buffer"/>.</summary>
    public (int Offset, int Length) DependencyDescriptor { get; set; }

    public DateTimeOffset Arrival { get; set; }

    public bool Skipped { get; set; }

    public bool Recovered { get; set; }

    public int Version => Volatile.Read(ref version);

    /// <summary>Releases the buffer and returns the slot to its receiver, once per lease.</summary>
    public void Release(int expected)
    {
        if (Interlocked.CompareExchange(ref version, expected + 1, expected) != expected)
        {
            return;
        }

        byte[]? buffer = Buffer;
        Buffer = null;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        owner.Recycle(this);
    }
}

/// <summary>
/// The receiving half of a media section (W3C WebRTC <c>RTCRtpReceiver</c>): the packets the transport routed to it, read
/// with <see cref="ReadAsync"/>, and the last RTCP sender report of its remote sender.
/// </summary>
/// <remarks>
/// Packets queue up to <see cref="RtpTransportOptions.AudioReceiveCapacity"/> or <see cref="RtpTransportOptions.VideoReceiveCapacity"/>; when the reader falls behind, the oldest is
/// dropped and counted. Leases come from reusable slots and pooled buffers, so a steady stream allocates nothing. One
/// reader at a time. The receiver completes when it is removed or the transport is disposed.
/// </remarks>
public sealed class RtpReceiver
{
    private readonly RtpTransport transport;
    private readonly ReceiveQueue queue;
    private readonly int capacity;
    private readonly Stack<RtpPacketLease> freeSlots = new();
    private readonly object slotGate = new();
    private Settings settings = Settings.Empty;
    private long packetsReceived;
    private long bytesReceived;
    private long senderReports;
    private long nacksSent;
    private long nackRequests;
    private long pictureLossSent;
    private long fullIntraSent;
    private long recovered;
    private long recoveredDuplicates;
    private long repairHorizonTicks = DefaultRepairHorizon.Ticks;
    private readonly RtpCoalescedWorkItem keyFrameSignal;
    private Action<RtpKeyFrameReason>? keyFrameNeeded;
    private long retiredLost;
    private int lostFrozen;
    private readonly object reportGate = new();
    private RtpRemoteSenderReport? remoteSenderReport;

    // The last report of each of a few SSRCs: a media stream and its RTX stream report one after the other.
    private readonly RtpRemoteSenderReport?[] reportsBySsrc = new RtpRemoteSenderReport?[4];
    private int nextReportSlot;

    internal RtpReceiver(RtpTransport transport, RtpMediaKind kind, int capacity)
    {
        this.transport = transport;
        Kind = kind;
        queue = new ReceiveQueue(capacity);
        this.capacity = capacity;
        keyFrameSignal = new RtpCoalescedWorkItem(RunKeyFrameNeeded);
    }

    /// <summary>The default for <see cref="RepairHorizon"/>: a packet is worth requesting for a second after it went missing.</summary>
    public static readonly TimeSpan DefaultRepairHorizon = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets how long a missing packet is worth requesting (design section 3.4): NACK retries for a packet end this long after the gap
    /// was found, because a retransmission that late is of no use. The consumer sets it from its own limit: an audio pipeline sets its
    /// jitter buffer's maximum. The default is one second.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or less, or above one minute.</exception>
    public TimeSpan RepairHorizon
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref repairHorizonTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, nameof(value));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMinutes(1), nameof(value));
            Volatile.Write(ref repairHorizonTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Raised when the receiver needs a key frame it cannot repair its way to: the NACK list overflowed (<see cref="RtpKeyFrameReason.RepairOverflow"/>).
    /// The consumer decides what to do, typically <see cref="RequestKeyFrame"/> for a video decoder; audio does nothing. It is raised on a pool
    /// thread, outside every lock of the transport, and several raises before it runs are delivered as one with the latest reason.
    /// </summary>
    public event Action<RtpKeyFrameReason>? KeyFrameNeeded
    {
        add
        {
            Action<RtpKeyFrameReason>? current = Volatile.Read(ref keyFrameNeeded);
            while (true)
            {
                Action<RtpKeyFrameReason>? combined = (Action<RtpKeyFrameReason>?)Delegate.Combine(current, value);
                Action<RtpKeyFrameReason>? seen = Interlocked.CompareExchange(ref keyFrameNeeded, combined, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }

                current = seen;
            }
        }

        remove
        {
            Action<RtpKeyFrameReason>? current = Volatile.Read(ref keyFrameNeeded);
            while (true)
            {
                Action<RtpKeyFrameReason>? combined = (Action<RtpKeyFrameReason>?)Delegate.Remove(current, value);
                Action<RtpKeyFrameReason>? seen = Interlocked.CompareExchange(ref keyFrameNeeded, combined, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }

                current = seen;
            }
        }
    }

    /// <summary>
    /// Asks the sender for a key frame with one picture loss indication (RFC 4585 section 6.3.1), at most every 200 ms or every round trip when
    /// longer. It is not repeated: the consumer knows whether the picture still needs a key frame and asks again. A full intra request is never sent
    /// for a loss (RFC 5104 section 4.3.1.2): use <see cref="RequestDecoderRefresh"/> for a decoder that needs a refresh point.
    /// </summary>
    /// <param name="reason">Why the key frame is needed. Every reason is a loss.</param>
    /// <returns>False when nothing was sent: the last indication is too recent, the peer did not negotiate <c>nack pli</c> for a codec the receiver takes, the receiver has no media source yet, or it ended.</returns>
    public bool RequestKeyFrame(RtpKeyFrameReason reason)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not defined.");
        }

        return transport.RequestPictureLoss(this);
    }

    /// <summary>
    /// Asks the sender for a decoder refresh point with a full intra request (RFC 5104 section 4.3.1): for a new decoder, a switched stream, or a
    /// joining receiver, when <c>ccm fir</c> was negotiated. Each new request takes the next sequence number of its target, and a repetition
    /// (every 200 ms, or a round trip, while the request stands) keeps its number (section 4.3.1.1).
    /// </summary>
    /// <returns>False when nothing was asked: <c>ccm fir</c> was not negotiated for a codec the receiver takes, the receiver has no media source yet, or it ended.</returns>
    public bool RequestDecoderRefresh() => transport.RequestFullIntra(this);

    /// <summary>Tells the receiver that a key frame, or a decoder refresh point, arrived: a full intra request that stands ends.</summary>
    public void KeyFrameReceived() => transport.KeyFrameReceived(this);

    /// <summary>
    /// Stops asking for the missing packets of <paramref name="ssrc"/> before <paramref name="sequenceNumber"/>: what needed them is decoded or
    /// given up. One that arrives anyway is still delivered.
    /// </summary>
    /// <param name="ssrc">A media SSRC of the receiver; another SSRC is ignored.</param>
    /// <param name="sequenceNumber">The first number still wanted.</param>
    public void StopRepairBefore(uint ssrc, ushort sequenceNumber) => transport.StopRepairBefore(this, ssrc, sequenceNumber);

    /// <summary>Gets the round trip the transport measured, or null while it has no fresh measurement.</summary>
    public TimeSpan? RoundTripTime
    {
        get
        {
            TimeSpan measured = transport.MeasuredRoundTrip;
            return measured > TimeSpan.Zero ? measured : null;
        }
    }

    /// <summary>Gets the media kind.</summary>
    public RtpMediaKind Kind { get; }

    /// <summary>Gets the media identifier of the receiver's section under BUNDLE, or null.</summary>
    public string? Mid => Volatile.Read(ref settings).Mid;

    /// <summary>Gets the SSRCs the transport routes to this receiver now: the remote description's, signaling's, and those learned from earlier packets.</summary>
    public IReadOnlyList<uint> RemoteSsrcs => transport.GetRemoteSsrcs(this);

    /// <summary>Gets a value indicating whether the receiver ended: it was removed or the transport was disposed.</summary>
    public bool IsCompleted => queue.IsCompleted;

    /// <summary>Gets the last RTCP sender report received from one of the receiver's remote SSRCs, or null before one arrived.</summary>
    public RtpRemoteSenderReport? RemoteSenderReport
    {
        get
        {
            lock (reportGate)
            {
                return remoteSenderReport;
            }
        }
    }

    /// <summary>Gets the last RTCP sender report received from one of the receiver's remote SSRCs.</summary>
    /// <param name="ssrc">The SSRC.</param>
    /// <param name="report">The report.</param>
    /// <returns>False before one arrived, or when more SSRCs than are kept reported since.</returns>
    public bool TryGetRemoteSenderReport(uint ssrc, out RtpRemoteSenderReport report)
    {
        lock (reportGate)
        {
            foreach (RtpRemoteSenderReport? candidate in reportsBySsrc)
            {
                if (candidate is { } found && found.Ssrc == ssrc)
                {
                    report = found;
                    return true;
                }
            }
        }

        report = default;
        return false;
    }

    /// <summary>Gets the receiver's statistics.</summary>
    public RtpReceiverStatistics Statistics => new()
    {
        PacketsReceived = Interlocked.Read(ref packetsReceived),
        BytesReceived = Interlocked.Read(ref bytesReceived),
        PacketsDropped = queue.Dropped,
        SenderReportsReceived = Interlocked.Read(ref senderReports),
        NacksSent = Interlocked.Read(ref nacksSent),
        NackRequests = Interlocked.Read(ref nackRequests),
        PictureLossIndicationsSent = Interlocked.Read(ref pictureLossSent),
        FullIntraRequestsSent = Interlocked.Read(ref fullIntraSent),
        RecoveredPackets = Interlocked.Read(ref recovered),
        RecoveredDuplicatesDropped = Interlocked.Read(ref recoveredDuplicates),
        PacketsLost = Interlocked.Read(ref retiredLost) + (Volatile.Read(ref lostFrozen) != 0 ? 0 : transport.Rtcp.LostPackets(transport.GetRemoteSsrcs(this)))
    };

    internal bool CanReceive => Volatile.Read(ref settings).CanReceive && !queue.IsCompleted;

    internal byte[] MidBytes => Volatile.Read(ref settings).MidBytes;

    /// <summary>Gets the codecs the receiver negotiated, or none when it cannot receive.</summary>
    internal IReadOnlyList<RtpCodecParameters> NegotiatedCodecs => Volatile.Read(ref settings) is { CanReceive: true } current ? current.Codecs : [];

    /// <summary>Whether the receiver takes the payload type as media: an RTX format is known to the transport but never media.</summary>
    internal bool ReceivesPayloadType(byte payloadType)
    {
        PayloadSlot slot = Volatile.Read(ref settings).Payloads[payloadType & 0x7F];
        return slot.Known && !slot.IsRtx;
    }

    internal bool TryGetPayload(byte payloadType, out RtpPayloadInfo info)
    {
        PayloadSlot slot = Volatile.Read(ref settings).Payloads[payloadType & 0x7F];
        info = new RtpPayloadInfo(payloadType, slot.ClockRate, slot.CountsForJitter, slot.Nack, slot.IsRtx, slot.AssociatedPayloadType, slot.Remb);
        return slot.Known;
    }

    /// <summary>Gets a value indicating whether an RTX format is negotiated for the receiver (RFC 4588 section 8.1).</summary>
    internal bool RtxNegotiated => Volatile.Read(ref settings).RtxNegotiated;

    /// <summary>Whether the receiver takes the generic NACK feedback (a codec it receives negotiated <c>nack</c>).</summary>
    internal bool GeneratesNack => Volatile.Read(ref settings).GeneratesNack;

    internal bool RequestsPictureLoss => Volatile.Read(ref settings).RequestsPictureLoss;

    internal bool RequestsFullIntra => Volatile.Read(ref settings).RequestsFullIntra;

    internal void CountNackSent(int requests)
    {
        Interlocked.Increment(ref nacksSent);
        Interlocked.Add(ref nackRequests, requests);
    }

    // For tests: every packet the reader is given, the skipped ones too, counted before the datagram's processing returns.
    internal long PacketsQueued => queue.Enqueued;

    internal void CountPictureLossSent() => Interlocked.Increment(ref pictureLossSent);

    internal void CountFullIntraSent() => Interlocked.Increment(ref fullIntraSent);

    internal void CountRecoveredDuplicate() => Interlocked.Increment(ref recoveredDuplicates);

    /// <summary>Raises <see cref="KeyFrameNeeded"/> through the coalescing work item: latest reason wins, never under a lock of the transport.</summary>
    internal void RaiseKeyFrameNeeded(RtpKeyFrameReason reason) => keyFrameSignal.Raise((int)reason);

    private void RunKeyFrameNeeded(int reason)
    {
        Action<RtpKeyFrameReason>? handler = Volatile.Read(ref keyFrameNeeded);
        if (handler is null)
        {
            return;
        }

        try
        {
            handler((RtpKeyFrameReason)reason);
        }
        catch (Exception exception)
        {
            transport.OnCallbackFailed("KeyFrameNeeded", exception);
        }
    }

    /// <summary>
    /// Reads the next packet, waiting for one. Returns null once the receiver completed; completion discards the packets
    /// still queued.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public ValueTask<RtpIncomingPacket?> ReadAsync(CancellationToken cancellationToken = default) => queue.ReadAsync(this, cancellationToken);

    /// <summary>
    /// Checks the RTX formats of a receiver's codecs before anything is applied (RFC 9429 section 5.10): each needs an <c>apt</c> that names another
    /// payload type of the same list.
    /// </summary>
    internal static void ValidateCodecs(IReadOnlyList<RtpCodecParameters> codecs)
    {
        foreach (RtpCodecParameters codec in codecs)
        {
            if (!codec.IsRtx)
            {
                continue;
            }

            codec.TryGetRtxParameters(out byte apt, out _);
            bool named = false;
            foreach (RtpCodecParameters other in codecs)
            {
                named |= other.PayloadType == apt && !other.IsRtx;
            }

            if (!named)
            {
                throw new ArgumentException($"The RTX payload type {codec.PayloadType} names payload type {apt}, which is not a format of the section (RFC 9429 section 5.10).", "parameters.Codecs");
            }
        }
    }

    internal void Apply(RtpReceiverParameters parameters)
    {
        var payloads = new PayloadSlot[128];
        bool rtx = false;
        bool nack = false;
        bool pli = false;
        bool fir = false;
        foreach (RtpCodecParameters codec in parameters.Codecs)
        {
            if (codec.IsRtx)
            {
                // RFC 4588 section 8.1: an RTX format maps back to a payload type of the section through apt (checked by ValidateCodecs).
                codec.TryGetRtxParameters(out byte apt, out _);
                payloads[codec.PayloadType & 0x7F] = new PayloadSlot(true, codec.ClockRate, false, false, true, apt, false);
                rtx = true;
                continue;
            }

            RtpCodecFeedback feedback = RtpCodecFeedback.Of(codec);
            nack |= feedback.Nack;
            pli |= feedback.PictureLossIndication;
            fir |= feedback.FullIntraRequest;
            payloads[codec.PayloadType & 0x7F] = new PayloadSlot(true, codec.ClockRate, codec.CountsForJitter, feedback.Nack, false, 0, feedback.ReceiverEstimatedMaximumBitrate);
        }

        string? mid = parameters.Mid;
        Volatile.Write(ref settings, new Settings(parameters.CanReceive, mid, mid is null ? [] : Encoding.UTF8.GetBytes(mid), payloads, [.. parameters.Codecs], rtx, nack, pli, fir));
    }

    internal void Deliver(ReadOnlySpan<byte> packet, in RtpWireView view, RtpExtensionValues extensions, ReadOnlySpan<byte> dependencyDescriptor, DateTimeOffset arrival,
        bool isRecovered = false)
    {
        RtpPacketLease lease = RentSlot();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(packet.Length);
        packet.CopyTo(buffer);
        lease.Buffer = buffer;
        lease.Length = packet.Length;
        lease.View = view;
        lease.Extensions = extensions;
        lease.DependencyDescriptor = packet.Overlaps(dependencyDescriptor, out int offset) ? (offset, dependencyDescriptor.Length) : default;
        lease.Arrival = arrival;
        lease.Skipped = false;
        lease.Recovered = isRecovered;
        if (queue.TryEnqueue(lease))
        {
            Interlocked.Increment(ref packetsReceived);
            Interlocked.Add(ref bytesReceived, packet.Length);
            if (isRecovered)
            {
                Interlocked.Increment(ref recovered);
            }
        }
        else
        {
            lease.Release(lease.Version);
        }
    }

    internal void DeliverSkipped(in RtpWireView view, DateTimeOffset arrival)
    {
        if (!CanReceive)
        {
            return;
        }

        RtpPacketLease lease = RentSlot();
        lease.Buffer = null;
        lease.Length = 0;
        lease.View = view;
        lease.Extensions = default;
        lease.DependencyDescriptor = default;
        lease.Arrival = arrival;
        lease.Skipped = true;
        lease.Recovered = false;
        if (!queue.TryEnqueue(lease))
        {
            lease.Release(lease.Version);
        }
    }

    internal void OnSenderReport(in RtpRemoteSenderReport report)
    {
        lock (reportGate)
        {
            remoteSenderReport = report;
            int slot = -1;
            for (int i = 0; i < reportsBySsrc.Length && slot < 0; i++)
            {
                if (reportsBySsrc[i] is not { } held || held.Ssrc == report.Ssrc)
                {
                    slot = i;
                }
            }

            if (slot < 0)
            {
                slot = nextReportSlot;
                nextReportSlot = (nextReportSlot + 1) % reportsBySsrc.Length;
            }

            reportsBySsrc[slot] = report;
        }

        Interlocked.Increment(ref senderReports);
    }

    internal void AddRetiredLostPackets(long lost) => Interlocked.Add(ref retiredLost, lost);

    /// <summary>Keeps the lost-packet count as it stands, for a receiver whose transport or place on it ends: the reception reports that fed it go away with it.</summary>
    internal void FreezeLostPackets()
    {
        if (Interlocked.Exchange(ref lostFrozen, 1) == 0)
        {
            Interlocked.Add(ref retiredLost, transport.Rtcp.LostPackets(transport.GetRemoteSsrcs(this)));
        }
    }

    internal void Complete()
    {
        keyFrameSignal.Stop();
        queue.Complete();
    }

    internal void Recycle(RtpPacketLease lease)
    {
        lock (slotGate)
        {
            if (freeSlots.Count < capacity)
            {
                freeSlots.Push(lease);
            }
        }
    }

    private RtpPacketLease RentSlot()
    {
        lock (slotGate)
        {
            if (freeSlots.TryPop(out RtpPacketLease? lease))
            {
                return lease;
            }
        }

        return new RtpPacketLease(this);
    }

    private readonly record struct PayloadSlot(bool Known, int ClockRate, bool CountsForJitter, bool Nack, bool IsRtx, byte AssociatedPayloadType, bool Remb);

    private sealed record Settings(
        bool CanReceive,
        string? Mid,
        byte[] MidBytes,
        PayloadSlot[] Payloads,
        RtpCodecParameters[] Codecs,
        bool RtxNegotiated,
        bool GeneratesNack,
        bool RequestsPictureLoss,
        bool RequestsFullIntra)
    {
        public static readonly Settings Empty = new(false, null, [], new PayloadSlot[128], [], false, false, false, false);
    }

    /// <summary>
    /// A bounded queue of received packets for one reader, with a reusable waiter, so a steady stream allocates nothing.
    /// </summary>
    private sealed class ReceiveQueue : IValueTaskSource<bool>, IThreadPoolWorkItem
    {
        private readonly object gate = new();
        private readonly RtpPacketLease?[] ring;
        private ManualResetValueTaskSourceCore<bool> waiter = new() { RunContinuationsAsynchronously = false };
        private bool wakeResult;
        private int head;
        private int count;
        private bool waiting;
        private bool completed;
        private long dropped;
        private long enqueued;

        public ReceiveQueue(int capacity) => ring = new RtpPacketLease?[capacity];

        public long Dropped => Interlocked.Read(ref dropped);

        public long Enqueued => Interlocked.Read(ref enqueued);

        public bool IsCompleted
        {
            get
            {
                lock (gate)
                {
                    return completed;
                }
            }
        }

        public bool TryEnqueue(RtpPacketLease lease)
        {
            RtpPacketLease? evicted = null;
            bool wake = false;
            lock (gate)
            {
                if (completed)
                {
                    return false;
                }

                if (count == ring.Length)
                {
                    evicted = ring[head];
                    ring[head] = null;
                    head = (head + 1) % ring.Length;
                    count--;
                    dropped++;
                }

                ring[(head + count) % ring.Length] = lease;
                count++;
                enqueued++;
                if (waiting)
                {
                    waiting = false;
                    wake = true;
                }
            }

            evicted?.Release(evicted.Version);
            if (wake)
            {
                Wake(result: true);
            }

            return true;
        }

        public void Complete()
        {
            bool wake = false;
            List<RtpPacketLease>? discarded = null;
            lock (gate)
            {
                if (completed)
                {
                    return;
                }

                completed = true;
                while (count > 0)
                {
                    (discarded ??= []).Add(ring[head]!);
                    ring[head] = null;
                    head = (head + 1) % ring.Length;
                    count--;
                }

                if (waiting)
                {
                    waiting = false;
                    wake = true;
                }
            }

            if (discarded is not null)
            {
                foreach (RtpPacketLease lease in discarded)
                {
                    lease.Release(lease.Version);
                }
            }

            if (wake)
            {
                Wake(result: false);
            }
        }

        /// <summary>Completes the reader's wait on a pool thread, through this preallocated work item: no allocation per wake-up.</summary>
        private void Wake(bool result)
        {
            wakeResult = result;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        void IThreadPoolWorkItem.Execute() => waiter.SetResult(wakeResult);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<RtpIncomingPacket?> ReadAsync(RtpReceiver owner, CancellationToken cancellationToken)
        {
            while (true)
            {
                short token;
                lock (gate)
                {
                    if (count > 0)
                    {
                        RtpPacketLease lease = ring[head]!;
                        ring[head] = null;
                        head = (head + 1) % ring.Length;
                        count--;
                        return Create(lease);
                    }

                    if (completed)
                    {
                        return null;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    waiter.Reset();
                    waiting = true;
                    token = waiter.Version;
                }

                using (cancellationToken.CanBeCanceled
                    ? cancellationToken.UnsafeRegister(static state => ((ReceiveQueue)state!).CancelWait(), this)
                    : default)
                {
                    try
                    {
                        _ = await new ValueTask<bool>(this, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
            }
        }

        private static RtpIncomingPacket Create(RtpPacketLease lease)
        {
            RtpWireView view = lease.View;
            if (lease.Skipped)
            {
                return new RtpIncomingPacket(lease, lease.Version, view.ToHeader(), ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, default, ReadOnlyMemory<byte>.Empty, lease.Arrival, skipped: true, recovered: false);
            }

            byte[] buffer = lease.Buffer!;
            return new RtpIncomingPacket(
                lease,
                lease.Version,
                view.ToHeader(),
                buffer.AsMemory(view.PayloadOffset, view.PayloadLength),
                view.ExtensionLength > 0 ? buffer.AsMemory(view.ExtensionOffset, view.ExtensionLength) : ReadOnlyMemory<byte>.Empty,
                lease.Extensions,
                buffer.AsMemory(lease.DependencyDescriptor.Offset, lease.DependencyDescriptor.Length),
                lease.Arrival,
                skipped: false,
                recovered: lease.Recovered);
        }

        private void CancelWait()
        {
            bool wake = false;
            lock (gate)
            {
                if (waiting)
                {
                    waiting = false;
                    wake = true;
                }
            }

            if (wake)
            {
                waiter.SetException(new OperationCanceledException());
            }
        }

        public bool GetResult(short token) => waiter.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => waiter.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            waiter.OnCompleted(continuation, state, token, flags);
    }
}
