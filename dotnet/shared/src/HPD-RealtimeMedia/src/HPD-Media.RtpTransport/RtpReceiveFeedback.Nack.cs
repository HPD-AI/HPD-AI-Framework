#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

internal sealed partial class RtpReceiveFeedback
{
    /// <summary>
    /// The generic NACK loop (design section 3.4): a tracker per remote media SSRC. Its requests are queued as packets for the early slot,
    /// ahead of what the feedback generators write, and it is retried on the repair timer. It learns of arrivals after routing, which says
    /// which receiver takes them, so it is no <see cref="IRtpFeedbackGenerator"/>. Everything here runs under the component's lock.
    /// </summary>
    private sealed class RtpNackGenerator(RtpReceiveFeedback owner)
    {
        private readonly Dictionary<uint, RtpNackTracker> trackers = [];
        private readonly RtpRepairRequest[] requestScratch = new RtpRepairRequest[RtpNackTracker.MaximumListSize];
        private readonly int[] slotScratch = new int[RtpNackTracker.MaximumListSize];
        private readonly RtcpNackEntry[] entryScratch = new RtcpNackEntry[RtpNackTracker.MaximumListSize];
        private readonly byte[] nackScratch = new byte[12 + (MaximumEntriesPerNack * 4)];

        public int TrackerCount => trackers.Count;

        public void Reset() => trackers.Clear();

        public int MissingCount(uint ssrc) => trackers.TryGetValue(ssrc, out RtpNackTracker? tracker) ? tracker.MissingCount : 0;

        /// <summary>
        /// Whether the number was asked for on the stream that <paramref name="rtxSsrc"/> repairs; where no stream is known to be the one, on
        /// any stream whose repair stream is not known.
        /// </summary>
        public bool IsRequested(uint rtxSsrc, ushort originalSequenceNumber)
        {
            bool unassociated = false;
            foreach (RtpNackTracker tracker in trackers.Values)
            {
                if (tracker.RtxSsrc == rtxSsrc)
                {
                    return tracker.WasRequested(originalSequenceNumber);
                }

                unassociated |= tracker.RtxSsrc == 0 && tracker.WasRequested(originalSequenceNumber);
            }

            return unassociated;
        }

        public void StopRepairBefore(RtpReceiver receiver, uint ssrc, ushort sequenceNumber)
        {
            if (trackers.TryGetValue(ssrc, out RtpNackTracker? tracker) && ReferenceEquals(tracker.Receiver, receiver))
            {
                tracker.RemoveBefore(sequenceNumber);
            }
        }

        public void SetRtxAssociation(uint mediaSsrc, uint rtxSsrc)
        {
            if (trackers.TryGetValue(mediaSsrc, out RtpNackTracker? tracker))
            {
                tracker.RtxSsrc = rtxSsrc;
            }
        }

        public void OnBye(uint ssrc)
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

        public void RemoveReceiver(RtpReceiver receiver)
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
        }

        public void OnMediaPacket(uint ssrc, ushort sequenceNumber, long now, RtpReceiver receiver)
        {
            if (!trackers.TryGetValue(ssrc, out RtpNackTracker? tracker))
            {
                if (trackers.Count >= MaximumTrackers)
                {
                    return;
                }

                tracker = new RtpNackTracker(ssrc, receiver) { RtxSsrc = owner.transport.RtxSsrcOfLocked(ssrc) };      // called from the receive path, under the receive gate
                trackers[ssrc] = tracker;
            }

            NackArrival arrival = tracker.OnPacket(sequenceNumber, now);
            Took(tracker, arrival, now);
        }

        public bool OnRecoveredPacket(uint ssrc, ushort originalSequenceNumber, long now, out bool duplicate)
        {
            duplicate = false;
            if (!trackers.TryGetValue(ssrc, out RtpNackTracker? tracker))
            {
                return false;
            }

            NackArrival arrival = tracker.OnPacket(originalSequenceNumber, now);
            duplicate = arrival.Kind == NackArrivalKind.Duplicate;
            Took(tracker, arrival, now);
            return true;
        }

        private void Took(RtpNackTracker tracker, in NackArrival arrival, long now)
        {
            if (arrival.Overflow)
            {
                tracker.Receiver.RaiseKeyFrameNeeded(RtpKeyFrameReason.RepairOverflow);
            }

            if (arrival.Kind == NackArrivalKind.Recovered && arrival.WasRequested)
            {
                owner.answeredRounds++;
            }

            if (arrival.Kind == NackArrivalKind.Advanced)
            {
                Service(now);
            }
        }

        /// <summary>The earliest retry of a tracker, or <see cref="long.MaxValue"/>.</summary>
        public long NextRetry(long now)
        {
            long due = long.MaxValue;
            if (trackers.Count > 0)
            {
                long retry = RetryTicks();
                long unsentRetry = owner.frequency / 100;
                foreach (RtpNackTracker tracker in trackers.Values)
                {
                    if (tracker.MissingCount > 0)
                    {
                        due = Math.Min(due, tracker.NextDue(retry, now + unsentRetry));
                    }
                }
            }

            return due;
        }

        public int FindOutstanding(ushort originalSequenceNumber, RtpReceiver? section, Span<uint> matches)
        {
            int found = 0;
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

            return found;
        }

        private long RetryTicks()
        {
            TimeSpan interval = owner.transport.RoundTrip;
            if (interval < MinimumNackRetryInterval)
            {
                interval = MinimumNackRetryInterval;
            }

            return (long)(interval.TotalSeconds * owner.frequency);
        }

        /// <summary>Requests what is due now, per tracker (design section 3.4): sorted lists of the numbers, as FCI entries in packets that fit an early compound.</summary>
        public void Service(long now)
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

                long horizon = (long)(tracker.Receiver.RepairHorizon.TotalSeconds * owner.frequency);
                int due = tracker.CollectDue(now, retry, horizon, requestScratch, slotScratch, out bool retried, out _);
                if (due == 0)
                {
                    continue;
                }

                due = DropAmbiguous(tracker, due);
                if (due == 0)
                {
                    continue;
                }

                if (Send(tracker, due, now) && retried)
                {
                    // A number requested before is requested again: its earlier round got no answer (RFC 5506 section 4.2.1's delivery check).
                    owner.unansweredRounds++;
                }
            }
        }

        /// <summary>
        /// RFC 4588 section 5.3: before an RTX stream is associated with its original, the receiver must not have two outstanding requests for one
        /// sequence number in two original streams. A number that another stream of the section still has outstanding waits.
        /// </summary>
        private int DropAmbiguous(RtpNackTracker tracker, int count)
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
        private bool Send(RtpNackTracker tracker, int count, long now)
        {
            if (RtpRepairRequestWriter.TryWriteNackEntries(tracker.Ssrc, requestScratch.AsSpan(0, count), entryScratch, out int entries) != RtpRepairStatus.Success)
            {
                return false;
            }

            uint reporter = owner.transport.ReporterSsrc;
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
                    !owner.TryEnqueueLocked(EarlyFeedbackClass.Nack, nackScratch.AsSpan(0, length), mergeIdentical: true))
                {
                    continue;
                }

                tracker.MarkRequested(slotScratch.AsSpan(first, next - first), now);
                tracker.Receiver.CountNackSent(next - first);
                owner.transport.Metrics.NackSent.Add(1);
                any = true;
            }

            return any;
        }
    }
}
