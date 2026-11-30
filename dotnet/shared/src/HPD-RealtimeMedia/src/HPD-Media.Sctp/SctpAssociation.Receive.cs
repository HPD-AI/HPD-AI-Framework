#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HPD.Media.Sctp;

public sealed partial class SctpAssociation
{
    private const uint PpidString = 51;
    private const uint PpidBinary = 53;
    private const uint PpidStringEmpty = 56;
    private const uint PpidBinaryEmpty = 57;
    private const int MaxDuplicatesReported = 16;

    private readonly TsnSet received = new();
    private readonly Dictionary<uint, StoredFragment> fragments = [];
    private readonly Dictionary<ushort, InboundStream> inboundStreams = [];
    private readonly uint[] duplicates = new uint[MaxDuplicatesReported];
    private readonly List<ushort> ssnScratch = [];
    private readonly List<uint> tsnScratch = [];
    private readonly ushort[] gapScratch = new ushort[1024];
    private uint cumTsn;
    private uint highestTsnReceived;
    private long receiveBuffered;
    private int duplicateCount;
    private bool dataInPacket;
    private bool sackImmediate;
    private bool sackPending;
    private int packetsSinceAck;
    private long ackDeadline;
    private int channelsAtCapacity;
    private long lastAdvertisedRwnd;

    /// <summary>Gets the cumulative TSN this side received.</summary>
    internal uint ReceivedCumulativeTsn
    {
        get
        {
            lock (gate)
            {
                return cumTsn;
            }
        }
    }

    /// <summary>Gets the receive window this side would advertise now.</summary>
    internal long CurrentReceiveWindow
    {
        get
        {
            lock (gate)
            {
                return AdvertisedWindow();
            }
        }
    }

    /// <summary>Gets the bytes held for reassembly, ordering, and unread delivered messages (what the receive window counts).</summary>
    internal long ReceiveBufferedBytes
    {
        get
        {
            lock (gate)
            {
                return receiveBuffered;
            }
        }
    }

    private void InitializeReceiverLocked(uint peerInitialTsn)
    {
        ReleaseReceiveState();
        cumTsn = peerInitialTsn - 1;
        highestTsnReceived = cumTsn;
        peerLastRequestSeq = peerInitialTsn - 1;
        peerLastResult = ReconfigResult.SuccessNothingToDo;
    }

    private void ReleaseReceiveState()
    {
        foreach (StoredFragment fragment in fragments.Values)
        {
            ArrayPool<byte>.Shared.Return(fragment.Buffer);
        }

        fragments.Clear();
        inboundStreams.Clear();
        deferredResets.Clear();
        received.Clear();
        receiveBuffered = 0;
        duplicateCount = 0;
        sackPending = false;
        sackImmediate = false;
        packetsSinceAck = 0;
    }

    private void OnData(in DataChunkView data)
    {
        dataInPacket = true;
        uint tsn = data.Tsn;
        if (Serial.Le(tsn, cumTsn) || received.Contains(tsn))
        {
            // RFC 9260 section 6.2: duplicates are reported in the next SACK, which goes out at once.
            if (duplicateCount < MaxDuplicatesReported)
            {
                duplicates[duplicateCount++] = tsn;
            }

            sackImmediate = true;
            return;
        }

        if (tsn - cumTsn > TsnSet.Window)
        {
            // Beyond what this side tracks: dropped unacknowledged; the peer retransmits it.
            sackImmediate = true;
            return;
        }

        if (data.Payload.IsEmpty)
        {
            Span<byte> info = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(info, tsn);
            AbortWithCauseLocked(SctpErrorCause.NoUserData, info, "the peer sent a DATA chunk without user data");
            return;
        }

        int length = data.Payload.Length;
        bool noRoom = channelsAtCapacity > 0 || receiveBuffered + length > options.ReceiveBufferSize;
        if (noRoom && (Serial.Gt(tsn, highestTsnReceived) || receiveBuffered + length > 2L * options.ReceiveBufferSize))
        {
            // RFC 9260 section 6.2: with no room, new data above the highest TSN is dropped (and not acknowledged).
            sackImmediate = true;
            return;
        }

        bool gapsBefore = highestTsnReceived != cumTsn;
        received.Add(tsn);
        if (Serial.Gt(tsn, highestTsnReceived))
        {
            highestTsnReceived = tsn;
        }

        if (tsn != cumTsn + 1 || gapsBefore)
        {
            // Out of order, or filling a hole: acknowledge at once so the sender learns of the gap or its repair.
            sackImmediate = true;
        }

        AdvanceCumulativeTsn();
        if (data.StreamId == ushort.MaxValue)
        {
            Span<byte> info = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(info, data.StreamId);
            info[2] = 0;
            info[3] = 0;
            QueueError(SctpErrorCause.InvalidStreamIdentifier, info);
            return;
        }

        ProcessUserData(data);
        CheckDeferredResetsLocked();
    }

