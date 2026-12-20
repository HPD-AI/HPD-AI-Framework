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
        DateTimeOffset arrivalTime,
        bool skipped)
    {
        this.lease = lease;
        IsSkipped = skipped;
        this.version = version;
        Header = header;
        Payload = payload;
        ExtensionData = extensionData;
        Extensions = extensions;
        ArrivalTime = arrivalTime;
    }

    /// <summary>
    /// Gets a value indicating whether the transport dropped this packet before decoding because its payload type is not one the
    /// section receives (RFC 9143 section 9.2). Only <see cref="Header"/> and <see cref="ArrivalTime"/> are set; the reader steps over the sequence number
    /// without treating it as a loss.
    /// </summary>
    public bool IsSkipped { get; }

    /// <summary>Gets the RTP header; <see cref="RtpHeader.ExtensionProfile"/> says how <see cref="ExtensionData"/> is laid out.</summary>
    public RtpHeader Header { get; }

    /// <summary>Gets the payload, without padding.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>Gets the raw header extension block, or empty.</summary>
    public ReadOnlyMemory<byte> ExtensionData { get; }

    /// <summary>Gets the header extension values the transport understood (the audio level, when negotiated and present).</summary>
    public RtpExtensionValues Extensions { get; }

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

    public DateTimeOffset Arrival { get; set; }

    public bool Skipped { get; set; }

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
/// Packets queue up to <see cref="RtpTransportOptions.ReceiveCapacity"/>; when the reader falls behind, the oldest is
/// dropped and counted. Leases come from reusable slots and pooled buffers, so a steady stream allocates nothing. One
/// reader at a time. The receiver completes when it is removed or the transport is disposed.
/// </remarks>
public sealed class RtpReceiver
{
    private readonly RtpTransport transport;
    private readonly ReceiveQueue queue;
    private readonly Stack<RtpPacketLease> freeSlots = new();
    private readonly object slotGate = new();
    private Settings settings = Settings.Empty;
    private long packetsReceived;
    private long bytesReceived;
    private long senderReports;
    private long retiredLost;
    private int lostFrozen;
    private readonly object reportGate = new();
    private RtpRemoteSenderReport? remoteSenderReport;

    internal RtpReceiver(RtpTransport transport, RtpMediaKind kind, int capacity)
    {
        this.transport = transport;
        Kind = kind;
        queue = new ReceiveQueue(capacity);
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

    /// <summary>Gets the receiver's statistics.</summary>
    public RtpReceiverStatistics Statistics => new()
    {
        PacketsReceived = Interlocked.Read(ref packetsReceived),
        BytesReceived = Interlocked.Read(ref bytesReceived),
        PacketsDropped = queue.Dropped,
        SenderReportsReceived = Interlocked.Read(ref senderReports),
        PacketsLost = Interlocked.Read(ref retiredLost) + (Volatile.Read(ref lostFrozen) != 0 ? 0 : transport.Rtcp.LostPackets(transport.GetRemoteSsrcs(this)))
    };

    internal bool CanReceive => Volatile.Read(ref settings).CanReceive && !queue.IsCompleted;

    internal byte[] MidBytes => Volatile.Read(ref settings).MidBytes;

    /// <summary>Gets the codecs the receiver negotiated, or none when it cannot receive.</summary>
    internal IReadOnlyList<RtpCodecParameters> NegotiatedCodecs => Volatile.Read(ref settings) is { CanReceive: true } current ? current.Codecs : [];

    internal bool ReceivesPayloadType(byte payloadType) => Volatile.Read(ref settings).Payloads[payloadType & 0x7F].Known;

    internal bool TryGetPayload(byte payloadType, out RtpPayloadInfo info)
    {
        PayloadSlot slot = Volatile.Read(ref settings).Payloads[payloadType & 0x7F];
        info = new RtpPayloadInfo(payloadType, slot.ClockRate, slot.CountsForJitter);
        return slot.Known;
    }

    /// <summary>
    /// Reads the next packet, waiting for one. Returns null once the receiver completed; completion discards the packets
    /// still queued.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public ValueTask<RtpIncomingPacket?> ReadAsync(CancellationToken cancellationToken = default) => queue.ReadAsync(this, cancellationToken);

    internal void Apply(RtpReceiverParameters parameters)
    {
        var payloads = new PayloadSlot[128];
        foreach (RtpCodecParameters codec in parameters.Codecs)
        {
            payloads[codec.PayloadType & 0x7F] = new PayloadSlot(true, codec.ClockRate, codec.CountsForJitter);
        }

        string? mid = parameters.Mid;
        Volatile.Write(ref settings, new Settings(parameters.CanReceive, mid, mid is null ? [] : Encoding.UTF8.GetBytes(mid), payloads, [.. parameters.Codecs]));
    }

    internal void Deliver(ReadOnlySpan<byte> packet, in RtpWireView view, RtpExtensionValues extensions, DateTimeOffset arrival)
    {
        RtpPacketLease lease = RentSlot();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(packet.Length);
        packet.CopyTo(buffer);
        lease.Buffer = buffer;
        lease.Length = packet.Length;
        lease.View = view;
        lease.Extensions = extensions;
        lease.Arrival = arrival;
        lease.Skipped = false;
        if (queue.TryEnqueue(lease))
        {
            Interlocked.Increment(ref packetsReceived);
            Interlocked.Add(ref bytesReceived, packet.Length);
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
        lease.Arrival = arrival;
        lease.Skipped = true;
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

    internal void Complete() => queue.Complete();

    internal void Recycle(RtpPacketLease lease)
    {
        lock (slotGate)
        {
            if (freeSlots.Count < 1024)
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

    private readonly record struct PayloadSlot(bool Known, int ClockRate, bool CountsForJitter);

    private sealed record Settings(bool CanReceive, string? Mid, byte[] MidBytes, PayloadSlot[] Payloads, RtpCodecParameters[] Codecs)
    {
        public static readonly Settings Empty = new(false, null, [], new PayloadSlot[128], []);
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

        public ReceiveQueue(int capacity) => ring = new RtpPacketLease?[capacity];

        public long Dropped => Interlocked.Read(ref dropped);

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
                return new RtpIncomingPacket(lease, lease.Version, view.ToHeader(), ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, default, lease.Arrival, skipped: true);
            }

            byte[] buffer = lease.Buffer!;
            return new RtpIncomingPacket(
                lease,
                lease.Version,
                view.ToHeader(),
                buffer.AsMemory(view.PayloadOffset, view.PayloadLength),
                view.ExtensionLength > 0 ? buffer.AsMemory(view.ExtensionOffset, view.ExtensionLength) : ReadOnlyMemory<byte>.Empty,
                lease.Extensions,
                lease.Arrival,
                skipped: false);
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
