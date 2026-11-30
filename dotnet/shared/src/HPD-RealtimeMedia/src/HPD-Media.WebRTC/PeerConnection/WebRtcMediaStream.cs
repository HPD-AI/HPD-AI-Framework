#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

/// <summary>
/// The plaintext RTP/RTCP path of one <see cref="WebRtcTransceiver"/>: what an RTP session reads and writes while the
/// <see cref="WebRtcPeerConnection"/> applies SRTP per SSRC, routes the bundle's packets, and adds header extensions.
/// </summary>
/// <remarks>
/// <para>
/// Received datagrams are this transceiver's RTP (routed by MID, SSRC, or payload type) and the RTCP packets about it,
/// split from the peer's compounds, already authenticated; they are buffered up to
/// <see cref="WebRtcPeerConnectionOptions.StreamReceiveCapacity"/> packets, oldest dropped first.
/// </para>
/// <para>
/// Sent RTP gets the negotiated <c>ssrc-audio-level</c> (from <see cref="SendRtpAsync"/>) and <c>sdes:mid</c> extensions in
/// the one-byte form, is protected with its SSRC's SRTP context, and, when NACK is negotiated, kept for retransmission:
/// a generic NACK resends each listed packet at most once per 100 ms. Sent RTCP is protected as SRTCP. Packets sent
/// before DTLS keys exist are dropped and counted.
/// </para>
/// <para>One reader and one writer at a time, as an RTP session uses it. Disposing the connection or stopping the transceiver completes the stream.</para>
/// </remarks>
public sealed class WebRtcMediaStream : IRtpStreamPath, IWebRtcStreamTarget
{
    private const int MaxPacketBytes = 1500;
    private static readonly IPEndPoint Unbound = new(IPAddress.Any, 0);

    private readonly WebRtcPeerConnection connection;
    private readonly ReceiveQueue queue;
    private readonly WebRtcAsyncEventQueue<PathStateChange> stateChanges = new();
    private readonly object sendGate = new();
    private readonly Dictionary<uint, IPacketProtector> rtpProtectors = [];
    private readonly Dictionary<uint, IPacketProtector> rtcpProtectors = [];
    private readonly RepairRequests repairs;
    private Settings settings = Settings.Empty;
    private RtpRetransmissionBuffer? retransmissions;
    private Channel<Resend>? resends;
    private Task resendLoop = Task.CompletedTask;
    private long sentRtp;
    private long sentRtcp;
    private long receivedRtp;
    private long receivedRtcp;
    private long sendDropped;
    private long nacks;
    private long retransmitted;
    private int completed;

    internal WebRtcMediaStream(WebRtcPeerConnection connection, string mid, uint localSsrc, int receiveCapacity)
    {
        this.connection = connection;
        Mid = mid;
        LocalSsrc = localSsrc;
        queue = new ReceiveQueue(receiveCapacity);
        repairs = new RepairRequests(this);
    }

    /// <summary>Gets the media identifier of the transceiver.</summary>
    public string Mid { get; }

    /// <summary>Gets a value indicating whether the stream ended: its transceiver stopped or the connection closed.</summary>
    public bool IsCompleted => Volatile.Read(ref completed) != 0;

    /// <summary>Gets the SSRC the transceiver sends and reports with.</summary>
    public uint LocalSsrc { get; }

    /// <summary>Gets the connection's CNAME (<see cref="WebRtcPeerConnection.CanonicalName"/>), which the description's <c>a=ssrc</c> lines carry.</summary>
    public string CanonicalName => connection.CanonicalName;

    /// <inheritdoc />
    public IPEndPoint LocalEndPoint => connection.CurrentPath?.LocalEndPoint ?? Unbound;

    /// <inheritdoc />
    public IPEndPoint RemoteEndPoint => connection.CurrentPath?.RemoteEndPoint ?? Unbound;

    /// <inheritdoc />
    public PathState State => IsCompleted ? PathState.Closed : connection.PathState;

    /// <summary>Gets the RTP packets delivered to this stream.</summary>
    public long ReceivedRtpPackets => Interlocked.Read(ref receivedRtp);

    /// <summary>Gets the RTCP compounds delivered to this stream.</summary>
    public long ReceivedRtcpPackets => Interlocked.Read(ref receivedRtcp);

    /// <summary>Gets the RTP packets sent (retransmissions excluded).</summary>
    public long SentRtpPackets => Interlocked.Read(ref sentRtp);

    /// <summary>Gets the RTCP packets sent.</summary>
    public long SentRtcpPackets => Interlocked.Read(ref sentRtcp);

