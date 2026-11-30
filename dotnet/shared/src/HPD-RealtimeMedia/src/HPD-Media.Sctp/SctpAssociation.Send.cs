#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HPD.Media.Sctp;

public sealed partial class SctpAssociation
{
    private const int MaxPooledMessages = 256;

    private readonly InflightQueue inflight = new();
    private readonly Dictionary<ushort, OutboundStream> outboundStreams = [];
    private readonly List<OutboundStream> schedule = [];
    private readonly Stack<OutboundMessage> messagePool = new();
    private readonly List<(ushort StreamId, ushort Ssn)> forwardScratch = [];
    private int scheduleIndex;
    private OutboundMessage? current;
    private OutboundStream? currentStream;
    private uint nextTsn;
    private uint cumAckPoint;
    private uint advancedPeerAckPoint;
    private uint lastForwardTsnSent;
    private bool forwardTsnPending;
    private int forwardTsnSackCount;
    private long flightSize;
    private long peerRwnd;
    private long peerAdvertisedRwnd;
    private long cwnd;
    private long ssthresh;
    private long partialBytesAcked;
    private bool fastRecovery;
    private uint fastRecoveryExit;
    private bool fastRetransmitAllowance;
    private int markedCount;
    private int gapAckedCount;
    private int errorCount;
    private TimeSpan rto;
    private TimeSpan srtt;
    private TimeSpan rttvar;
    private bool rttMeasured;
    private bool rttPending;
    private uint rttTsn;
    private long rttSentAt;
    private long t3Deadline;

    /// <summary>Gets the retransmission timeouts so far.</summary>
    internal long TimeoutCount { get; private set; }

    /// <summary>Gets the chunks marked for fast retransmit so far.</summary>
    internal long FastRetransmitCount { get; private set; }

    /// <summary>Gets the next TSN this side assigns.</summary>
    internal uint NextTsn
    {
        get
        {
            lock (gate)
            {
                return nextTsn;
            }
        }
    }

    /// <summary>Gets the peer's cumulative TSN ack this side knows.</summary>
    internal uint CumulativeAckPoint
    {
        get
        {
            lock (gate)
            {
                return cumAckPoint;
            }
        }
    }

    /// <summary>Gets the bytes in flight (sent, not acknowledged, not abandoned).</summary>
    internal long FlightSize
    {
        get
        {
            lock (gate)
            {
                return flightSize;
            }
        }
    }

