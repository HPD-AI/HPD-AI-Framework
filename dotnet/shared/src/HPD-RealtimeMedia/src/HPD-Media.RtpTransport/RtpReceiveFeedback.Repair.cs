#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The repair half of the receive-feedback component (design sections 3.4 and 3.7): the calls into the NACK generator, and the standing
/// full intra requests. Everything here runs under <c>feedbackGate</c>, written from <c>receiveGate</c> and read by the repair timer
/// with <c>feedbackGate</c> alone.
/// </summary>
internal sealed partial class RtpReceiveFeedback
{
    /// <summary>The most media SSRCs the component tracks for NACK: the transport's source limit.</summary>
    private const int MaximumTrackers = RtpTransportLimits.MaxRemoteSources;

    /// <summary>The most key frame request states: one per receiver.</summary>
    private const int MaximumKeyFrameStates = RtpTransportLimits.MaxSendersAndReceivers;

    /// <summary>The most target SSRCs of FIR sequence numbers kept.</summary>
    private const int MaximumFirTargets = 64;

    private sealed class KeyFrameRequestState(RtpReceiver receiver, uint[] ssrcs)
    {
        public RtpReceiver Receiver { get; } = receiver;

        public uint[] Ssrcs { get; set; } = ssrcs;

        public bool FullIntra { get; set; }

        /// <summary>When the last picture loss indication was queued, or null: it outlives the requests, to space them.</summary>
        public long? PictureLossSentAt { get; set; }

        public long FullIntraStarted { get; set; }

        public long FullIntraNext { get; set; }
    }

    /// <summary>The number of NACK trackers, for tests.</summary>
    internal int TrackerCount
    {
        get
        {
            lock (gate)
            {
                return nack.TrackerCount;
            }
        }
    }

    /// <summary>The numbers missing now for one SSRC, for tests.</summary>
    internal int MissingCount(uint ssrc)
    {
        lock (gate)
        {
            return nack.MissingCount(ssrc);
        }
    }

    /// <summary>Whether a full intra request stands for the receiver, for tests.</summary>
    internal bool StandingFullIntra(RtpReceiver receiver)
    {
        lock (gate)
        {
            foreach (KeyFrameRequestState state in keyFrames)
            {
                if (ReferenceEquals(state.Receiver, receiver))
                {
                    return state.FullIntra;
                }
            }

            return false;
        }
    }

    /// <summary>Forgets the missing numbers of <paramref name="ssrc"/> before <paramref name="sequenceNumber"/>, when the SSRC is the receiver's.</summary>
    public void StopRepairBefore(RtpReceiver receiver, uint ssrc, ushort sequenceNumber)
    {
        lock (gate)
        {
            nack.StopRepairBefore(receiver, ssrc, sequenceNumber);
        }
    }

