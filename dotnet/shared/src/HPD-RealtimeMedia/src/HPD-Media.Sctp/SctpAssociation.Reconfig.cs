#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Sctp;

public sealed partial class SctpAssociation
{
    private readonly List<DeferredReset> deferredResets = [];
    private readonly List<ushort> streamsToReset = [];
    private uint nextRequestSeq;
    private uint peerLastRequestSeq;
    private ReconfigResult peerLastResult;
    private uint? inflightRequestSeq;
    private ushort[]? inflightStreams;
    private byte[]? inflightRequestChunk;
    private bool inflightAnsweredInProgress;
    private long reconfigDeadline;
    private TimeSpan reconfigInterval;

    // ---- channels ----

    internal DataChannel? FindChannelForTesting(ushort id)
    {
        lock (gate)
        {
            return channels.GetValueOrDefault(id);
        }
    }

    private void OpenChannelLocked(DataChannel channel)
    {
        if (channel.Id >= peerInboundStreams)
        {
            string reason = $"the peer accepts stream ids below {peerInboundStreams}";
            channels.Remove(channel.Id);
            channel.MarkClosed(reason);
            SctpLog.ChannelClosed(logger, channel.Id, channel.Label, reason);
            return;
        }

        _ = GetOutboundStream(channel.Id);
        channel.SetState(DataChannelState.Open);
        SctpLog.ChannelOpened(logger, channel.Id, channel.Label, channel.Options.Ordered, channel.Options.MaxRetransmits, channel.Options.MaxPacketLifeTime);
    }

    /// <summary>Starts closing a channel: queued messages are sent, then its outgoing stream is reset (RFC 8831 section 6.7).</summary>
    internal void CloseChannel(DataChannel channel)
    {
        lock (gate)
        {
            if (channel.CloseRequested || channel.State == DataChannelState.Closed)
            {
                return;
            }

            channel.CloseRequested = true;
            if (state == SctpAssociationState.Closed || !channels.TryGetValue(channel.Id, out DataChannel? registered) || !ReferenceEquals(registered, channel))
            {
                channel.MarkClosed("the association is closed");
                return;
            }

            if (state is SctpAssociationState.New or SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed)
            {
                // Nothing was sent on it yet: it closes at once.
                DropQueuedLocked(channel.Id);
                channels.Remove(channel.Id);
                channel.MarkClosed("closed before the association was established");
                SctpLog.ChannelClosed(logger, channel.Id, channel.Label, "closed before the association was established");
                return;
            }

            channel.SetState(DataChannelState.Closing);
            FailSendWaiters(channel, "the channel is closing");
            CheckStreamResetReadyLocked(channel.Id);
            Flush();
        }
    }

    private void DropQueuedLocked(ushort streamId)
    {
        if (outboundStreams.TryGetValue(streamId, out OutboundStream? stream))
        {
            while (stream.Queue.TryDequeue(out OutboundMessage? message))
            {
                message.Channel?.AddBuffered(-message.Remaining);
                ReturnMessage(message);
            }
        }
    }

    /// <summary>Queues the outgoing reset of a closing channel's stream once nothing of it is left unsent.</summary>
    private void CheckStreamResetReadyLocked(ushort streamId)
    {
        if (!channels.TryGetValue(streamId, out DataChannel? channel) || !channel.CloseRequested || channel.LocalResetDone ||
            streamsToReset.Contains(streamId) || (inflightStreams is not null && Array.IndexOf(inflightStreams, streamId) >= 0) ||
            ReferenceEquals(currentStream, outboundStreams.GetValueOrDefault(streamId)) ||
            (outboundStreams.TryGetValue(streamId, out OutboundStream? stream) && stream.Queue.Count > 0))
        {
            return;
        }

        if (!peerReconfig)
        {
            // The peer cannot reset streams: the channel closes on this side only.
            channel.LocalResetDone = true;
            TryFinishChannelCloseLocked(channel);
            return;
        }

        streamsToReset.Add(streamId);
    }

