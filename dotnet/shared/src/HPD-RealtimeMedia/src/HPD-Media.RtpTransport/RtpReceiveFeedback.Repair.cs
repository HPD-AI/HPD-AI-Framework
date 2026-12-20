#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The repair half of the receive-feedback component (design sections 3.4 and 3.7): the NACK trackers of the remote media SSRCs, and the
/// standing key frame requests. Everything here runs under <c>feedbackGate</c>, written from <c>receiveGate</c> and read by the repair timer
/// with <c>feedbackGate</c> alone.
/// </summary>
internal sealed partial class RtpReceiveFeedback
{
    /// <summary>The most media SSRCs the component tracks for NACK: the transport's source limit.</summary>
    private const int MaximumTrackers = RtpTransportLimits.MaxRemoteSources;

    /// <summary>The most standing key frame requests: one per receiver.</summary>
    private const int MaximumKeyFrameStates = RtpTransportLimits.MaxSendersAndReceivers;

    /// <summary>The most target SSRCs of FIR sequence numbers kept.</summary>
    private const int MaximumFirTargets = 64;

    private sealed class KeyFrameRequestState(RtpReceiver receiver, uint[] ssrcs)
    {
        public RtpReceiver Receiver { get; } = receiver;

        public uint[] Ssrcs { get; set; } = ssrcs;

        public bool PictureLoss { get; set; }

        public bool FullIntra { get; set; }

        public long PictureLossStarted { get; set; }