    /// <summary>Gets the received packets dropped because the reader fell behind.</summary>
    public long ReceiveDroppedPackets => queue.Dropped;

    /// <summary>Gets the packets not sent: before DTLS keys existed, after the stream ended, or that failed protection.</summary>
    public long SendDroppedPackets => Interlocked.Read(ref sendDropped);

    /// <summary>Gets the generic NACKs received about the sent audio.</summary>
    public long NacksReceived => Interlocked.Read(ref nacks);

    /// <summary>Gets the packets resent for NACKs.</summary>
    public long RetransmittedPackets => Interlocked.Read(ref retransmitted);

    /// <inheritdoc />
    bool IWebRtcStreamTarget.IsReceiving => Volatile.Read(ref settings).Receiving && !IsCompleted;

    /// <inheritdoc />
    bool IWebRtcStreamTarget.IsSending => Volatile.Read(ref settings).Sending;

    /// <inheritdoc />
    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        stateChanges.ReadAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        queue.ReceiveAsync(destination, this, cancellationToken);

    /// <summary>Sends one plaintext RTP or RTCP packet (RTCP by its payload type, RFC 5761).</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ReadOnlySpan<byte> span = payload.Span;
        return span.Length >= 2 && (span[1] & 0x7F) is >= 64 and <= 95
            ? SendRtcpAsync(payload, cancellationToken)
            : SendRtpAsync(payload, RtpAudioLevel.None, cancellationToken);
    }

    /// <inheritdoc />
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask SendRtpAsync(ReadOnlyMemory<byte> packet, RtpAudioLevel audioLevel, CancellationToken cancellationToken = default)
    {
        if (packet.Length < 12 || packet.Length > MaxPacketBytes)
        {
            Interlocked.Increment(ref sendDropped);
            return;
        }

        IDatagramPath? path = connection.CurrentPath;
        if (path is null || IsCompleted)
        {
            Interlocked.Increment(ref sendDropped);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPacketBytes + RtpHeaderExtensionCodec.MaximumAddedBytes + 64);
        try
        {
            int length;
            lock (sendGate)
            {
                Settings current = settings;
                uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Span.Slice(8, 4));
                if (!TryGetProtector(rtpProtectors, Transport.PacketProtectionPurpose.Rtp, ssrc, out IPacketProtector? protector) ||
                    !RtpHeaderExtensionCodec.TryWrite(packet.Span, current.AudioLevelId, audioLevel, current.MidId, current.MidBytes, buffer, out int plain) ||
                    protector.Protect(buffer, plain, out length) != PacketProtectionStatus.Success)
                {
                    Interlocked.Increment(ref sendDropped);
                    return;
                }

                if (current.Nack && ssrc == LocalSsrc)
                {
                    retransmissions ??= new RtpRetransmissionBuffer(connection.Time.TimestampFrequency);
                    retransmissions.Store(BinaryPrimitives.ReadUInt16BigEndian(packet.Span.Slice(2, 2)), buffer.AsSpan(0, length));
                }
            }

            await SendOnPathAsync(path, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref sentRtp);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Ends the stream: reads complete, sends are dropped. The connection does this when the transceiver stops or it closes.</summary>
    public ValueTask DisposeAsync()
    {
        Complete();
        return ValueTask.CompletedTask;
    }

    bool IWebRtcStreamTarget.ReceivesPayloadType(byte payloadType) => Volatile.Read(ref settings).ReceivePayloadTypes.Contains(payloadType);

    void IWebRtcStreamTarget.DeliverRtp(ReadOnlySpan<byte> packet)
    {
        if (queue.TryEnqueue(packet))
        {
            Interlocked.Increment(ref receivedRtp);
        }
    }

    void IWebRtcStreamTarget.DeliverRtcp(ReadOnlySpan<byte> compound)
    {
        if (queue.TryEnqueue(compound))
        {
            Interlocked.Increment(ref receivedRtcp);
        }
    }

    void IWebRtcStreamTarget.OnNack(in RtcpNackPacket nack)
    {
        Interlocked.Increment(ref nacks);
        if (!Volatile.Read(ref settings).Nack || IsCompleted)
        {
            return;
        }

        lock (sendGate)
        {
            if (retransmissions is null)
            {
                return;
            }

            repairs.Now = connection.Time.GetTimestamp();
            _ = RtpRepairRequestReader.TryWriteRequests(nack, repairs);
        }
    }

    /// <summary>Applies a negotiation: header extension identifiers, receive payload types, directions, NACK.</summary>
    internal void Apply(WebRtcTransceiverNegotiation? negotiation, string mid)
    {
        Settings next = negotiation is null
            ? Settings.Empty
            : new Settings(
                negotiation.CanReceive,
                negotiation.CanSend,
                negotiation.AudioLevelExtensionId is >= 1 and <= 14 ? negotiation.AudioLevelExtensionId : 0,
                negotiation.MidExtensionId is >= 1 and <= 14 ? negotiation.MidExtensionId : 0,
                Encoding.ASCII.GetBytes(mid),
                negotiation.Nack,
                [.. negotiation.LocalSection.PayloadTypes.Span]);
        lock (sendGate)
        {
            settings = next;
        }
    }

    /// <summary>Reports a state change of the connection's path to the stream's reader.</summary>
    internal void ReportState(PathState state, string reason)
    {
        if (!IsCompleted)
        {
            stateChanges.Enqueue(new PathStateChange { State = state, At = connection.Time.GetUtcNow(), Reason = reason });
        }
    }

    internal void Complete()
    {
        if (Interlocked.Exchange(ref completed, 1) != 0)
        {
            return;
        }

        queue.Complete();
        stateChanges.Enqueue(new PathStateChange { State = PathState.Closed, At = connection.Time.GetUtcNow(), Reason = "The stream ended." });
        stateChanges.Complete();
        resends?.Writer.TryComplete();
        lock (sendGate)
        {
            retransmissions?.Dispose();
            retransmissions = null;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendRtcpAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        IDatagramPath? path = connection.CurrentPath;
        if (packet.Length < 8 || packet.Length > MaxPacketBytes || path is null || IsCompleted)
        {
            Interlocked.Increment(ref sendDropped);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPacketBytes + 64);
        try
        {
            int length;
            lock (sendGate)
            {
                uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Span.Slice(4, 4));
                packet.Span.CopyTo(buffer);
                if (!TryGetProtector(rtcpProtectors, Transport.PacketProtectionPurpose.Rtcp, ssrc, out IPacketProtector? protector) ||
                    protector.Protect(buffer, packet.Length, out length) != PacketProtectionStatus.Success)
                {
                    Interlocked.Increment(ref sendDropped);
                    return;
                }
            }

            await SendOnPathAsync(path, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref sentRtcp);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Sends on the path that was current when the packet was built. When an ICE restart replaced and disposed that path
    /// meanwhile, the packet goes on the new one: a restart never stops the stream. A path that refuses to send while it
    /// is still current (consent expired) throws, as any datagram path does.
    /// </summary>
    private async ValueTask SendOnPathAsync(IDatagramPath path, ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        try
        {
            await path.SendAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException && (IsCompleted || !ReferenceEquals(path, connection.CurrentPath)))
        {
            if (!IsCompleted && connection.CurrentPath is { } current && !ReferenceEquals(current, path))
            {
                await current.SendAsync(packet, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool TryGetProtector(Dictionary<uint, IPacketProtector> protectors, Transport.PacketProtectionPurpose purpose, uint ssrc, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPacketProtector? protector)
    {
        if (protectors.TryGetValue(ssrc, out protector))
        {
            return true;
        }

        if (connection.Protectors is not { } factory || protectors.Count >= 8)
        {
            protector = null;
            return false;
        }

        protector = factory.Create(purpose, PacketDirection.Outbound, ssrc);
        protectors[ssrc] = protector;
        return true;
    }

    /// <summary>Queues one requested packet for resending, if it is kept and not resent within the last 100 ms. Under the send lock.</summary>
    private void QueueResend(ushort sequenceNumber, long now)
    {
        if (retransmissions is null)
        {
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPacketBytes + RtpHeaderExtensionCodec.MaximumAddedBytes + 64);
        if (!retransmissions.TryTakeForResend(sequenceNumber, now, buffer, out int length))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return;
        }

        if (resends is null)
        {
            resends = Channel.CreateBounded<Resend>(
                new BoundedChannelOptions(RtpRetransmissionBuffer.Capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true },
                static dropped => ArrayPool<byte>.Shared.Return(dropped.Buffer));
            resendLoop = ResendLoopAsync(resends.Reader);
        }

        if (!resends.Writer.TryWrite(new Resend(buffer, length)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task ResendLoopAsync(ChannelReader<Resend> reader)
    {
        // No token: completing the channel ends the wait, which keeps it allocation-free.
        while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            while (reader.TryRead(out Resend resend))
            {
                try
                {
                    if (connection.CurrentPath is { } path)
                    {
                        await path.SendAsync(resend.Buffer.AsMemory(0, resend.Length)).ConfigureAwait(false);
                        Interlocked.Increment(ref retransmitted);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.Net.Sockets.SocketException or ArgumentException)
                {
                    // Best effort: a retransmission that cannot go out is just lost again.
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(resend.Buffer);
                }
            }
        }
    }

    private readonly record struct Resend(byte[] Buffer, int Length);

    /// <summary>What a negotiation tells the stream.</summary>
    private sealed record Settings(bool Receiving, bool Sending, int AudioLevelId, int MidId, byte[] MidBytes, bool Nack, HashSet<byte> ReceivePayloadTypes)
    {
        public static readonly Settings Empty = new(false, false, 0, 0, [], false, []);
    }

    /// <summary>Turns the entries of a NACK into resends.</summary>
    private sealed class RepairRequests(WebRtcMediaStream stream) : IRtpRepairRequestSink
    {
        public long Now { get; set; }

        public bool TryWrite(in RtpRepairRequest request)
        {
            stream.QueueResend(request.SequenceNumber, Now);
            return true;
        }
    }

    /// <summary>
    /// A bounded queue of received packets for one reader, with a reusable waiter, so a steady stream allocates nothing:
    /// buffers come from the shared pool and go back once read.
    /// </summary>
    private sealed class ReceiveQueue : IValueTaskSource<bool>
    {
        private readonly object gate = new();
        private readonly (byte[] Buffer, int Length)[] ring;
        private ManualResetValueTaskSourceCore<bool> waiter = new() { RunContinuationsAsynchronously = true };
        private int head;
        private int count;
        private bool waiting;
        private bool completed;
        private long dropped;

        public ReceiveQueue(int capacity)
        {
            ring = new (byte[], int)[capacity];
        }

        public long Dropped => Interlocked.Read(ref dropped);

        public bool TryEnqueue(ReadOnlySpan<byte> packet)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(packet.Length);
            packet.CopyTo(buffer);
            bool wake = false;
            lock (gate)
            {
                if (completed)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return false;
                }

                if (count == ring.Length)
                {
                    ArrayPool<byte>.Shared.Return(ring[head].Buffer);
                    ring[head] = default;
                    head = (head + 1) % ring.Length;
                    count--;
                    Interlocked.Increment(ref dropped);
                }

                ring[(head + count) % ring.Length] = (buffer, packet.Length);
                count++;
                if (waiting)
                {
                    waiting = false;
                    wake = true;
                }
            }

            if (wake)
            {
                waiter.SetResult(true);
            }

            return true;
        }

        public void Complete()
        {
            bool wake = false;
            lock (gate)
            {
                if (completed)
                {
                    return;
                }

                completed = true;
                while (count > 0)
                {
                    ArrayPool<byte>.Shared.Return(ring[head].Buffer);
                    ring[head] = default;
                    head = (head + 1) % ring.Length;
                    count--;
                }

                if (waiting)
                {
                    waiting = false;
                    wake = true;
                }
            }

            if (wake)
            {
                waiter.SetResult(false);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, WebRtcMediaStream owner, CancellationToken cancellationToken)
        {
            while (true)
            {
                short version;
                lock (gate)
                {
                    if (count > 0)
                    {
                        (byte[] buffer, int length) = ring[head];
                        ring[head] = default;
                        head = (head + 1) % ring.Length;
                        count--;
                        int copied = Math.Min(length, destination.Length);
                        buffer.AsSpan(0, copied).CopyTo(destination.Span);
                        ArrayPool<byte>.Shared.Return(buffer);
                        return new DatagramReceiveResult
                        {
                            HasDatagram = true,
                            BytesWritten = copied,
                            LocalEndPoint = owner.LocalEndPoint,
                            RemoteEndPoint = owner.RemoteEndPoint,
                            ReceivedAt = owner.connection.Time.GetUtcNow(),
                            Hint = DatagramProtocolHint.SrtpOrSrtcp
                        };
                    }

                    if (completed)
                    {
                        return new DatagramReceiveResult { HasDatagram = false };
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    waiter.Reset();
                    waiting = true;
                    version = waiter.Version;
                }

                using (cancellationToken.CanBeCanceled
                    ? cancellationToken.UnsafeRegister(static state => ((ReceiveQueue)state!).CancelWait(), this)
                    : default)
                {
                    try
                    {
                        _ = await new ValueTask<bool>(this, version).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
            }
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