    private void TryFinishChannelCloseLocked(DataChannel channel)
    {
        if (!channel.LocalResetDone || (!channel.RemoteResetDone && peerReconfig))
        {
            return;
        }

        channels.Remove(channel.Id);
        outboundStreams.Remove(channel.Id);
        inboundStreams.Remove(channel.Id);
        channel.MarkClosed("closed");
        SctpLog.ChannelClosed(logger, channel.Id, channel.Label, "both directions of the stream were reset");
    }

    // ---- sending reset requests ----

    /// <summary>Builds an Outgoing SSN Reset Request (RFC 6525 section 5.1.2) when none is in flight and streams wait for one.</summary>
    private void QueueResetRequestLocked()
    {
        if (inflightRequestSeq is not null || streamsToReset.Count == 0 || !IsEstablishedLike(state) || !peerReconfig)
        {
            return;
        }

        int maxStreams = Math.Min(streamsToReset.Count, (packetSize - SctpCommonHeader.Length - 4 - 16) / 2);
        ushort[] streams = streamsToReset.GetRange(0, maxStreams).ToArray();
        streamsToReset.RemoveRange(0, maxStreams);
        uint seq = nextRequestSeq++;
        int parameterLength = 16 + (2 * streams.Length);
        int chunkLength = 4 + SctpPacketWriter.Padded(parameterLength);
        byte[] chunk = new byte[chunkLength];
        chunk[0] = (byte)SctpChunkType.ReConfig;
        BinaryPrimitives.WriteUInt16BigEndian(chunk.AsSpan(2), (ushort)(4 + parameterLength));
        Span<byte> parameter = chunk.AsSpan(4);
        BinaryPrimitives.WriteUInt16BigEndian(parameter, SctpParameterType.OutgoingSsnResetRequest);
        BinaryPrimitives.WriteUInt16BigEndian(parameter[2..], (ushort)parameterLength);
        BinaryPrimitives.WriteUInt32BigEndian(parameter[4..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(parameter[8..], peerLastRequestSeq);
        BinaryPrimitives.WriteUInt32BigEndian(parameter[12..], nextTsn - 1);
        for (int i = 0; i < streams.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(parameter[(16 + (2 * i))..], streams[i]);
            GetOutboundStream(streams[i]).ResetPending = true;
        }

        inflightRequestSeq = seq;
        inflightStreams = streams;
        inflightRequestChunk = chunk.AsSpan(0, 4 + parameterLength).ToArray();
        inflightAnsweredInProgress = false;
        _ = control.TryAdd(inflightRequestChunk);
        reconfigInterval = rto;
        ArmReconfigTimer();
    }

    private void ArmReconfigTimer()
    {
        reconfigDeadline = time.GetTimestamp() + Ticks.From(time, reconfigInterval);
        ArmTimer(reconfigTimer, reconfigInterval);
    }

    private void OnReconfigTimer()
    {
        lock (gate)
        {
            if (!IsDue(ref reconfigDeadline, reconfigTimer) || inflightRequestChunk is null || !IsEstablishedLike(state))
            {
                return;
            }

            // RFC 6525 H2: after "In progress" the retransmission does not count as an error.
            if (!inflightAnsweredInProgress && ++errorCount > options.MaxRetransmissions)
            {
                AbortLocked("the peer did not answer a stream reset request", sendAbort: true);
                return;
            }

            reconfigInterval = TimeSpan.FromTicks(Math.Min(reconfigInterval.Ticks * 2, options.RtoMax.Ticks));
            _ = control.TryAdd(inflightRequestChunk);
            ArmReconfigTimer();
            Flush();
        }
    }

    // ---- receiving RE-CONFIG ----

    private void OnReconfig(ReadOnlySpan<byte> value)
    {
        var reader = new SctpTlvReader(value);
        bool request = false;
        while (reader.TryRead(out ushort type, out ReadOnlySpan<byte> parameter, out _))
        {
            switch (type)
            {
                case SctpParameterType.OutgoingSsnResetRequest when parameter.Length >= 12:
                    {
                        request = true;
                        uint seq = BinaryPrimitives.ReadUInt32BigEndian(parameter);
                        uint lastTsn = BinaryPrimitives.ReadUInt32BigEndian(parameter[8..]);
                        ReadOnlySpan<byte> list = parameter[12..];
                        var streams = new ushort[list.Length / 2];
                        for (int i = 0; i < streams.Length; i++)
                        {
                            streams[i] = BinaryPrimitives.ReadUInt16BigEndian(list[(2 * i)..]);
                        }

                        ReconfigResult result;
                        if (seq == peerLastRequestSeq + 1)
                        {
                            peerLastRequestSeq = seq;
                            result = PerformOrDeferResetLocked(seq, lastTsn, streams);
                            peerLastResult = result;
                        }
                        else if (seq == peerLastRequestSeq)
                        {
                            // A retransmission: the same answer, now "performed" if the deferred reset ran meanwhile.
                            result = peerLastResult;
                        }
                        else
                        {
                            result = ReconfigResult.ErrorBadSequenceNumber;
                        }

                        QueueReconfigResponse(seq, result);
                        break;
                    }

                case SctpParameterType.IncomingSsnResetRequest when parameter.Length >= 4:
                case SctpParameterType.SsnTsnResetRequest when parameter.Length >= 4:
                case SctpParameterType.AddOutgoingStreamsRequest when parameter.Length >= 4:
                case SctpParameterType.AddIncomingStreamsRequest when parameter.Length >= 4:
                    {
                        // Data channels need only outgoing resets; other requests are denied (RFC 6525 section 5.2.1).
                        request = true;
                        uint seq = BinaryPrimitives.ReadUInt32BigEndian(parameter);
                        ReconfigResult result;
                        if (seq == peerLastRequestSeq + 1)
                        {
                            peerLastRequestSeq = seq;
                            result = ReconfigResult.Denied;
                            peerLastResult = result;
                        }
                        else
                        {
                            result = seq == peerLastRequestSeq ? peerLastResult : ReconfigResult.ErrorBadSequenceNumber;
                        }

                        QueueReconfigResponse(seq, result);
                        break;
                    }

                case SctpParameterType.ReconfigurationResponse when parameter.Length >= 8:
                    OnReconfigResponse(BinaryPrimitives.ReadUInt32BigEndian(parameter), (ReconfigResult)BinaryPrimitives.ReadUInt32BigEndian(parameter[4..]));
                    break;
                default:
                    if ((type >> 14) is 0 or 1)
                    {
                        return;
                    }

                    break;
            }
        }

        if (request)
        {
            // RFC 6525 section 5.2.1: a SACK goes with the response.
            sackPending = true;
        }
    }

    private ReconfigResult PerformOrDeferResetLocked(uint seq, uint lastTsn, ushort[] streams)
    {
        if (Serial.Le(lastTsn, cumTsn))
        {
            PerformIncomingResetLocked(streams);
            return ReconfigResult.SuccessPerformed;
        }

        // E2: data up to the sender's last assigned TSN is still missing.
        deferredResets.Add(new DeferredReset(seq, lastTsn, streams));
        if (streams.Length == 0)
        {
            foreach (InboundStream stream in inboundStreams.Values)
            {
                stream.DeferredResetTsn = lastTsn;
            }
        }
        else
        {
            foreach (ushort id in streams)
            {
                GetInboundStream(id).DeferredResetTsn = lastTsn;
            }
        }

        return ReconfigResult.InProgress;
    }

    private void CheckDeferredResetsLocked()
    {
        for (int i = 0; i < deferredResets.Count; i++)
        {
            DeferredReset deferred = deferredResets[i];
            if (!Serial.Le(deferred.LastTsn, cumTsn))
            {
                continue;
            }

            deferredResets.RemoveAt(i--);
            PerformIncomingResetLocked(deferred.Streams);
            if (deferred.RequestSeq == peerLastRequestSeq && peerLastResult == ReconfigResult.InProgress)
            {
                peerLastResult = ReconfigResult.SuccessPerformed;

                // The peer's timer runs for the request; answering now saves it a retransmission (RFC 6525 H1).
                QueueReconfigResponse(deferred.RequestSeq, ReconfigResult.SuccessPerformed);
            }
        }
    }

    /// <summary>E3-E4: the streams' next SSN is 0 again, held data is released, and their channels learn the peer closed.</summary>
    private void PerformIncomingResetLocked(ushort[] streams)
    {
        if (streams.Length == 0)
        {
            foreach (ushort id in inboundStreams.Keys.ToArray())
            {
                ResetInboundStreamLocked(id);
            }

            foreach (DataChannel channel in channels.Values.ToArray())
            {
                OnRemoteResetLocked(channel);
            }

            return;
        }

        foreach (ushort id in streams)
        {
            ResetInboundStreamLocked(id);
            if (channels.TryGetValue(id, out DataChannel? channel))
            {
                OnRemoteResetLocked(channel);
            }
        }
    }

    private void ResetInboundStreamLocked(ushort id)
    {
        InboundStream stream = GetInboundStream(id);
        foreach (WaitingMessage stale in stream.Waiting.Values)
        {
            receiveBuffered -= stale.Length;
        }

        stream.Waiting.Clear();
        stream.NextSsn = 0;
        stream.DeferredResetTsn = null;
        if (stream.Held.Count > 0)
        {
            (ushort Ssn, WaitingMessage Message)[] held = [.. stream.Held];
            stream.Held.Clear();
            foreach ((ushort ssn, WaitingMessage message) in held)
            {
                OrderedLocked(id, ssn, message.FirstTsn, message);
            }
        }
    }

    /// <summary>The peer reset its outgoing stream: reading ends after what arrived, and this side resets its own in turn.</summary>
    private void OnRemoteResetLocked(DataChannel channel)
    {
        if (channel.RemoteResetDone || channel.State == DataChannelState.Closed)
        {
            return;
        }

        channel.RemoteResetDone = true;
        channel.CompleteInbound();
        SctpLog.ChannelRemoteClose(logger, channel.Id, channel.Label);
        if (!channel.CloseRequested)
        {
            channel.CloseRequested = true;
            channel.SetState(DataChannelState.Closing);
            FailSendWaiters(channel, "the peer closed the channel");
            CheckStreamResetReadyLocked(channel.Id);
        }

        TryFinishChannelCloseLocked(channel);
    }

    private void QueueReconfigResponse(uint seq, ReconfigResult result)
    {
        Span<byte> chunk = stackalloc byte[16];
        chunk[0] = (byte)SctpChunkType.ReConfig;
        chunk[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(chunk[2..], 16);
        BinaryPrimitives.WriteUInt16BigEndian(chunk[4..], SctpParameterType.ReconfigurationResponse);
        BinaryPrimitives.WriteUInt16BigEndian(chunk[6..], 12);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[8..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[12..], (uint)result);
        _ = control.TryAdd(chunk);
    }

    private void OnReconfigResponse(uint seq, ReconfigResult result)
    {
        if (inflightRequestSeq != seq || inflightStreams is null)
        {
            return;
        }

        if (result == ReconfigResult.InProgress)
        {
            // H2: the request stays in flight; its timer restarts and its retransmission does not count as an error.
            inflightAnsweredInProgress = true;
            reconfigInterval = rto;
            ArmReconfigTimer();
            return;
        }

        ushort[] streams = inflightStreams;
        inflightRequestSeq = null;
        inflightStreams = null;
        inflightRequestChunk = null;
        reconfigDeadline = 0;
        StopTimer(reconfigTimer);
        if (result is not (ReconfigResult.SuccessPerformed or ReconfigResult.SuccessNothingToDo))
        {
            SctpLog.StreamResetRefused(logger, streams.Length, result.ToString());
        }

        foreach (ushort id in streams)
        {
            if (outboundStreams.TryGetValue(id, out OutboundStream? stream))
            {
                // H4: the stream starts over at SSN 0.
                stream.NextSsn = 0;
                stream.ResetPending = false;
            }

            if (channels.TryGetValue(id, out DataChannel? channel) && channel.CloseRequested)
            {
                channel.LocalResetDone = true;
                if (result is not (ReconfigResult.SuccessPerformed or ReconfigResult.SuccessNothingToDo))
                {
                    // Refused: the channel cannot be closed in step with the peer; it closes here.
                    channel.RemoteResetDone = true;
                }

                TryFinishChannelCloseLocked(channel);
            }
        }
    }
}
