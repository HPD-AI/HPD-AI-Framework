#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtcp.Twcc;

namespace HPD.Media.RtpTransport;

/// <summary>The two congestion feedback generators that report arrivals: transport-cc and RFC 8888.</summary>
internal sealed partial class RtpReceiveFeedback
{
    /// <summary>
    /// What both share: the periodic build (design section 3.9), whose interval follows the received rate, and the counts of arrivals
    /// that were not new.
    /// </summary>
    private abstract class RtpArrivalReportGenerator(RtpReceiveFeedback owner) : IRtpFeedbackGenerator
    {
        private long periodicNext;

        protected RtpReceiveFeedback Feedback => owner;

        public long Duplicates { get; private set; }

        public long TooOld { get; private set; }

        public virtual bool Urgent => false;

        protected virtual bool Periodic => true;

        protected virtual bool Requested => false;

        public abstract int PendingArrivals { get; }

        public abstract void OnRtp(in RtpFeedbackArrival arrival);

        public abstract int Write(Span<byte> destination, long now, out bool more);

        public long SlotDue(long now)
        {
            if (Requested)
            {
                return now;
            }

            return Periodic && periodicNext != 0 && PendingArrivals > 0 ? periodicNext : long.MaxValue;
        }

        public bool Prepare(long now)
        {
            bool due = Periodic && periodicNext != 0 && now >= periodicNext;
            bool report = (Requested || due) && PendingArrivals > 0;
            if (due && !report)
            {
                periodicNext = now + owner.IntervalTicksLocked();
            }

            reporting = report;
            return report;
        }

        private bool reporting;

        protected bool Reporting => reporting;

        public virtual void Completed(long now)
        {
            if (reporting)
            {
                reporting = false;
                periodicNext = now + owner.IntervalTicksLocked();
            }
        }

        public virtual void Reset()
        {
            periodicNext = 0;
            reporting = false;
        }

        protected void Recorded(ArrivalRecordResult result, long arrivalTicks)
        {
            if (result == ArrivalRecordResult.Duplicate)
            {
                Duplicates++;
            }
            else if (result == ArrivalRecordResult.TooOld)
            {
                TooOld++;
            }

            if (periodicNext == 0)
            {
                periodicNext = arrivalTicks + owner.IntervalTicksLocked();
            }
        }
    }

    /// <summary>Transport-cc feedback (draft-holmer-rmcat-transport-wide-cc-extensions-01) and its <c>-02</c> request form.</summary>
    private sealed class RtpTransportCcGenerator(RtpReceiveFeedback owner) : RtpArrivalReportGenerator(owner)
    {
        private readonly byte[] scratch = new byte[MaximumFeedbackPacketBytes];
        private RtpArrivalRing? record;
        private bool v2;
        private int requestCount;
        private bool requestPending;
        private uint lastMediaSsrc;
        private byte feedbackCount;

        private RtpReceiveFeedback owner => Feedback;

        public bool PeriodicStopped { get; private set; }

        public override bool Urgent => requestPending;

        protected override bool Periodic => !PeriodicStopped;

        protected override bool Requested => requestPending;

        public override int PendingArrivals => record?.UnreportedCount ?? 0;

        public void SetRequestForm(bool requestForm)
        {
            if (v2 != requestForm)
            {
                PeriodicStopped = false;
            }

            v2 = requestForm;
        }

        public long ArrivalOf(ushort transportSequence)
        {
            if (record is not { IsEmpty: false } ring)
            {
                return -1;
            }

            long ext = ring.Highest + (short)(ushort)(transportSequence - (ushort)ring.Highest);
            return ring.IsReceived(ext) ? ring.TicksOf(ext) : -1;
        }

        public override void OnRtp(in RtpFeedbackArrival arrival)
        {
            // A packet without the number takes the send-time path (REMB), when the negotiation has one.
            if (!arrival.HasTransportSequence)
            {
                return;
            }

            lastMediaSsrc = arrival.Ssrc;
            record ??= new RtpArrivalRing(RingCapacity);
            ArrivalRecordResult result = record.Record(arrival.TransportSequence, arrival.ArrivalTicks, owner.windowTicks);
            if (arrival.FeedbackRequestCount > 0 && v2)
            {
                // transport-wide-cc-02: the request is the sender asking for feedback now; periodic feedback ends for the session.
                PeriodicStopped = true;
                requestPending = true;
                requestCount = arrival.FeedbackRequestCount;
            }

            Recorded(result, arrival.ArrivalTicks);
        }

        public override int Write(Span<byte> destination, long now, out bool more)
        {
            more = false;
            if (!Reporting)
            {
                return 0;
            }

            int written = WriteReports(destination);
            more = PendingArrivals > 0;
            return written;
        }

        public override void Completed(long now)
        {
            if (Reporting)
            {
                requestPending = false;
            }

            base.Completed(now);
        }