    private void AdvanceCumulativeTsn()
    {
        while (received.Contains(cumTsn + 1))
        {
            cumTsn++;
            received.Remove(cumTsn);
        }
    }

    private void ProcessUserData(in DataChunkView data)
    {
        int length = data.Payload.Length;
        receiveBuffered += length;
        if (data.Beginning && data.End)
        {
            byte[]? message = length <= options.MaxMessageSize ? data.Payload.ToArray() : null;
            if (data.Unordered)
            {
                DeliverLocked(data.StreamId, data.Ppid, message, length);
            }
            else
            {
                OrderedLocked(data.StreamId, data.Ssn, data.Tsn, new WaitingMessage(data.Tsn, data.Ppid, message, length));
            }

            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        data.Payload.CopyTo(buffer);
        fragments[data.Tsn] = new StoredFragment
        {
            Buffer = buffer,
            Length = length,
            Ppid = data.Ppid,
            StreamId = data.StreamId,
            Ssn = data.Ssn,
            Flags = data.Flags
        };
        TryReassembleLocked(data.Tsn);
    }

    private static bool SameMessage(in StoredFragment a, in StoredFragment b) =>
        a.StreamId == b.StreamId &&
        (a.Flags & DataChunkView.FlagUnordered) == (b.Flags & DataChunkView.FlagUnordered) &&
        ((a.Flags & DataChunkView.FlagUnordered) != 0 || a.Ssn == b.Ssn);

    /// <summary>Reassembles the message a new fragment belongs to once its fragments, consecutive TSNs from B to E, are all here.</summary>
    private void TryReassembleLocked(uint tsn)
    {
        StoredFragment anchor = fragments[tsn];
        uint start = tsn;
        StoredFragment first = anchor;
        while ((first.Flags & DataChunkView.FlagBeginning) == 0)
        {
            if (!fragments.TryGetValue(start - 1, out StoredFragment previous) || !SameMessage(previous, anchor) ||
                (previous.Flags & DataChunkView.FlagEnd) != 0)
            {
                return;
            }

            start--;
            first = previous;
        }

        uint end = tsn;
        StoredFragment last = anchor;
        while ((last.Flags & DataChunkView.FlagEnd) == 0)
        {
            if (!fragments.TryGetValue(end + 1, out StoredFragment next) || !SameMessage(next, anchor) ||
                (next.Flags & DataChunkView.FlagBeginning) != 0)
            {
                return;
            }

            end++;
            last = next;
        }

        long total = 0;
        for (uint t = start; ; t++)
        {
            total += fragments[t].Length;
            if (t == end)
            {
                break;
            }
        }

        byte[]? message = total <= options.MaxMessageSize ? new byte[total] : null;
        int offset = 0;
        for (uint t = start; ; t++)
        {
            fragments.Remove(t, out StoredFragment fragment);
            if (message is not null)
            {
                fragment.Buffer.AsSpan(0, fragment.Length).CopyTo(message.AsSpan(offset));
            }

            offset += fragment.Length;
            ArrayPool<byte>.Shared.Return(fragment.Buffer);
            if (t == end)
            {
                break;
            }
        }

        if ((anchor.Flags & DataChunkView.FlagUnordered) != 0)
        {
            DeliverLocked(anchor.StreamId, first.Ppid, message, (int)total);
        }
        else
        {
            OrderedLocked(anchor.StreamId, first.Ssn, start, new WaitingMessage(start, first.Ppid, message, (int)total));
        }
    }

    private InboundStream GetInboundStream(ushort streamId)
    {
        ref InboundStream? stream = ref CollectionsMarshal.GetValueRefOrAddDefault(inboundStreams, streamId, out _);
        return stream ??= new InboundStream();
    }

    /// <summary>Delivers an ordered message in SSN order, holding later ones and ones behind a deferred stream reset.</summary>
    private void OrderedLocked(ushort streamId, ushort ssn, uint firstTsn, in WaitingMessage message)
    {
        InboundStream stream = GetInboundStream(streamId);
        if (stream.DeferredResetTsn is { } last && Serial.Gt(firstTsn, last))
        {
            // RFC 6525 E2: data after the sender's last assigned TSN waits until the reset is performed.
            stream.Held.Add((ssn, message));
            return;
        }

        if (ssn == stream.NextSsn)
        {
            stream.NextSsn++;
            DeliverLocked(streamId, message.Ppid, message.Data, message.Length);
            DrainWaitingLocked(streamId, stream);
        }
        else if (Serial.Gt(ssn, stream.NextSsn) && stream.Waiting.TryAdd(ssn, message))
        {
            return;
        }
        else
        {
            // An SSN already delivered: nothing to do with it.
            receiveBuffered -= message.Length;
        }
    }

    private void DrainWaitingLocked(ushort streamId, InboundStream stream)
    {
        while (stream.Waiting.Remove(stream.NextSsn, out WaitingMessage next))
        {
            stream.NextSsn++;
            DeliverLocked(streamId, next.Ppid, next.Data, next.Length);
        }
    }

    /// <summary>Hands a complete message to its channel, or drops and counts it. <paramref name="counted"/> bytes leave the reassembly accounting.</summary>
    private void DeliverLocked(ushort streamId, uint ppid, byte[]? data, int counted)
    {
        channels.TryGetValue(streamId, out DataChannel? channel);
        if (data is null)
        {
            receiveBuffered -= counted;
            CountDropped(SctpDropReason.TooLarge, channel, sent: false);
            return;
        }

        if (channel is null || channel.State is DataChannelState.Closed || channel.RemoteResetDone)
        {
            receiveBuffered -= counted;
            CountDropped(SctpDropReason.NoChannel, null, sent: false);
            return;
        }

        DataChannelMessage message;
        switch (ppid)
        {
            case PpidString:
                message = new DataChannelMessage(DataChannelMessageKind.Text, data);
                break;
            case PpidBinary:
                message = new DataChannelMessage(DataChannelMessageKind.Binary, data);
                break;
            case PpidStringEmpty:
                message = new DataChannelMessage(DataChannelMessageKind.Text, ReadOnlyMemory<byte>.Empty);
                break;
            case PpidBinaryEmpty:
                message = new DataChannelMessage(DataChannelMessageKind.Binary, ReadOnlyMemory<byte>.Empty);
                break;
            default:
                // DCEP (50) is not used with negotiated channels; deprecated partial PPIDs and unknown ones are dropped.
                receiveBuffered -= counted;
                CountDropped(SctpDropReason.UnsupportedPpid, channel, sent: false);
                return;
        }

        receiveBuffered -= counted - message.Data.Length;
        if (channel.Options.IsLossy && channel.InboundCount >= channel.Options.ReceiveCapacity &&
            channel.TryDropOldest(out DataChannelMessage oldest))
        {
            channel.InboundCount--;
            receiveBuffered -= oldest.Data.Length;
            CountDropped(SctpDropReason.ReceiveQueueFull, channel, sent: false);
        }

        if (!channel.Enqueue(message))
        {
            receiveBuffered -= message.Data.Length;
            return;
        }

        channel.InboundCount++;
        if (!channel.Options.IsLossy && !channel.CountsAgainstWindow && channel.InboundCount >= channel.Options.ReceiveCapacity)
        {
            // The reader is behind: the receive window closes until it catches up (back-pressure to the sender).
            channel.CountsAgainstWindow = true;
            channelsAtCapacity++;
        }
    }

    /// <summary>The reader took a message: its bytes leave the receive window, and a window that reopens is advertised.</summary>
    internal void OnMessageRead(DataChannel channel, int bytes)
    {
        lock (gate)
        {
            channel.InboundCount--;
            if (state == SctpAssociationState.Closed)
            {
                return;
            }

            receiveBuffered = Math.Max(0, receiveBuffered - bytes);
            if (channel.CountsAgainstWindow && channel.InboundCount < channel.Options.ReceiveCapacity)
            {
                channel.CountsAgainstWindow = false;
                channelsAtCapacity--;
            }

            if (IsEstablishedLike(state))
            {
                long window = AdvertisedWindow();
                long step = Math.Max(packetSize, options.ReceiveBufferSize / 4);
                if ((lastAdvertisedRwnd < packetSize && window >= packetSize) || window >= lastAdvertisedRwnd + step)
                {
                    // RFC 9260 section 6.2: a window update as the application consumes data.
                    sackPending = true;
                    Flush();
                }
            }
        }
    }

    private long AdvertisedWindow() =>
        channelsAtCapacity > 0 ? 0 : Math.Max(0, options.ReceiveBufferSize - receiveBuffered);

    private void OnForwardTsn(in ForwardTsnChunkView forward)
    {
        dataInPacket = true;
        uint newCumulative = forward.NewCumulativeTsn;
        if (Serial.Le(newCumulative, cumTsn))
        {
            // RFC 3758 section 3.6: out of date; a SACK tells the sender where this side is.
            sackImmediate = true;
            return;
        }

        if (fragments.Count > 0)
        {
            tsnScratch.Clear();
            foreach (uint key in fragments.Keys)
            {
                if (Serial.Le(key, newCumulative))
                {
                    tsnScratch.Add(key);
                }
            }

            foreach (uint key in tsnScratch)
            {
                fragments.Remove(key, out StoredFragment fragment);
                receiveBuffered -= fragment.Length;
                ArrayPool<byte>.Shared.Return(fragment.Buffer);
            }
        }

        uint clearTo = Serial.Lt(newCumulative, highestTsnReceived) ? newCumulative : highestTsnReceived;
        for (uint t = cumTsn + 1; Serial.Le(t, clearTo); t++)
        {
            received.Remove(t);
        }

        cumTsn = newCumulative;
        if (Serial.Gt(newCumulative, highestTsnReceived))
        {
            highestTsnReceived = newCumulative;
        }

        AdvanceCumulativeTsn();
        for (int i = 0; i < forward.StreamCount; i++)
        {
            (ushort streamId, ushort ssn) = forward.Stream(i);
            SkipToLocked(streamId, ssn);
        }

        CheckDeferredResetsLocked();
    }

    /// <summary>RFC 3758 section 3.6: delivers what waits up to the skipped SSN, then moves past it.</summary>
    private void SkipToLocked(ushort streamId, ushort ssn)
    {
        InboundStream stream = GetInboundStream(streamId);
        ssnScratch.Clear();
        foreach (ushort waiting in stream.Waiting.Keys)
        {
            if (Serial.Le(waiting, ssn))
            {
                ssnScratch.Add((ushort)(waiting - stream.NextSsn));
            }
        }

        ssnScratch.Sort();
        ushort origin = stream.NextSsn;
        foreach (ushort relative in ssnScratch)
        {
            stream.Waiting.Remove((ushort)(origin + relative), out WaitingMessage message);
            DeliverLocked(streamId, message.Ppid, message.Data, message.Length);
        }

        ushort next = (ushort)(ssn + 1);
        if (Serial.Gt(next, stream.NextSsn))
        {
            stream.NextSsn = next;
        }

        DrainWaitingLocked(streamId, stream);
    }

    private void AfterPacketLocked()
    {
        if (!dataInPacket)
        {
            return;
        }

        packetsSinceAck++;
        if (sackImmediate || packetsSinceAck >= 2 || state is not SctpAssociationState.Established)
        {
            sackPending = true;
        }
        else if (ackDeadline == 0)
        {
            ackDeadline = time.GetTimestamp() + Ticks.From(time, options.DelayedAckTime);
            ArmTimer(ackTimer, options.DelayedAckTime);
        }

        sackImmediate = false;
        if (state == SctpAssociationState.ShutdownSent)
        {
            // RFC 9260 section 9.2: every packet with DATA is answered with SHUTDOWN too, and T2 restarts.
            shutdownChunkPending = true;
            ArmT2();
        }
    }

    private void OnAckTimer()
    {
        lock (gate)
        {
            if (!IsDue(ref ackDeadline, ackTimer) || state == SctpAssociationState.Closed)
            {
                return;
            }

            sackPending = true;
            Flush();
        }
    }

    /// <summary>Writes a SACK: the cumulative TSN, the window, gap blocks that fit, and duplicates.</summary>
    private bool TryWriteSack(ref SctpPacketWriter writer)
    {
        int room = writer.Remaining - 4 - 12;
        if (room < 0)
        {
            return false;
        }

        int dupCount = Math.Min(duplicateCount, room / 4);
        room -= dupCount * 4;
        int gaps = 0;
        int maxGaps = Math.Min(room / 4, gapScratch.Length / 2);
        uint from = cumTsn + 1;
        while (gaps < maxGaps && Serial.Le(from, highestTsnReceived) &&
               received.TryFindNext(from, highestTsnReceived, present: true, out uint start))
        {
            uint end = received.TryFindNext(start, highestTsnReceived, present: false, out uint hole) ? hole - 1 : highestTsnReceived;
            gapScratch[gaps * 2] = (ushort)(start - cumTsn);
            gapScratch[(gaps * 2) + 1] = (ushort)(end - cumTsn);
            gaps++;
            from = end + 1;
        }

        long window = AdvertisedWindow();
        if (!writer.TryBeginChunk(SctpChunkType.Sack, 0, 12 + (gaps * 4) + (dupCount * 4), out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(value, cumTsn);
        BinaryPrimitives.WriteUInt32BigEndian(value[4..], (uint)window);
        BinaryPrimitives.WriteUInt16BigEndian(value[8..], (ushort)gaps);
        BinaryPrimitives.WriteUInt16BigEndian(value[10..], (ushort)dupCount);
        for (int i = 0; i < gaps; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(value[(12 + (i * 4))..], gapScratch[i * 2]);
            BinaryPrimitives.WriteUInt16BigEndian(value[(14 + (i * 4))..], gapScratch[(i * 2) + 1]);
        }

        for (int i = 0; i < dupCount; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(value[(12 + (gaps * 4) + (i * 4))..], duplicates[i]);
        }

        lastAdvertisedRwnd = window;
        duplicateCount = 0;
        packetsSinceAck = 0;
        sackPending = false;
        if (ackDeadline != 0)
        {
            ackDeadline = 0;
            StopTimer(ackTimer);
        }

        return true;
    }
}