    private bool AllDataAcknowledged
    {
        get
        {
            if (current is not null || inflight.Count > 0)
            {
                return false;
            }

            foreach (OutboundStream stream in schedule)
            {
                if (stream.Queue.Count > 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private void InitializeSenderLocked(uint initialTsn)
    {
        nextTsn = initialTsn;
        cumAckPoint = initialTsn - 1;
        advancedPeerAckPoint = cumAckPoint;
        lastForwardTsnSent = cumAckPoint;
        nextRequestSeq = initialTsn;
        forwardTsnPending = false;
    }

    /// <summary>The congestion state of RFC 9260 section 7.2.1, and a fresh RTO estimate.</summary>
    private void ResetCongestionLocked()
    {
        cwnd = Math.Min(4L * packetSize, Math.Max(2L * packetSize, 4380));
        ssthresh = peerAdvertisedRwnd > 0 ? peerAdvertisedRwnd : options.ReceiveBufferSize;
        partialBytesAcked = 0;
        fastRecovery = false;
        rto = options.RtoInitial;
        rttMeasured = false;
        rttPending = false;
    }

    /// <summary>A peer restart (RFC 9260 section 5.2.4 action A): data in flight is dropped, queued data stays, SSNs start over.</summary>
    private void RestartSenderLocked(uint initialTsn)
    {
        for (int i = 0; i < inflight.Count; i++)
        {
            ref InflightChunk chunk = ref inflight[i];
            if (chunk.State != ChunkState.Acked && !chunk.Message.Abandoned)
            {
                chunk.Message.Abandoned = true;
                CountDropped(SctpDropReason.Abandoned, chunk.Message.Channel, sent: true);
            }
        }

        DropInflightLocked();
        if (current is { } partial)
        {
            partial.Channel?.AddBuffered(-partial.Remaining);
            partial.Offset = partial.Length;
            if (partial.Outstanding == 0)
            {
                ReturnMessage(partial);
            }

            current = null;
            currentStream = null;
        }

        foreach (OutboundStream stream in outboundStreams.Values)
        {
            stream.NextSsn = 0;
            stream.ResetPending = false;
        }

        inflightRequestSeq = null;
        inflightRequestChunk = null;
        StopTimer(reconfigTimer);
        StopTimer(t3Timer);
        t3Deadline = 0;
        InitializeSenderLocked(initialTsn);
    }

    private void DropInflightLocked()
    {
        while (inflight.Count > 0)
        {
            OutboundMessage message = inflight.Front.Message;
            inflight.RemoveFront();
            message.Outstanding--;
            if (message.Outstanding == 0 && message.Remaining == 0)
            {
                ReturnMessage(message);
            }
        }

        flightSize = 0;
        markedCount = 0;
        gapAckedCount = 0;
    }

    private void ReleaseSendState()
    {
        DropInflightLocked();
        if (current is not null)
        {
            ReturnMessage(current);
            current = null;
            currentStream = null;
        }

        foreach (OutboundStream stream in outboundStreams.Values)
        {
            while (stream.Queue.TryDequeue(out OutboundMessage? message))
            {
                ReturnMessage(message);
            }
        }

        outboundStreams.Clear();
        schedule.Clear();
        messagePool.Clear();
    }

    private OutboundMessage RentMessage() => messagePool.TryPop(out OutboundMessage? message) ? message : new OutboundMessage();

    private void ReturnMessage(OutboundMessage message)
    {
        message.Reset();
        if (messagePool.Count < MaxPooledMessages)
        {
            messagePool.Push(message);
        }
    }

    private OutboundStream GetOutboundStream(ushort streamId)
    {
        ref OutboundStream? stream = ref CollectionsMarshal.GetValueRefOrAddDefault(outboundStreams, streamId, out _);
        return stream ??= new OutboundStream(streamId);
    }

    // ---- sending messages ----

    internal async ValueTask SendAsync(DataChannel channel, ReadOnlyMemory<byte> message, DataChannelMessageKind kind, CancellationToken cancellationToken)
    {
        if (kind is not (DataChannelMessageKind.Text or DataChannelMessageKind.Binary))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The message kind must be Text or Binary.");
        }

        long limit = RemoteMaxMessageSize;
        if (limit > 0 && message.Length > limit)
        {
            throw new ArgumentException($"The message is {message.Length} bytes; the peer accepts at most {limit} (its a=max-message-size).", nameof(message));
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource wait;
            lock (gate)
            {
                if (state == SctpAssociationState.Closed)
                {
                    throw new SctpAssociationException("The SCTP association is closed: " + closeReason);
                }

                if (channel.CloseRequested || channel.State is DataChannelState.Closing or DataChannelState.Closed)
                {
                    throw new InvalidOperationException($"Data channel {channel.Id} is closing or closed.");
                }

                if (state is not (SctpAssociationState.New or SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed or SctpAssociationState.Established))
                {
                    throw new InvalidOperationException("The SCTP association is shutting down; it takes no new messages.");
                }

                if (channel.Options.IsLossy || channel.BufferedAmount <= channel.Options.BufferedAmountHighWater)
                {
                    EnqueueLocked(channel, message.Span, kind);
                    Flush();
                    return;
                }

                wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                (channel.SendWaiters ??= []).Add(wait);
            }

            try
            {
                await wait.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (gate)
                {
                    channel.SendWaiters?.Remove(wait);
                }

                throw;
            }
        }
    }

    private void EnqueueLocked(DataChannel channel, ReadOnlySpan<byte> payload, DataChannelMessageKind kind)
    {
        bool empty = payload.IsEmpty;
        int length = empty ? 1 : payload.Length;
        if (channel.Options.IsLossy)
        {
            // A lossy channel keeps the newest data: the oldest unsent messages make room.
            OutboundStream lossy = GetOutboundStream(channel.Id);
            while (channel.BufferedAmount + length > channel.Options.BufferedAmountHighWater && lossy.Queue.TryDequeue(out OutboundMessage? oldest))
            {
                channel.AddBuffered(-oldest.Remaining);
                CountDropped(SctpDropReason.SendBufferFull, channel, sent: true);
                ReturnMessage(oldest);
            }
        }

        OutboundMessage message = RentMessage();
        message.Buffer = ArrayPool<byte>.Shared.Rent(length);
        if (empty)
        {
            message.Buffer[0] = 0;
        }
        else
        {
            payload.CopyTo(message.Buffer);
        }

        message.Length = length;
        message.Ppid = kind == DataChannelMessageKind.Text
            ? (empty ? PpidStringEmpty : PpidString)
            : (empty ? PpidBinaryEmpty : PpidBinary);
        message.StreamId = channel.Id;
        message.Unordered = !channel.Options.Ordered;
        message.MaxRetransmits = channel.Options.MaxRetransmits;
        if (channel.Options.MaxPacketLifeTime is { } lifetime)
        {
            message.ExpiresAt = Math.Max(1, time.GetTimestamp() + Ticks.From(time, lifetime));
        }

        message.Channel = channel;
        OutboundStream stream = GetOutboundStream(channel.Id);
        stream.Queue.Enqueue(message);
        if (!stream.Scheduled)
        {
            stream.Scheduled = true;
            schedule.Add(stream);
        }

        channel.AddBuffered(length);
    }

    private void ReleaseSendWaiters(DataChannel channel)
    {
        if (channel.SendWaiters is { Count: > 0 } waiters && channel.BufferedAmount <= channel.Options.BufferedAmountHighWater)
        {
            foreach (TaskCompletionSource waiter in waiters)
            {
                waiter.TrySetResult();
            }

            waiters.Clear();
        }
    }

    private static void FailSendWaiters(DataChannel channel, string reason)
    {
        if (channel.SendWaiters is { Count: > 0 } waiters)
        {
            var exception = new SctpAssociationException("The data channel closed: " + reason);
            foreach (TaskCompletionSource waiter in waiters)
            {
                waiter.TrySetException(exception);
            }

            waiters.Clear();
        }
    }

    // ---- packet assembly ----

    /// <summary>Sends what is due: control chunks first (COOKIE ACK, SACK, ERROR, RE-CONFIG, FORWARD TSN, SHUTDOWN), then DATA.</summary>
    private void Flush()
    {
        if (sink is null || state is SctpAssociationState.New or SctpAssociationState.Closed or SctpAssociationState.CookieWait)
        {
            return;
        }

        CheckShutdownProgressLocked();
        long now = time.GetTimestamp();
        bool data = state is SctpAssociationState.Established or SctpAssociationState.ShutdownPending or SctpAssociationState.ShutdownReceived;
        bool sentData = false;
        for (int packets = 0; packets < 4096; packets++)
        {
            var writer = new SctpPacketWriter(packetBuffer.AsSpan(0, packetSize), options.LocalPort, remotePort, peerTag);
            WriteControlLocked(ref writer);
            if (data)
            {
                sentData |= WriteDataLocked(ref writer, now);
            }

            if (!writer.HasChunks)
            {
                break;
            }

            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
            if (state == SctpAssociationState.Closed)
            {
                return;
            }
        }

        if (sentData && t3Deadline == 0 && (flightSize > 0 || markedCount > 0))
        {
            ArmT3();
        }

        CheckShutdownProgressLocked();
        if (shutdownChunkPending || shutdownAckPending)
        {
            var writer = new SctpPacketWriter(packetBuffer.AsSpan(0, packetSize), options.LocalPort, remotePort, peerTag);
            WriteControlLocked(ref writer);
            if (writer.HasChunks)
            {
                SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
            }
        }
    }

    private void WriteControlLocked(ref SctpPacketWriter writer)
    {
        if (cookieAckPending && writer.TryWriteEmpty(SctpChunkType.CookieAck))
        {
            cookieAckPending = false;
        }

        if (sackPending)
        {
            _ = TryWriteSack(ref writer);
        }

        QueueResetRequestLocked();
        while (!control.IsEmpty && writer.TryWriteRaw(control.Peek()))
        {
            control.Pop();
        }

        if (forwardTsnPending && IsEstablishedLike(state) && TryWriteForwardTsn(ref writer))
        {
            forwardTsnPending = false;
        }

        if (shutdownChunkPending && writer.TryWriteShutdown(cumTsn))
        {
            shutdownChunkPending = false;
        }

        if (shutdownAckPending && writer.TryWriteEmpty(SctpChunkType.ShutdownAck))
        {
            shutdownAckPending = false;
        }
    }

    /// <summary>Adds DATA to the packet: retransmissions first, then new data as the congestion and receive windows allow.</summary>
    private bool WriteDataLocked(ref SctpPacketWriter writer, long now)
    {
        bool any = false;
        if (markedCount > 0)
        {
            for (int i = 0; i < inflight.Count && markedCount > 0; i++)
            {
                ref InflightChunk chunk = ref inflight[i];
                if (chunk.State != ChunkState.Marked)
                {
                    continue;
                }

                // RFC 9260 section 7.2.4: the first packet of a fast retransmit goes regardless of the window.
                if (!fastRetransmitAllowance && flightSize >= cwnd)
                {
                    return any;
                }

                if (ShouldAbandon(chunk, now))
                {
                    AbandonMessageLocked(chunk.Message);
                    continue;
                }

                if (!writer.TryWriteData(chunk.Tsn, chunk.StreamId, chunk.Ssn, chunk.Message.Ppid, chunk.Flags, chunk.Message.Buffer.AsSpan(chunk.Offset, chunk.Length)))
                {
                    fastRetransmitAllowance = false;
                    return any;
                }

                chunk.State = ChunkState.Outstanding;
                chunk.Transmissions++;
                chunk.SentAt = now;
                flightSize += chunk.Length;
                markedCount--;
                any = true;
                CountRetransmission(chunk.FastRetransmitted);
                if (rttPending && rttTsn == chunk.Tsn)
                {
                    rttPending = false;
                }
            }

            fastRetransmitAllowance = false;
            if (markedCount > 0)
            {
                return any;
            }
        }

        if (flightSize >= cwnd)
        {
            // Chunks whose lifetime ended no longer hold the window (RFC 3758 A2).
            AbandonExpiredLocked(now);
        }

        int maxPayload = packetSize - SctpCommonHeader.Length - DataChunkView.HeaderLength;
        while (flightSize < cwnd)
        {
            OutboundMessage? message = NextMessageLocked(now);
            if (message is null)
            {
                break;
            }

            int fragment = Math.Min(message.Remaining, maxPayload);
            if (flightSize > 0 && peerRwnd < fragment)
            {
                // RFC 9260 section 6.1 rule A: the peer has no room; with nothing in flight one chunk probes the window.
                break;
            }

            if (DataChunkView.HeaderLength + fragment > writer.Remaining)
            {
                int room = (writer.Remaining - DataChunkView.HeaderLength) & ~3;
                if (room >= 256 && room < fragment)
                {
                    fragment = room;
                }
                else
                {
                    break;
                }
            }

            OutboundStream stream = currentStream!;
            byte flags = (byte)((message.Offset == 0 ? DataChunkView.FlagBeginning : 0) |
                (message.Offset + fragment == message.Length ? DataChunkView.FlagEnd : 0) |
                (message.Unordered ? DataChunkView.FlagUnordered : 0));
            if (message.Offset == 0 && !message.Unordered)
            {
                message.Ssn = stream.NextSsn++;
            }

            uint tsn = nextTsn;
            if (!writer.TryWriteData(tsn, message.StreamId, message.Unordered ? (ushort)0 : message.Ssn, message.Ppid, flags, message.Buffer.AsSpan(message.Offset, fragment)))
            {
                break;
            }

            nextTsn++;
            inflight.Add(new InflightChunk
            {
                Tsn = tsn,
                Message = message,
                Offset = message.Offset,
                Length = fragment,
                StreamId = message.StreamId,
                Ssn = message.Unordered ? (ushort)0 : message.Ssn,
                Flags = flags,
                State = ChunkState.Outstanding,
                Transmissions = 1,
                SentAt = now
            });
            flightSize += fragment;
            peerRwnd = Math.Max(0, peerRwnd - fragment);
            message.Offset += fragment;
            message.Outstanding++;
            any = true;
            if (!rttPending)
            {
                rttPending = true;
                rttTsn = tsn;
                rttSentAt = now;
            }

            if (message.Channel is { } channel)
            {
                channel.AddBuffered(-fragment);
                ReleaseSendWaiters(channel);
            }

            if (message.Remaining == 0)
            {
                current = null;
                currentStream = null;
                CheckStreamResetReadyLocked(stream.Id);
            }
        }

        return any;
    }

    /// <summary>The message to send from: the one being fragmented, else the next stream's in round robin.</summary>
    private OutboundMessage? NextMessageLocked(long now)
    {
        if (current is not null)
        {
            if (!current.Abandoned && current.HasLifetime && now >= current.ExpiresAt && peerForwardTsn)
            {
                // Expired part way through: the rest is not sent, and what was sent is forwarded past.
                AbandonMessageLocked(current);
            }

            if (current is { Abandoned: false })
            {
                return current;
            }

            current = null;
            currentStream = null;
        }

        int visited = 0;
        while (visited < schedule.Count)
        {
            if (scheduleIndex >= schedule.Count)
            {
                scheduleIndex = 0;
            }

            OutboundStream stream = schedule[scheduleIndex];
            if (stream.Queue.Count == 0)
            {
                stream.Scheduled = false;
                schedule.RemoveAt(scheduleIndex);
                CheckStreamResetReadyLocked(stream.Id);
                continue;
            }

            if (stream.ResetPending)
            {
                // RFC 6525 A1: no SSN is assigned on a stream while its reset is outstanding.
                scheduleIndex++;
                visited++;
                continue;
            }

            OutboundMessage message = stream.Queue.Dequeue();
            if (message.HasLifetime && now >= message.ExpiresAt)
            {
                // Expired before its first transmission: dropped without a TSN, so nothing needs forwarding.
                message.Channel?.AddBuffered(-message.Remaining);
                CountDropped(SctpDropReason.Abandoned, message.Channel, sent: true);
                if (message.Channel is { } expired)
                {
                    ReleaseSendWaiters(expired);
                }

                ReturnMessage(message);
                continue;
            }

            scheduleIndex++;
            current = message;
            currentStream = stream;
            return message;
        }

        return null;
    }

    // ---- partial reliability ----

    private bool ShouldAbandon(in InflightChunk chunk, long now)
    {
        if (!peerForwardTsn)
        {
            // Without FORWARD TSN at the peer, every message is reliable (RFC 3758 section 3.3.2).
            return false;
        }

        OutboundMessage message = chunk.Message;
        return (message.MaxRetransmits is { } limit && chunk.Transmissions > limit) ||
            (message.HasLifetime && now >= message.ExpiresAt);
    }

    /// <summary>Abandons a message (RFC 3758 A2, A3): every chunk of it counts as acknowledged, its unsent rest is dropped.</summary>
    private void AbandonMessageLocked(OutboundMessage message)
    {
        if (message.Abandoned)
        {
            return;
        }

        message.Abandoned = true;
        for (int i = 0; i < inflight.Count; i++)
        {
            ref InflightChunk chunk = ref inflight[i];
            if (!ReferenceEquals(chunk.Message, message))
            {
                continue;
            }

            switch (chunk.State)
            {
                case ChunkState.Outstanding:
                    flightSize -= chunk.Length;
                    chunk.State = ChunkState.Abandoned;
                    break;
                case ChunkState.Marked:
                    markedCount--;
                    chunk.State = ChunkState.Abandoned;
                    break;
            }

            if (rttPending && rttTsn == chunk.Tsn)
            {
                rttPending = false;
            }
        }

        if (message.Remaining > 0)
        {
            message.Channel?.AddBuffered(-message.Remaining);
            message.Offset = message.Length;
            if (ReferenceEquals(current, message))
            {
                ushort stream = message.StreamId;
                current = null;
                currentStream = null;
                CheckStreamResetReadyLocked(stream);
            }
        }

        CountDropped(SctpDropReason.Abandoned, message.Channel, sent: true);
        if (message.Channel is { } channel)
        {
            ReleaseSendWaiters(channel);
        }
    }

    /// <summary>RFC 3758 C1-C2: moves the advanced peer ack point over abandoned chunks; a FORWARD TSN goes out when it passes the cumulative ack.</summary>
    private void AdvanceAckPointLocked()
    {
        if (Serial.Lt(advancedPeerAckPoint, cumAckPoint))
        {
            advancedPeerAckPoint = cumAckPoint;
        }

        int index = (int)(advancedPeerAckPoint - cumAckPoint);
        while (index < inflight.Count && inflight[index].State == ChunkState.Abandoned)
        {
            advancedPeerAckPoint = inflight[index].Tsn;
            index++;
        }

        if (Serial.Gt(advancedPeerAckPoint, cumAckPoint) && Serial.Gt(advancedPeerAckPoint, lastForwardTsnSent))
        {
            forwardTsnPending = true;
        }
    }

    /// <summary>Writes FORWARD TSN (RFC 3758 C3-C5): the new cumulative TSN and the highest abandoned SSN of each ordered stream.</summary>
    private bool TryWriteForwardTsn(ref SctpPacketWriter writer)
    {
        if (!Serial.Gt(advancedPeerAckPoint, cumAckPoint))
        {
            return true;
        }

        forwardScratch.Clear();
        int capacity = (writer.Remaining - 8) / 4;
        if (capacity < 0)
        {
            return false;
        }

        uint newCumulative = cumAckPoint;
        int count = (int)(advancedPeerAckPoint - cumAckPoint);
        for (int i = 0; i < count && i < inflight.Count; i++)
        {
            ref InflightChunk chunk = ref inflight[i];
            if ((chunk.Flags & DataChunkView.FlagUnordered) == 0)
            {
                int existing = -1;
                for (int j = 0; j < forwardScratch.Count; j++)
                {
                    if (forwardScratch[j].StreamId == chunk.StreamId)
                    {
                        existing = j;
                        break;
                    }
                }

                if (existing < 0)
                {
                    if (forwardScratch.Count >= capacity)
                    {
                        // C4: lower the point to what fits in one packet.
                        break;
                    }

                    forwardScratch.Add((chunk.StreamId, chunk.Ssn));
                }
                else if (Serial.Gt(chunk.Ssn, forwardScratch[existing].Ssn))
                {
                    forwardScratch[existing] = (chunk.StreamId, chunk.Ssn);
                }
            }

            newCumulative = chunk.Tsn;
        }

        if (!writer.TryBeginChunk(SctpChunkType.ForwardTsn, 0, 4 + (forwardScratch.Count * 4), out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(value, newCumulative);
        for (int i = 0; i < forwardScratch.Count; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(value[(4 + (i * 4))..], forwardScratch[i].StreamId);
            BinaryPrimitives.WriteUInt16BigEndian(value[(6 + (i * 4))..], forwardScratch[i].Ssn);
        }

        lastForwardTsnSent = newCumulative;
        if (t3Deadline == 0)
        {
            ArmT3();
        }

        return true;
    }

    // ---- acknowledgements ----

    /// <summary>The cumulative ack of a SHUTDOWN, processed as a SACK without gap reports and with the window unchanged.</summary>
    private void ProcessCumulativeAckLocked(uint cumulativeTsnAck)
    {
        Span<byte> value = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(value, cumulativeTsnAck);
        BinaryPrimitives.WriteUInt32BigEndian(value[4..], (uint)Math.Clamp(peerAdvertisedRwnd, 0, uint.MaxValue));
        BinaryPrimitives.WriteUInt32BigEndian(value[8..], 0);
        if (SackChunkView.TryParse(value, out SackChunkView sack))
        {
            OnSack(sack);
        }
    }

    /// <summary>SACK processing (RFC 9260 sections 6.2.1, 7.2.1-7.2.4, RFC 3758 A4).</summary>
    private void OnSack(in SackChunkView sack)
    {
        uint ack = sack.CumulativeTsnAck;
        if (Serial.Lt(ack, cumAckPoint))
        {
            // Out of order: an older SACK.
            return;
        }

        if (Serial.Ge(ack, nextTsn))
        {
            Span<byte> info = stackalloc byte[0];
            AbortWithCauseLocked(SctpErrorCause.ProtocolViolation, info, "the peer acknowledged a TSN this side never sent");
            return;
        }

        long now = time.GetTimestamp();
        long flightBefore = flightSize;
        bool cumulativeAdvanced = Serial.Gt(ack, cumAckPoint);
        long newlyAcked = 0;
        uint highestNewlyAcked = cumAckPoint;
        bool anyNewlyAcked = false;

        while (inflight.Count > 0 && Serial.Le(inflight.Front.Tsn, ack))
        {
            ref InflightChunk chunk = ref inflight.Front;
            if (AckChunk(ref chunk, now, ref newlyAcked))
            {
                anyNewlyAcked = true;
                highestNewlyAcked = chunk.Tsn;
            }

            if (chunk.State == ChunkState.Acked)
            {
                gapAckedCount--;
            }

            OutboundMessage message = chunk.Message;
            inflight.RemoveFront();
            message.Outstanding--;
            if (message.Outstanding == 0 && message.Remaining == 0)
            {
                ReturnMessage(message);
            }
        }

        cumAckPoint = ack;
        int blocks = sack.GapBlockCount;
        uint highestGapAcked = ack;
        if (blocks > 0 || gapAckedCount > 0)
        {
            uint lastGapEnd = blocks > 0 ? ack + sack.GapBlock(blocks - 1).End : ack;
            int block = 0;
            for (int i = 0; i < inflight.Count; i++)
            {
                ref InflightChunk chunk = ref inflight[i];
                uint tsn = chunk.Tsn;
                if (Serial.Gt(tsn, lastGapEnd) && gapAckedCount == 0)
                {
                    break;
                }

                while (block < blocks && Serial.Gt(tsn, ack + sack.GapBlock(block).End))
                {
                    block++;
                }

                bool inGap = block < blocks && Serial.Ge(tsn, ack + sack.GapBlock(block).Start);
                if (inGap)
                {
                    highestGapAcked = tsn;
                    if (chunk.State is ChunkState.Outstanding or ChunkState.Marked)
                    {
                        if (AckChunk(ref chunk, now, ref newlyAcked))
                        {
                            anyNewlyAcked = true;
                            if (Serial.Gt(tsn, highestNewlyAcked))
                            {
                                highestNewlyAcked = tsn;
                            }
                        }

                        chunk.State = ChunkState.Acked;
                        gapAckedCount++;
                    }
                }
                else if (chunk.State == ChunkState.Acked)
                {
                    // Reneged: the peer dropped a chunk it reported before; it is outstanding again.
                    chunk.State = ChunkState.Outstanding;
                    chunk.SentAt = now;
                    flightSize += chunk.Length;
                    gapAckedCount--;
                }
            }
        }

        // RFC 9260 section 7.2.4: miss indications (HTNA), and fast retransmit on the third.
        bool newlyMarked = false;
        uint missLimit = fastRecovery && cumulativeAdvanced ? highestGapAcked : highestNewlyAcked;
        if (anyNewlyAcked || (fastRecovery && cumulativeAdvanced))
        {
            for (int i = 0; i < inflight.Count; i++)
            {
                ref InflightChunk chunk = ref inflight[i];
                if (!Serial.Lt(chunk.Tsn, missLimit))
                {
                    break;
                }

                if (chunk.State != ChunkState.Outstanding || chunk.FastRetransmitted)
                {
                    continue;
                }

                if (++chunk.Misses >= 3)
                {
                    chunk.State = ChunkState.Marked;
                    chunk.FastRetransmitted = true;
                    chunk.Misses = 0;
                    flightSize -= chunk.Length;
                    markedCount++;
                    newlyMarked = true;
                    FastRetransmitCount++;
                    if (rttPending && rttTsn == chunk.Tsn)
                    {
                        rttPending = false;
                    }
                }
            }
        }

        bool wasInFastRecovery = fastRecovery;
        if (newlyMarked)
        {
            if (!fastRecovery)
            {
                fastRecovery = true;
                fastRecoveryExit = nextTsn - 1;
                ssthresh = Math.Max(cwnd / 2, 4L * packetSize);
                cwnd = ssthresh;
                partialBytesAcked = 0;
            }

            fastRetransmitAllowance = true;
        }

        if (cumulativeAdvanced && !wasInFastRecovery)
        {
            if (cwnd <= ssthresh)
            {
                // Slow start (RFC 9260 section 7.2.1): only when the window was in full use.
                if (flightBefore >= cwnd)
                {
                    cwnd += Math.Min(newlyAcked, packetSize);
                }
            }
            else
            {
                // Congestion avoidance (RFC 9260 section 7.2.2).
                partialBytesAcked += newlyAcked;
                if (partialBytesAcked >= cwnd && flightBefore >= cwnd)
                {
                    partialBytesAcked -= cwnd;
                    cwnd += packetSize;
                }
            }
        }

        if (fastRecovery && Serial.Ge(ack, fastRecoveryExit))
        {
            fastRecovery = false;
        }

        if (flightSize == 0)
        {
            partialBytesAcked = 0;
        }

        peerAdvertisedRwnd = sack.AdvertisedReceiverWindow;
        peerRwnd = Math.Max(0, peerAdvertisedRwnd - flightSize);
        if (anyNewlyAcked || peerAdvertisedRwnd == 0)
        {
            // RFC 9260 section 6.1: while SACKs keep coming, unacknowledged zero window probes do not count as errors.
            errorCount = 0;
        }

        AbandonExpiredLocked(now);

        // RFC 9260 section 6.3.2: restart T3 when the earliest outstanding TSN is acknowledged; stop it with nothing outstanding.
        if (flightSize > 0 || markedCount > 0)
        {
            if (cumulativeAdvanced || t3Deadline == 0)
            {
                ArmT3();
            }
        }
        else if (!Serial.Gt(advancedPeerAckPoint, cumAckPoint))
        {
            StopT3();
        }

        AdvanceAckPointLocked();
        if (Serial.Gt(advancedPeerAckPoint, cumAckPoint))
        {
            // The peer is still behind the forwarded point: the FORWARD TSN may have been lost. It is sent again every
            // other SACK (RFC 3758 F2 implementation note), and a T3 timer keeps running (C5).
            if (++forwardTsnSackCount % 2 == 0)
            {
                forwardTsnPending = true;
            }

            if (t3Deadline == 0)
            {
                ArmT3();
            }
        }
        else
        {
            forwardTsnSackCount = 0;
        }
    }

    /// <summary>
    /// Abandons timed messages whose lifetime ended while a chunk of theirs is unacknowledged: past its lifetime a message
    /// is not transmitted again, and data behind it is not held until a retransmission timeout notices.
    /// </summary>
    private void AbandonExpiredLocked(long now)
    {
        if (!peerForwardTsn)
        {
            return;
        }

        for (int i = 0; i < inflight.Count; i++)
        {
            ref InflightChunk chunk = ref inflight[i];
            if (chunk.State is ChunkState.Outstanding or ChunkState.Marked && chunk.Message.HasLifetime && now >= chunk.Message.ExpiresAt)
            {
                AbandonMessageLocked(chunk.Message);
            }
        }
    }

    /// <summary>Counts a chunk acknowledged for the first time; measures RTT on a chunk sent once (Karn).</summary>
    private bool AckChunk(ref InflightChunk chunk, long now, ref long newlyAcked)
    {
        switch (chunk.State)
        {
            case ChunkState.Outstanding:
                flightSize -= chunk.Length;
                break;
            case ChunkState.Marked:
                markedCount--;
                break;
            default:
                return false;
        }

        newlyAcked += chunk.Length;
        if (rttPending && rttTsn == chunk.Tsn)
        {
            rttPending = false;
            if (chunk.Transmissions == 1)
            {
                UpdateRto(Ticks.ToSpan(time, now - rttSentAt));
            }
        }

        return true;
    }

    /// <summary>The RFC 6298 estimator (RFC 9260 section 6.3.1): alpha 1/8, beta 1/4, clamped to RTO.Min and RTO.Max.</summary>
    private void UpdateRto(TimeSpan sample)
    {
        if (sample < TimeSpan.Zero)
        {
            return;
        }

        if (!rttMeasured)
        {
            srtt = sample;
            rttvar = sample / 2;
            rttMeasured = true;
        }
        else
        {
            TimeSpan delta = srtt - sample;
            rttvar = (rttvar * 0.75) + (delta.Duration() * 0.25);
            srtt = (srtt * 0.875) + (sample * 0.125);
        }

        TimeSpan next = srtt + TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, (rttvar * 4).Ticks));
        rto = next < options.RtoMin ? options.RtoMin : next > options.RtoMax ? options.RtoMax : next;
    }

    private void ArmT3()
    {
        t3Deadline = time.GetTimestamp() + Ticks.From(time, rto);
        ArmTimer(t3Timer, rto);
    }

    private void StopT3()
    {
        t3Deadline = 0;
        StopTimer(t3Timer);
    }

    /// <summary>T3-rtx expiry (RFC 9260 section 6.3.3, 7.2.3; RFC 3758 A5).</summary>
    private void OnT3Timer()
    {
        lock (gate)
        {
            if (!IsDue(ref t3Deadline, t3Timer) || !IsEstablishedLike(state))
            {
                return;
            }

            bool outstanding = flightSize > 0 || markedCount > 0;
            if (!outstanding && !Serial.Gt(advancedPeerAckPoint, cumAckPoint))
            {
                return;
            }

            if (++errorCount > options.MaxRetransmissions)
            {
                AbortLocked($"the peer acknowledged nothing through {options.MaxRetransmissions} retransmission timeouts", sendAbort: true);
                return;
            }

            timeoutsSinceLog++;
            TimeoutCount++;
            ssthresh = Math.Max(cwnd / 2, 4L * packetSize);
            cwnd = packetSize;
            partialBytesAcked = 0;
            fastRecovery = false;
            rto = TimeSpan.FromTicks(Math.Min(rto.Ticks * 2, options.RtoMax.Ticks));
            rttPending = false;
            long now = time.GetTimestamp();
            for (int i = 0; i < inflight.Count; i++)
            {
                ref InflightChunk chunk = ref inflight[i];
                if (chunk.State == ChunkState.Outstanding)
                {
                    chunk.State = ChunkState.Marked;
                    chunk.Misses = 0;
                    flightSize -= chunk.Length;
                    markedCount++;
                }
            }

            for (int i = 0; i < inflight.Count; i++)
            {
                ref InflightChunk chunk = ref inflight[i];
                if (chunk.State == ChunkState.Marked && ShouldAbandon(chunk, now))
                {
                    AbandonMessageLocked(chunk.Message);
                }
            }

            AdvanceAckPointLocked();
            if (Serial.Gt(advancedPeerAckPoint, cumAckPoint))
            {
                forwardTsnPending = true;
            }

            ArmT3();
            Flush();
            FlushTelemetry(now, force: false);
        }
    }
}