        public override void Reset()
        {
            base.Reset();
            record?.Clear();
            requestPending = false;
            lastMediaSsrc = 0;
        }

        private int WriteReports(Span<byte> destination)
        {
            RtpArrivalRing? ring = record;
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

                long firstUnits = owner.ToUnits(ring.TicksOf(first));
                long referenceUnits = (firstUnits >> 8) << 8;
                Span<byte> packet = destination.Slice(total, Math.Min(destination.Length - total, MaximumFeedbackPacketBytes));
                if (RtcpTwccFeedbackWriter.TryBegin(
                        packet,
                        scratch,
                        owner.transport.ReporterSsrc,
                        lastMediaSsrc != 0 ? lastMediaSsrc : owner.transport.ReporterSsrc,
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
                        long units = owner.ToUnits(ring.TicksOf(ext));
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
                owner.congestionPackets++;
                owner.transport.CountFeedbackSent(v2 ? RtpFeedbackMechanism.TransportCcV2 : RtpFeedbackMechanism.TransportCc);
            }

            return total;
        }
    }

    /// <summary>RTP congestion control feedback (RFC 8888): a report per SSRC by RTP sequence number.</summary>
    private sealed class RtpCcfbGenerator(RtpReceiveFeedback owner) : RtpArrivalReportGenerator(owner)
    {
        private readonly RtpArrivalRing[] rings = new RtpArrivalRing[MaximumTrackedSsrcs];
        private readonly uint[] ssrcs = new uint[MaximumTrackedSsrcs];
        private RtcpCongestionControlMetric[]? metricScratch;
        private int ringCount;

        private RtpReceiveFeedback owner => Feedback;

        public override int PendingArrivals
        {
            get
            {
                int pending = 0;
                for (int i = 0; i < ringCount; i++)
                {
                    pending += rings[i].UnreportedCount;
                }

                return pending;
            }
        }

        public override void OnRtp(in RtpFeedbackArrival arrival)
        {
            RtpArrivalRing? ring = RingFor(arrival.Ssrc);
            if (ring is null)
            {
                return;
            }

            Recorded(ring.Record(arrival.SequenceNumber, arrival.ArrivalTicks, owner.windowTicks), arrival.ArrivalTicks);
        }

        public override int Write(Span<byte> destination, long now, out bool more)
        {
            more = false;
            if (!Reporting)
            {
                return 0;
            }

            int written = WriteReport(destination, now);
            more = PendingArrivals > 0;
            return written;
        }

        public override void Reset()
        {
            base.Reset();
            for (int i = 0; i < ringCount; i++)
            {
                rings[i].Clear();
            }
        }

        private RtpArrivalRing? RingFor(uint ssrc)
        {
            for (int i = 0; i < ringCount; i++)
            {
                if (ssrcs[i] == ssrc)
                {
                    return rings[i];
                }
            }

            if (ringCount == MaximumTrackedSsrcs)
            {
                return null;
            }

            ssrcs[ringCount] = ssrc;
            return rings[ringCount++] ??= new RtpArrivalRing(RingCapacity);
        }

        private int WriteReport(Span<byte> destination, long now)
        {
            metricScratch ??= new RtcpCongestionControlMetric[RtcpCongestionControlFeedbackReader.MaximumMetricsPerBlock];
            if (RtcpCongestionControlFeedbackWriter.TryBegin(destination, owner.transport.ReporterSsrc, out RtcpCongestionControlFeedbackWriter writer) != RtcpPacketStatus.Success)
            {
                return 0;
            }

            uint reportTimestamp = (uint)(RtpRtcpScheduler.ToNtp(owner.transport.Rtcp.Now) >> 16);
            for (int index = 0; index < ringCount; index++)
            {
                RtpArrivalRing ring = rings[index];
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

                if (writer.TryAddBlock(ssrcs[index], (ushort)from, metricScratch.AsSpan(0, take)) != RtcpPacketStatus.Success)
                {
                    break;
                }

                ring.MarkReported(from, from + take);
            }

            if (writer.BlockCount == 0 || writer.TryFinish(reportTimestamp, out int written) != RtcpPacketStatus.Success)
            {
                return 0;
            }

            owner.congestionPackets++;
            owner.transport.CountFeedbackSent(RtpFeedbackMechanism.CongestionControlFeedback);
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

            long offset = owner.Scale(age, 1024);
            return RtcpCongestionControlMetric.ReceivedPacket(offset > 8189 ? RtcpCongestionControlMetric.OverRangeOffset : (int)offset);
        }
    }

    private long ToUnits(long ticks)
    {
        // 250 microsecond units since the component started: exact floor, without overflow at any tick rate.
        long elapsed = Math.Max(0, ticks - epoch);
        return Scale(elapsed, 4000);
    }
}