    // NACK ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Records a media packet that was routed to <paramref name="receiver"/> (design section 3.4): a gap is requested at once, and what
    /// arrived out of order or again is crossed off. RTX SSRCs are never tracked: the caller passes only original streams.
    /// </summary>
    /// <param name="ssrc">The media SSRC.</param>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <param name="receiver">The receiver the packet went to.</param>
    public void OnMediaPacket(uint ssrc, ushort sequenceNumber, long now, RtpReceiver receiver)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            nack.OnMediaPacket(ssrc, sequenceNumber, now, receiver);
            ArmRepairLocked(now);
        }

        FlushRounds();
    }

    /// <summary>
    /// Records a packet that RTX recovered (RFC 4588 section 4) before it is delivered: it is crossed off the list, and a number that already
    /// arrived is a duplicate the receiver drops.
    /// </summary>
    /// <param name="ssrc">The media SSRC the RTX stream repairs.</param>
    /// <param name="originalSequenceNumber">The OSN.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <returns>True when the packet is a duplicate of one already seen.</returns>
    public bool OnRecoveredPacket(uint ssrc, ushort originalSequenceNumber, long now)
    {
        bool duplicate = false;
        lock (gate)
        {
            if (disposed || !nack.OnRecoveredPacket(ssrc, originalSequenceNumber, now, out duplicate))
            {
                return false;
            }

            ArmRepairLocked(now);
        }

        FlushRounds();
        return duplicate;
    }

    /// <summary>
    /// Finds the media streams of <paramref name="section"/> that have an outstanding request for a sequence number and no RTX stream yet:
    /// the match that associates an RTX SSRC by its OSN (RFC 4588 section 5.3).
    /// </summary>
    /// <param name="originalSequenceNumber">The OSN of the RTX packet.</param>
    /// <param name="section">The receiver whose RTX payload type the packet used, or null for any.</param>
    /// <param name="matches">Where the media SSRCs go.</param>
    /// <returns>The number of matches written.</returns>
    public int FindOutstanding(ushort originalSequenceNumber, RtpReceiver? section, Span<uint> matches)
    {
        lock (gate)
        {
            return nack.FindOutstanding(originalSequenceNumber, section, matches);
        }
    }

    /// <summary>Tells the component which RTX SSRC repairs a media SSRC: its requests no longer wait on an unresolved association.</summary>
    public void SetRtxAssociation(uint mediaSsrc, uint rtxSsrc)
    {
        lock (gate)
        {
            nack.SetRtxAssociation(mediaSsrc, rtxSsrc);
        }
    }

    /// <summary>A BYE named an SSRC (RFC 4588 section 5.3: stop requesting retransmissions for it); an RTX SSRC that left leaves its media stream unassociated.</summary>
    public void OnBye(uint ssrc)
    {
        lock (gate)
        {
            nack.OnBye(ssrc);
            remb.OnBye(ssrc);
        }
    }

    /// <summary>Forgets a receiver's trackers and standing requests: it was removed.</summary>
    public void RemoveReceiver(RtpReceiver receiver)
    {
        lock (gate)
        {
            nack.RemoveReceiver(receiver);
            keyFrames.RemoveAll(state => ReferenceEquals(state.Receiver, receiver));
        }
    }

    /// <summary>Reports the rounds the service steps saw to the account's delivery check, outside the lock (it may log).</summary>
    private void FlushRounds()
    {
        int answered;
        int unanswered;
        lock (gate)
        {
            answered = answeredRounds;
            unanswered = unansweredRounds;
            answeredRounds = 0;
            unansweredRounds = 0;
        }

        if (answered == 0 && unanswered == 0)
        {
            return;
        }

        bool hears = transport.PeerHearsOurRtcp;
        if (answered > 0)
        {
            transport.ReportNackRound(retransmissionObserved: true, hears);
        }

        for (int i = 0; i < unanswered; i++)
        {
            transport.ReportNackRound(retransmissionObserved: false, hears);
        }
    }

    // Key frames ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Queues one picture loss indication for a receiver's media SSRCs, unless one of this receiver was queued within 200 ms or one RTT, when longer.
    /// FIR is never sent for a loss (RFC 5104 section 4.3.1.2).
    /// </summary>
    /// <param name="receiver">The receiver that needs the key frame.</param>
    /// <param name="ssrcs">Its media SSRCs.</param>
    /// <returns>True when an indication was queued.</returns>
    public bool RequestPictureLoss(RtpReceiver receiver, uint[] ssrcs)
    {
        bool sent;
        lock (gate)
        {
            if (disposed || ssrcs.Length == 0)
            {
                return false;
            }

            long now = time.GetTimestamp();
            KeyFrameRequestState? state = KeyFrameStateLocked(receiver, ssrcs);
            if (state is null || (state.PictureLossSentAt is { } last && now - last < RepeatTicks()))
            {
                return false;
            }

            sent = SendPictureLossLocked(state);
            if (sent)
            {
                state.PictureLossSentAt = now;
            }
        }

        return sent;
    }

    /// <summary>
    /// Starts a full intra request for a receiver's media SSRCs: a decoder refresh point (a new decoder, a switched stream, a joining
    /// receiver; RFC 5104 section 4.3.1.2). A new command takes the next sequence number of each target; a repetition keeps its number
    /// (section 4.3.1.1) and is sent no sooner than every 200 ms or one RTT.
    /// </summary>
    /// <param name="receiver">The receiver that needs the refresh point.</param>
    /// <param name="ssrcs">Its media SSRCs.</param>
    /// <returns>True when the request stands.</returns>
    public bool RequestFullIntra(RtpReceiver receiver, uint[] ssrcs)
    {
        lock (gate)
        {
            if (disposed || ssrcs.Length == 0)
            {
                return false;
            }

            long now = time.GetTimestamp();
            KeyFrameRequestState? state = KeyFrameStateLocked(receiver, ssrcs);
            if (state is null)
            {
                return false;
            }

            if (state.FullIntra && now < state.FullIntraNext)
            {
                return true;
            }

            bool repetition = state.FullIntra;
            if (!repetition)
            {
                state.FullIntra = true;
                state.FullIntraStarted = now;
                foreach (uint ssrc in state.Ssrcs)
                {
                    if (firSequences.Count < MaximumFirTargets || firSequences.ContainsKey(ssrc))
                    {
                        firSequences[ssrc] = (byte)(firSequences.GetValueOrDefault(ssrc) + 1);
                    }
                }
            }

            SendFullIntraLocked(state);
            state.FullIntraNext = now + RepeatTicks();
            ArmRepairLocked(now);
            return true;
        }
    }

    /// <summary>A decodable key frame arrived at the receiver: a standing full intra request ends.</summary>
    public void KeyFrameReceived(RtpReceiver receiver)
    {
        lock (gate)
        {
            foreach (KeyFrameRequestState state in keyFrames)
            {
                if (ReferenceEquals(state.Receiver, receiver))
                {
                    state.FullIntra = false;
                }
            }
        }
    }

    private long RepeatTicks()
    {
        TimeSpan interval = transport.RoundTrip;
        if (interval < KeyFrameRepeatInterval)
        {
            interval = KeyFrameRepeatInterval;
        }

        return (long)(interval.TotalSeconds * frequency);
    }

    private KeyFrameRequestState? KeyFrameStateLocked(RtpReceiver receiver, uint[] ssrcs)
    {
        foreach (KeyFrameRequestState existing in keyFrames)
        {
            if (ReferenceEquals(existing.Receiver, receiver))
            {
                existing.Ssrcs = ssrcs;
                return existing;
            }
        }

        if (keyFrames.Count >= MaximumKeyFrameStates)
        {
            return null;
        }

        var created = new KeyFrameRequestState(receiver, ssrcs);
        keyFrames.Add(created);
        return created;
    }

    private bool SendPictureLossLocked(KeyFrameRequestState state)
    {
        bool sent = false;
        uint reporter = transport.ReporterSsrc;
        foreach (uint ssrc in state.Ssrcs)
        {
            if (RtcpFeedbackPacketWriter.TryWritePictureLossIndication(
                    new RtcpPictureLossIndication { SenderSsrc = reporter, MediaSsrc = ssrc }, keyFrameScratch, out int length) == RtcpPacketStatus.Success &&
                TryEnqueueLocked(EarlyFeedbackClass.PictureLoss, keyFrameScratch.AsSpan(0, length), mergeIdentical: true))
            {
                state.Receiver.CountPictureLossSent();
                sent = true;
            }
        }

        return sent;
    }

    private void SendFullIntraLocked(KeyFrameRequestState state)
    {
        // RFC 5104 section 4.3.1.1: the common header's media source SSRC is 0 and each FCI entry names its target.
        int count = Math.Min(state.Ssrcs.Length, MaximumKeyFrameTargets);
        for (int i = 0; i < count; i++)
        {
            fullIntraEntries[i] = new RtcpFullIntraRequestEntry { Ssrc = state.Ssrcs[i], SequenceNumber = firSequences.GetValueOrDefault(state.Ssrcs[i]) };
        }

        var request = new RtcpFullIntraRequest { SenderSsrc = transport.ReporterSsrc, MediaSsrc = 0, Entries = fullIntraEntries.AsMemory(0, count) };
        if (RtcpFeedbackPacketWriter.TryWriteFullIntraRequest(request, keyFrameScratch, out int length) == RtcpPacketStatus.Success &&
            TryEnqueueLocked(EarlyFeedbackClass.FullIntra, keyFrameScratch.AsSpan(0, length), mergeIdentical: true))
        {
            state.Receiver.CountFullIntraSent();
        }
    }

    private readonly RtcpFullIntraRequestEntry[] fullIntraEntries = new RtcpFullIntraRequestEntry[MaximumKeyFrameTargets];

    // Timer --------------------------------------------------------------------------------------------------------

    /// <summary>Runs one repair step now, as the timer does when it fires: retries what is due and repeats standing full intra requests.</summary>
    internal void ServiceRepair()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            long now = time.GetTimestamp();
            nack.Service(now);
            ServiceKeyFramesLocked(now);
            ArmRepairLocked(now);
        }

        FlushRounds();
    }

    private void OnRepairTimer()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            repairDue = long.MaxValue;
            long now = time.GetTimestamp();
            nack.Service(now);
            ServiceKeyFramesLocked(now);
            ArmRepairLocked(now);
        }

        FlushRounds();
    }

    private void ServiceKeyFramesLocked(long now)
    {
        long lifetime = (long)(KeyFrameRequestLifetime.TotalSeconds * frequency);
        foreach (KeyFrameRequestState state in keyFrames)
        {
            if (state.FullIntra && now - state.FullIntraStarted >= lifetime)
            {
                state.FullIntra = false;
            }

            if (state.FullIntra && now >= state.FullIntraNext)
            {
                SendFullIntraLocked(state);
                state.FullIntraNext = now + RepeatTicks();
            }
        }
    }

    /// <summary>Arms the repair timer at the earliest NACK retry or key frame repetition.</summary>
    private void ArmRepairLocked(long now)
    {
        if (disposed || repairTimer is null)
        {
            return;
        }

        long due = nack.NextRetry(now);
        foreach (KeyFrameRequestState state in keyFrames)
        {
            if (state.FullIntra)
            {
                due = Math.Min(due, state.FullIntraNext);
            }
        }

        if (due == long.MaxValue)
        {
            if (repairDue != long.MaxValue)
            {
                repairDue = long.MaxValue;
                repairTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            return;
        }

        due = Math.Max(due, now + 1);
        if (due >= repairDue)
        {
            // Never later than it is set, as in ArmLocked.
            return;
        }

        repairDue = due;
        repairTimer.Change(TimeSpan.FromSeconds((due - now) / (double)frequency), Timeout.InfiniteTimeSpan);
    }
}