        public long PictureLossNext { get; set; }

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
                return trackers.Count;
            }
        }
    }

    /// <summary>The numbers missing now for one SSRC, for tests.</summary>
    internal int MissingCount(uint ssrc)
    {
        lock (gate)
        {
            return trackers.TryGetValue(ssrc, out RtpNackTracker? tracker) ? tracker.MissingCount : 0;
        }
    }

    /// <summary>Whether a picture loss indication or a full intra request stands for the receiver, for tests.</summary>
    internal (bool PictureLoss, bool FullIntra) StandingKeyFrameRequests(RtpReceiver receiver)
    {
        lock (gate)
        {
            foreach (KeyFrameRequestState state in keyFrames)
            {
                if (ReferenceEquals(state.Receiver, receiver))
                {
                    return (state.PictureLoss, state.FullIntra);
                }
            }

            return (false, false);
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

            if (!trackers.TryGetValue(ssrc, out RtpNackTracker? tracker))
            {
                if (trackers.Count >= MaximumTrackers)
                {
                    return;
                }

                tracker = new RtpNackTracker(ssrc, receiver) { RtxSsrc = transport.RtxSsrcOfLocked(ssrc) };      // called from the receive path, under the receive gate
                trackers[ssrc] = tracker;
            }

            NackArrival arrival = tracker.OnPacket(sequenceNumber, now);
            if (arrival.Overflow)
            {
                receiver.RaiseKeyFrameNeeded(RtpKeyFrameReason.RepairOverflow);
            }

            if (arrival.Kind == NackArrivalKind.Recovered && arrival.WasRequested)
            {
                answeredRounds++;
            }

            if (arrival.Kind == NackArrivalKind.Advanced)
            {
                ServiceNacksLocked(now);
            }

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
            if (disposed || !trackers.TryGetValue(ssrc, out RtpNackTracker? tracker))
            {
                return false;
            }

            NackArrival arrival = tracker.OnPacket(originalSequenceNumber, now);
            duplicate = arrival.Kind == NackArrivalKind.Duplicate;
            if (arrival.Overflow)
            {
                tracker.Receiver.RaiseKeyFrameNeeded(RtpKeyFrameReason.RepairOverflow);
            }

            if (arrival.Kind == NackArrivalKind.Recovered && arrival.WasRequested)
            {
                answeredRounds++;
            }

            if (arrival.Kind == NackArrivalKind.Advanced)
            {
                ServiceNacksLocked(now);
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
        int found = 0;
        lock (gate)
        {
            foreach (RtpNackTracker tracker in trackers.Values)
            {
                if (tracker.RtxSsrc == 0 &&
                    (section is null || ReferenceEquals(tracker.Receiver, section)) &&
                    tracker.HasOutstandingRequest(originalSequenceNumber) &&
                    found < matches.Length)
                {
                    matches[found++] = tracker.Ssrc;
                }
            }
        }

        return found;
    }

    /// <summary>Tells the component which RTX SSRC repairs a media SSRC: its requests no longer wait on an unresolved association.</summary>
    public void SetRtxAssociation(uint mediaSsrc, uint rtxSsrc)
    {
        lock (gate)
        {
            if (trackers.TryGetValue(mediaSsrc, out RtpNackTracker? tracker))
            {
                tracker.RtxSsrc = rtxSsrc;
            }
        }
    }

    /// <summary>A BYE named an SSRC (RFC 4588 section 5.3: stop requesting retransmissions for it); an RTX SSRC that left leaves its media stream unassociated.</summary>
    public void OnBye(uint ssrc)
    {
        lock (gate)
        {
            trackers.Remove(ssrc);
            foreach (RtpNackTracker tracker in trackers.Values)
            {
                if (tracker.RtxSsrc == ssrc)
                {
                    tracker.RtxSsrc = 0;
                }
            }
        }
    }

    /// <summary>Forgets a receiver's trackers and standing requests: it was removed.</summary>
    public void RemoveReceiver(RtpReceiver receiver)
    {
        lock (gate)
        {
            List<uint>? gone = null;
            foreach (RtpNackTracker tracker in trackers.Values)
            {
                if (ReferenceEquals(tracker.Receiver, receiver))
                {
                    (gone ??= []).Add(tracker.Ssrc);
                }
            }

            if (gone is not null)
            {
                foreach (uint ssrc in gone)
                {
                    trackers.Remove(ssrc);
                }
            }

            keyFrames.RemoveAll(state => ReferenceEquals(state.Receiver, receiver));
        }
    }

    private long RetryTicks()
    {
        TimeSpan interval = transport.RoundTrip;
        if (interval < MinimumNackRetryInterval)
        {
            interval = MinimumNackRetryInterval;
        }

        return (long)(interval.TotalSeconds * frequency);
    }

    /// <summary>Requests what is due now, per tracker (design section 3.4): sorted lists of the numbers, as FCI entries in packets that fit an early compound.</summary>
    private void ServiceNacksLocked(long now)
    {
        if (trackers.Count == 0)
        {
            return;
        }

        long retry = RetryTicks();
        foreach (RtpNackTracker tracker in trackers.Values)
        {
            if (tracker.MissingCount == 0)
            {
                continue;
            }

            long horizon = (long)(tracker.Receiver.RepairHorizon.TotalSeconds * frequency);
            int due = tracker.CollectDue(now, retry, horizon, requestScratch, slotScratch, out bool retried, out _);
            if (due == 0)
            {
                continue;
            }

            due = DropAmbiguousLocked(tracker, due);
            if (due == 0)
            {
                continue;
            }

            if (SendNacksLocked(tracker, due, now) && retried)
            {
                // A number requested before is requested again: its earlier round got no answer (RFC 5506 section 4.2.1's delivery check).
                unansweredRounds++;
            }
        }
    }

    /// <summary>
    /// RFC 4588 section 5.3: before an RTX stream is associated with its original, the receiver must not have two outstanding requests for one
    /// sequence number in two original streams. A number that another stream of the section still has outstanding waits.
    /// </summary>
    private int DropAmbiguousLocked(RtpNackTracker tracker, int count)
    {
        if (tracker.RtxSsrc != 0 || !tracker.Receiver.RtxNegotiated || trackers.Count < 2)
        {
            return count;
        }

        int kept = 0;
        for (int i = 0; i < count; i++)
        {
            bool clash = false;
            foreach (RtpNackTracker other in trackers.Values)
            {
                if (!ReferenceEquals(other, tracker) && other.RtxSsrc == 0 && ReferenceEquals(other.Receiver, tracker.Receiver) &&
                    other.HasOutstandingRequest(requestScratch[i].SequenceNumber))
                {
                    clash = true;
                    break;
                }
            }

            if (!clash)
            {
                requestScratch[kept] = requestScratch[i];
                slotScratch[kept] = slotScratch[i];
                kept++;
            }
        }

        return kept;
    }

    /// <summary>Builds the generic NACKs of the due requests and queues them for the next early slot; marks what was queued.</summary>
    /// <returns>True when at least one packet was queued.</returns>
    private bool SendNacksLocked(RtpNackTracker tracker, int count, long now)
    {
        if (RtpRepairRequestWriter.TryWriteNackEntries(tracker.Ssrc, requestScratch.AsSpan(0, count), entryScratch, out int entries) != RtpRepairStatus.Success)
        {
            return false;
        }

        uint reporter = transport.ReporterSsrc;
        bool any = false;
        int next = 0;
        for (int start = 0; start < entries; start += MaximumEntriesPerNack)
        {
            int take = Math.Min(MaximumEntriesPerNack, entries - start);
            int first = next;
            for (int e = start; e < start + take; e++)
            {
                while (next < count && entryScratch[e].Contains(requestScratch[next].SequenceNumber))
                {
                    next++;
                }
            }

            var nack = new RtcpNackPacket { SenderSsrc = reporter, MediaSsrc = tracker.Ssrc, Entries = entryScratch.AsMemory(start, take) };
            if (RtcpFeedbackPacketWriter.TryWriteGenericNack(nack, nackScratch, out int length) != RtcpPacketStatus.Success ||
                !TryEnqueueLocked(EarlyFeedbackClass.Nack, nackScratch.AsSpan(0, length), mergeIdentical: true))
            {
                continue;
            }

            tracker.MarkRequested(slotScratch.AsSpan(first, next - first), now);
            tracker.Receiver.CountNackSent(next - first);
            transport.Metrics.NackSent.Add(1);
            any = true;
        }

        return any;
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
    /// Starts or refreshes a picture loss indication for a receiver's media SSRCs and repeats it every 200 ms (or one RTT, when longer) while it
    /// stands (design section 3.7). FIR is never sent for a loss (RFC 5104 section 4.3.1.2).
    /// </summary>
    /// <param name="receiver">The receiver that needs the key frame.</param>
    /// <param name="ssrcs">Its media SSRCs.</param>
    /// <returns>True when the request stands (sent now, or already standing and repeated by the timer).</returns>
    public bool RequestPictureLoss(RtpReceiver receiver, uint[] ssrcs)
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

            if (state.PictureLoss && now < state.PictureLossNext)
            {
                return true;
            }

            if (!state.PictureLoss)
            {
                state.PictureLoss = true;
                state.PictureLossStarted = now;
            }

            SendPictureLossLocked(state);
            state.PictureLossNext = now + RepeatTicks();
            ArmRepairLocked(now);
            return true;
        }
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

    /// <summary>A decodable key frame arrived at the receiver: the standing requests end.</summary>
    public void KeyFrameReceived(RtpReceiver receiver)
    {
        lock (gate)
        {
            keyFrames.RemoveAll(state => ReferenceEquals(state.Receiver, receiver));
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

    private void SendPictureLossLocked(KeyFrameRequestState state)
    {
        uint reporter = transport.ReporterSsrc;
        foreach (uint ssrc in state.Ssrcs)
        {
            if (RtcpFeedbackPacketWriter.TryWritePictureLossIndication(
                    new RtcpPictureLossIndication { SenderSsrc = reporter, MediaSsrc = ssrc }, keyFrameScratch, out int length) == RtcpPacketStatus.Success &&
                TryEnqueueLocked(EarlyFeedbackClass.PictureLoss, keyFrameScratch.AsSpan(0, length), mergeIdentical: true))
            {
                state.Receiver.CountPictureLossSent();
            }
        }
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

    /// <summary>Runs one repair step now, as the timer does when it fires: retries what is due and repeats standing key frame requests.</summary>
    internal void ServiceRepair()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            long now = time.GetTimestamp();
            ServiceNacksLocked(now);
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
            ServiceNacksLocked(now);
            ServiceKeyFramesLocked(now);
            ArmRepairLocked(now);
        }

        FlushRounds();
    }

    private void ServiceKeyFramesLocked(long now)
    {
        long lifetime = (long)(KeyFrameRequestLifetime.TotalSeconds * frequency);
        for (int i = keyFrames.Count - 1; i >= 0; i--)
        {
            KeyFrameRequestState state = keyFrames[i];
            if (state.PictureLoss && now - state.PictureLossStarted >= lifetime)
            {
                state.PictureLoss = false;
            }

            if (state.FullIntra && now - state.FullIntraStarted >= lifetime)
            {
                state.FullIntra = false;
            }

            if (state.PictureLoss && now >= state.PictureLossNext)
            {
                SendPictureLossLocked(state);
                state.PictureLossNext = now + RepeatTicks();
            }

            if (state.FullIntra && now >= state.FullIntraNext)
            {
                SendFullIntraLocked(state);
                state.FullIntraNext = now + RepeatTicks();
            }

            if (!state.PictureLoss && !state.FullIntra)
            {
                keyFrames.RemoveAt(i);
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

        long due = long.MaxValue;
        if (trackers.Count > 0)
        {
            long retry = RetryTicks();
            long unsentRetry = frequency / 100;
            foreach (RtpNackTracker tracker in trackers.Values)
            {
                if (tracker.MissingCount > 0)
                {
                    due = Math.Min(due, tracker.NextDue(retry, now + unsentRetry));
                }
            }
        }

        foreach (KeyFrameRequestState state in keyFrames)
        {
            if (state.PictureLoss)
            {
                due = Math.Min(due, state.PictureLossNext);
            }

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
        if (due == repairDue)
        {
            return;
        }

        repairDue = due;
        repairTimer.Change(TimeSpan.FromSeconds((due - now) / (double)frequency), Timeout.InfiniteTimeSpan);
    }
}
