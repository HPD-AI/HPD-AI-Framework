#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtcp.Twcc;

namespace HPD.Media.RtpTransport;

public sealed partial class RtpTransport
{
    /// <summary>The most observations one call to the sink carries; a larger report is delivered in several calls.</summary>
    internal const int MaximumObservationsPerCall = 16384;

    /// <summary>The longest a round-trip sample of one source stays current.</summary>
    internal static readonly TimeSpan RoundTripFreshness = TimeSpan.FromSeconds(10);

    /// <summary>The round trip used before any source gave one (design section 3.8).</summary>
    internal static readonly TimeSpan DefaultRoundTrip = TimeSpan.FromMilliseconds(100);

    private const long TwccRequestIntervalMilliseconds = 100;

    private readonly TransportSequencer sequencer = new();
    private readonly RtpBufferSlab feedbackSlab;
    private readonly RtpBufferSlab rtxSlab;
    private readonly RtpReceiveFeedback receiveFeedback;
    private readonly ReportHistory[] reportHistory = new ReportHistory[RtpTransportLimits.MaxOutboundContexts];
    private ICongestionFeedbackSink? congestionSink;
    private FeedbackObservation[] observations = [];
    private long feedbackSent;
    private long feedbackReceived;
    private long feedbackLate;
    private long reducedSizeFallbackCount;
    private bool haveFeedbackCount;
    private byte lastFeedbackCount;
    private bool haveTwccReference;
    private long twccReference64;
    private bool haveCcfbReference;
    private long ccfbReference;
    private long sampleSr;
    private long sampleSrAt;
    private long sampleIce;
    private long sampleIceAt;
    private long sampleXr;
    private long sampleXrAt;
    private long twccRequestedAt = long.MinValue;
    private long twccPacketsSinceRequest;

    private struct ReportHistory
    {
        public uint Ssrc;
        public bool Valid;
        public int CumulativeLost;
        public uint ExtendedHighest;
    }

    /// <summary>
    /// Gets or sets where the transport reports what the congestion controller needs (design sections 3.3 and 3.10): the transport's own
    /// <see cref="RtpCongestionSink"/> for its controller and breaker. A test sets its own to observe what the transport reports; the transport then keeps
    /// it, and its controller is no longer fed.
    /// </summary>
    internal ICongestionFeedbackSink? CongestionSink
    {
        get => Volatile.Read(ref congestionSink);
        set
        {
            Volatile.Write(ref sinkOverridden, true);
            Volatile.Write(ref congestionSink, value);
        }
    }

    private bool sinkOverridden;

    /// <summary>Gets the slab the RTX packets of the senders are built in (design section 10): a buffer rented on one thread and returned by the egress loop spills nothing to the collector.</summary>
    internal RtpBufferSlab RtxSlab => rtxSlab;

    /// <summary>Gets the sequencer.</summary>
    internal TransportSequencer Sequencer => sequencer;

    /// <summary>Gets the receive-feedback component.</summary>
    internal RtpReceiveFeedback ReceiveFeedback => receiveFeedback;

    /// <summary>Gets the RTCP account the scheduler and the receive-feedback component charge.</summary>
    internal RtpRtcpAccount RtcpAccount => scheduler.Account;

    /// <summary>Gets a value indicating whether any receiver may receive now.</summary>
    internal bool ReceivingMedia => Volatile.Read(ref anyReceiverCanReceive);

    /// <summary>Gets the feedback buffers made so far, for tests of the slab's size.</summary>
    internal int FeedbackBuffersCreated => feedbackSlab.Created;

    /// <summary>Gets the feedback buffers waiting for the egress loop now, for tests that wait for it.</summary>
    internal int FeedbackBuffersOutstanding => feedbackSlab.Outstanding;

    /// <summary>Gets the instruments of the transport's meter.</summary>
    internal RtpTransportMetrics Metrics => metrics;

    /// <summary>Counts one congestion feedback packet the receive-feedback component built, and records it on <c>hpd.rtp.feedback.sent</c> under its mechanism.</summary>
    internal void CountFeedbackSent(RtpFeedbackMechanism mechanism)
    {
        Interlocked.Increment(ref feedbackSent);
        metrics.FeedbackSent.Add(1, RtpTransportMetrics.FeedbackTag(mechanism));
    }

    /// <summary>Counts a REMB built.</summary>
    internal void CountRembSent()
    {
        Interlocked.Increment(ref feedbackSent);
        metrics.FeedbackSent.Add(1, RtpTransportMetrics.RembTag);
    }

    /// <summary>
    /// Raises the session bandwidth the RTCP account scales with to the controller's target rate (design section 3.8: the larger of the
    /// configured session bandwidth and the target); a lower value restores the configured one.
    /// </summary>
    /// <param name="bitsPerSecond">The target rate.</param>
    internal void SetRtcpTargetBitrate(long bitsPerSecond) => scheduler.Account.SetBandwidth(bitsPerSecond);

    /// <summary>
    /// Reports one NACK round for the delivery check of RFC 5506 section 4.2.1 (design section 3.8): whether a retransmission arrived for
    /// the requests. Three consecutive silent rounds, each followed by <see cref="OnPeerHeard"/>, end reduced-size RTCP for the session.
    /// </summary>
    /// <param name="retransmissionObserved">A retransmission arrived.</param>
    internal void ReportNackRound(bool retransmissionObserved) => scheduler.Account.ReportNackRound(retransmissionObserved, time.GetTimestamp());

    /// <summary>The peer reported on a sender report or an RRTR of ours that left <paramref name="age"/> ago.</summary>
    /// <param name="age">The age of our report.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    internal void OnPeerHeard(TimeSpan age, long now)
    {
        if (scheduler.Account.OnPeerHeard(now - (long)(age.TotalSeconds * time.TimestampFrequency)) &&
            Interlocked.Exchange(ref reducedSizeFallbackCount, 1) == 0)
        {
            RtpTransportLog.ReducedSizeFallback(logger);
        }
    }

    /// <summary>
    /// Gives the transport the round trip of the selected ICE pair (design section 3.8, R10). The datagram path does not expose it, so whoever owns the
    /// path and its ICE agent reports it, from the connectivity or consent checks of the selected pair, smoothed as it sees fit. The transport ranks its
    /// round-trip sources: first the sender-report round trip (RFC 3550 section 6.4.1) when it sends, then this ICE round trip, then RFC 3611 RRTR and DLRR
    /// on a receive-only leg, then a default of 100 ms. A report counts for 10 s after its last sample, and it also goes to the congestion controller.
    /// </summary>
    /// <param name="roundTrip">The measurement: positive and finite.</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or less, or not finite (<see cref="TimeSpan.MaxValue"/>).</exception>
    public void ReportIceRoundTrip(TimeSpan roundTrip)
    {
        if (roundTrip <= TimeSpan.Zero || roundTrip == TimeSpan.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(roundTrip), roundTrip, "The round trip must be positive and finite.");
        }

        Interlocked.Exchange(ref sampleIce, roundTrip.Ticks);
        Interlocked.Exchange(ref sampleIceAt, time.GetTimestamp());
        NoteRoundTrip();
        CongestionSink?.OnRoundTripTime(roundTrip);
    }

    /// <summary>
    /// Gets the round trip time the transport uses: the SR/RR measurement when it sends (RFC 3550 section 6.4.1), else the ICE check of the
    /// selected pair, else RFC 3611 RRTR and DLRR on a receive-only leg, else 100 ms (design section 3.8). A source counts for 10 s after its
    /// last sample.
    /// </summary>
    internal TimeSpan RoundTrip => RankedRoundTrip(time.GetTimestamp(), out _);

    /// <summary>The ranked round trip at <paramref name="now"/> and its source: 0 for SR/RR, 1 for ICE, 2 for XR, 3 for the default.</summary>
    private TimeSpan RankedRoundTrip(long now, out int source)
    {
        TimeSpan value;
        if (Fresh(Volatile.Read(ref sampleSr), Volatile.Read(ref sampleSrAt), now, out value))
        {
            source = 0;
        }
        else if (Fresh(Volatile.Read(ref sampleIce), Volatile.Read(ref sampleIceAt), now, out value))
        {
            source = 1;
        }
        else if (Fresh(Volatile.Read(ref sampleXr), Volatile.Read(ref sampleXrAt), now, out value))
        {
            source = 2;
        }
        else
        {
            source = 3;
            value = DefaultRoundTrip;
        }

        return value;
    }

    /// <summary>
    /// Records <c>hpd.rtp.rtt</c> when the ranked round trip, or its source, differs from the last one recorded (design section 10). Called after a sample
    /// is stored and from the process timer, which sees a source's 10 s freshness run out. It takes a leaf lock for the comparison and records outside it.
    /// </summary>
    private void NoteRoundTrip()
    {
        TimeSpan value = RankedRoundTrip(time.GetTimestamp(), out int source);
        lock (roundTripGate)
        {
            if (haveRecordedRoundTrip && recordedRoundTripTicks == value.Ticks && recordedRoundTripSource == source)
            {
                return;
            }

            haveRecordedRoundTrip = true;
            recordedRoundTripTicks = value.Ticks;
            recordedRoundTripSource = source;
        }

        metrics.RoundTrip.Record(value.TotalMilliseconds, RtpTransportMetrics.RttSourceTag(source));
    }

    private readonly object roundTripGate = new();
    private bool haveRecordedRoundTrip;
    private long recordedRoundTripTicks;
    private int recordedRoundTripSource;

    /// <summary>
    /// Gets the round trip time of the freshest measurement (SR/RR, the ICE check, or RFC 3611), or zero when nothing was measured for 10 s: the circuit
    /// breaker's congestion check uses it only when it is real, never the 100 ms default.
    /// </summary>
    internal TimeSpan MeasuredRoundTrip
    {
        get
        {
            long now = time.GetTimestamp();
            if (Fresh(Volatile.Read(ref sampleSr), Volatile.Read(ref sampleSrAt), now, out TimeSpan value) ||
                Fresh(Volatile.Read(ref sampleIce), Volatile.Read(ref sampleIceAt), now, out value) ||
                Fresh(Volatile.Read(ref sampleXr), Volatile.Read(ref sampleXrAt), now, out value))
            {
                return value;
            }

            return TimeSpan.Zero;
        }
    }

    private bool Fresh(long sample, long at, long now, out TimeSpan value)
    {
        value = TimeSpan.FromTicks(sample);
        return sample > 0 && time.GetElapsedTime(at, now) <= RoundTripFreshness;
    }

    // Feedback in -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Applies the reception report blocks of a sender report or a receiver report (RFC 3550 section 6.4): to the sender they are about, and
    /// to the congestion sink as a block and a round trip each, and as one loss summary of the report. Under the receive gate.
    /// </summary>
    private void ApplyReportBlocks(ReadOnlySpan<RtcpReceptionReportBlock> reports, long now, bool fromSenderReport)
    {
        ICongestionFeedbackSink? sink = CongestionSink;
        long lostInReport = 0;
        long expectedInReport = 0;
        foreach (RtcpReceptionReportBlock block in reports)
        {
            if (FindStream(block.Ssrc, out bool aboutRtx) is not { } stream)
            {
                continue;
            }

            TimeSpan? rtt = scheduler.RoundTripTime(block);
            if (aboutRtx)
            {
                stream.OnRtxReportBlock();
            }
            else
            {
                // The sender's own report is about its media stream; a block about its RTX stream reaches the controller below, never this.
                stream.OnReportBlock(block, rtt);
            }
            if (rtt is { } measured)
            {
                Interlocked.Exchange(ref sampleSr, measured.Ticks);
                Interlocked.Exchange(ref sampleSrAt, now);
                NoteRoundTrip();
                OnPeerHeard(measured + TimeSpan.FromSeconds(block.DelaySinceLastSenderReport / 65536.0), now);
            }

            if (sink is null)
            {
                continue;
            }

            sink.OnReportBlock(new ReportBlockObservation
            {
                ReceiveTicks = now,
                Ssrc = block.Ssrc,
                FractionLost = block.FractionLost,
                CumulativeLost = block.CumulativePacketsLost,
                ExtendedHighestSequence = block.ExtendedHighestSequenceNumberReceived,
                RoundTripTime = rtt ?? TimeSpan.Zero,
                BlocksInReport = reports.Length,
                FromSenderReport = fromSenderReport
            });
            if (rtt is { } sample && sample > TimeSpan.Zero)
            {
                sink.OnRoundTripTime(sample);
            }

            if (TakeLossSummary(block, out int lost, out int expected))
            {
                lostInReport += lost;
                expectedInReport += expected;
            }
        }

        if (sink is not null && expectedInReport > 0)
        {
            // The streams share the path, so the loss is that of them all. By stream, chance in the smallest would cut the rate of the call.
            sink.OnLossReport(new LossObservation
            {
                ReceiveTicks = now,
                LostPackets = (int)Math.Min(lostInReport, int.MaxValue),
                ExpectedPackets = (int)Math.Min(expectedInReport, int.MaxValue)
            });
        }
    }

    /// <summary>The loss since the previous block about the same SSRC: the first block only sets the baseline.</summary>
    private bool TakeLossSummary(in RtcpReceptionReportBlock block, out int lost, out int expected)
    {
        lost = 0;
        expected = 0;
        int free = -1;
        for (int i = 0; i < reportHistory.Length; i++)
        {
            ref ReportHistory entry = ref reportHistory[i];
            if (!entry.Valid)
            {
                free = free < 0 ? i : free;
                continue;
            }

            if (entry.Ssrc != block.Ssrc)
            {
                continue;
            }

            int expectedDelta = unchecked((int)(block.ExtendedHighestSequenceNumberReceived - entry.ExtendedHighest));
            int lostDelta = block.CumulativePacketsLost - entry.CumulativeLost;
            entry.CumulativeLost = block.CumulativePacketsLost;
            entry.ExtendedHighest = block.ExtendedHighestSequenceNumberReceived;
            if (expectedDelta <= 0)
            {
                return false;
            }

            expected = expectedDelta;
            lost = Math.Clamp(lostDelta, 0, expectedDelta);
            return true;
        }

        if (free >= 0)
        {
            reportHistory[free] = new ReportHistory { Ssrc = block.Ssrc, Valid = true, CumulativeLost = block.CumulativePacketsLost, ExtendedHighest = block.ExtendedHighestSequenceNumberReceived };
        }

        return false;
    }

    /// <summary>
    /// Applies a generic NACK by iterating its feedback control information (RFC 4585 section 6.2.1), in batches the repair reader takes,
    /// so a packet of any size is read (code review I-09).
    /// </summary>
    private bool ApplyNack(ReadOnlySpan<byte> packet, long now)
    {
        if (RtcpFeedbackPacketReader.TryReadGenericNack(packet, out _, out uint mediaSsrc, out RtcpNackEntryEnumerator entries) != RtcpPacketStatus.Success)
        {
            return false;
        }

        // RFC 4588 section 6.3: a NACK is for the original stream only; one that names an RTX SSRC is no request.
        RtpSendStream? sender = FindMediaStream(mediaSsrc);
        if (sender is not null)
        {
            metrics.NackReceived.Add(1);
        }

        bool firstBatch = true;
        int filled = 0;
        while (entries.MoveNext())
        {
            nackEntries[filled++] = entries.Current;
            if (filled == nackEntries.Length)
            {
                sender?.OnNack(new RtcpNackPacket { SenderSsrc = 0, MediaSsrc = mediaSsrc, Entries = nackEntries.AsMemory(0, filled) }, now, firstBatch);
                firstBatch = false;
                filled = 0;
            }
        }

        if (filled > 0 || firstBatch)
        {
            sender?.OnNack(new RtcpNackPacket { SenderSsrc = 0, MediaSsrc = mediaSsrc, Entries = nackEntries.AsMemory(0, filled) }, now, firstBatch);
        }

        return true;
    }

    /// <summary>
    /// Applies a transport-cc feedback packet (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1): its statuses become
    /// observations with the sender's extended sequence numbers and the receiver's arrival times, handed to the sink. Under the receive gate.
    /// </summary>
    private bool ApplyTransportCcFeedback(ReadOnlySpan<byte> packet, long now)
    {
        if (RtcpTwccPacketReader.TryRead(packet, out RtcpTwccFeedbackView view) != RtcpPacketStatus.Success ||
            view.PacketStatusCount > MaximumObservationsPerCall)
        {
            return false;
        }

        long baseSequence = sequencer.Extend(view.BaseSequenceNumber);
        if (baseSequence < 0)
        {
            return false;
        }

        EnsureObservations(view.PacketStatusCount);
        long reference = ExtendTwccReference(view.SignedReferenceTime64Milliseconds);
        long units = reference * 256;
        int count = 0;
        foreach (RtcpTwccPacketStatus status in view)
        {
            bool received = status.Symbol != RtcpTwccPacketStatusSymbol.NotReceived;
            if (received)
            {
                units += status.Delta250Microseconds;
            }

            observations[count] = new FeedbackObservation
            {
                TransportSequence = baseSequence + count,
                Received = received,
                ArrivalTicks = received ? ScaleToTicks(units, 4000) : 0
            };
            count++;
        }

        NoteFeedbackCount(view.FeedbackPacketCount);
        Interlocked.Increment(ref feedbackReceived);
        CongestionSink?.OnCongestionFeedback(observations.AsSpan(0, count), ObservationMatching.TransportSequence, now);
        return true;
    }

    /// <summary>Extends the signed 24-bit reference time in 64 ms steps against the previous one, so that arrival times keep one origin across the wrap.</summary>
    private long ExtendTwccReference(int signed24)
    {
        if (!haveTwccReference)
        {
            haveTwccReference = true;
            twccReference64 = signed24;
            return twccReference64;
        }

        int difference = ((signed24 - (int)twccReference64) << 8) >> 8;
        twccReference64 += difference;
        return twccReference64;
    }

    /// <summary>The 8-bit feedback packet count increments by one per packet: a count at or below the newest means the packet came late (draft section 3.1).</summary>
    private void NoteFeedbackCount(byte count)
    {
        if (haveFeedbackCount)
        {
            int step = (sbyte)(byte)(count - lastFeedbackCount);
            if (step <= 0)
            {
                Interlocked.Increment(ref feedbackLate);
                return;
            }
        }

        haveFeedbackCount = true;
        lastFeedbackCount = count;
    }

    private long ScaleToTicks(long units, long perSecond)
    {
        // units / perSecond seconds, in ticks, exactly floored and without overflow.
        long frequency = time.TimestampFrequency;
        return ((units / perSecond) * frequency) + (((units % perSecond) * frequency) / perSecond);
    }

    private void EnsureObservations(int needed)
    {
        if (observations.Length >= needed)
        {
            return;
        }

        int size = Math.Max(512, observations.Length);
        while (size < needed)
        {
            size *= 2;
        }

        observations = new FeedbackObservation[Math.Min(size, MaximumObservationsPerCall)];
    }

    /// <summary>
    /// Applies an RFC 8888 congestion control feedback report: each report block's metrics become observations named by SSRC and RTP
    /// sequence number, with arrival times from the report timestamp and the arrival time offsets.
    /// </summary>
    private bool ApplyCongestionControlFeedback(ReadOnlySpan<byte> packet, long now)
    {
        if (RtcpCongestionControlFeedbackReader.TryParse(packet, out RtcpCongestionControlFeedbackView view) != RtcpPacketStatus.Success)
        {
            return false;
        }

        long reportUnits = ExtendCcfbReference(view.ReportTimestamp);
        long reportTicks = ScaleToTicks(reportUnits, 65536);
        EnsureObservations(512);
        int count = 0;
        ICongestionFeedbackSink? sink = CongestionSink;
        foreach (RtcpCongestionControlBlockView block in view)
        {
            for (int i = 0; i < block.MetricCount; i++)
            {
                RtcpCongestionControlMetric metric = block.GetMetric(i);
                long arrival = 0;
                if (metric.Received)
                {
                    // The offset is before the report timestamp, in 1/1024 s; the unavailable value stands for "at the timestamp or later".
                    arrival = metric.IsUnavailable ? reportTicks : reportTicks - ScaleToTicks(metric.ArrivalTimeOffset, 1024);
                }

                if (count == observations.Length)
                {
                    if (observations.Length < MaximumObservationsPerCall)
                    {
                        Array.Resize(ref observations, Math.Min(observations.Length * 2, MaximumObservationsPerCall));
                    }
                    else
                    {
                        sink?.OnCongestionFeedback(observations.AsSpan(0, count), ObservationMatching.SsrcAndRtpSequence, now);
                        count = 0;
                    }
                }

                observations[count++] = new FeedbackObservation
                {
                    Ssrc = block.Ssrc,
                    RtpSequence = (ushort)(block.BeginSequence + i),
                    Received = metric.Received,
                    ArrivalTicks = arrival
                };
            }
        }

        Interlocked.Increment(ref feedbackReceived);
        if (count > 0)
        {
            sink?.OnCongestionFeedback(observations.AsSpan(0, count), ObservationMatching.SsrcAndRtpSequence, now);
        }

        return true;
    }

    private long ExtendCcfbReference(uint middle32)
    {
        if (!haveCcfbReference)
        {
            haveCcfbReference = true;
            ccfbReference = middle32;
            return ccfbReference;
        }

        int difference = unchecked((int)(middle32 - (uint)ccfbReference));
        ccfbReference += difference;
        return ccfbReference;
    }

    /// <summary>
    /// Applies a REMB (draft-alvestrand-rmcat-remb-03 section 2.2): when it passes every parse rule and names a stream we send, each such
    /// sender counts it, and, when <c>goog-remb</c> is negotiated for sending, its bitrate is the remote limit for the controller.
    /// A packet that fails a rule, or names none of our streams, is not a REMB for us.
    /// </summary>
    private bool ApplyRemb(ReadOnlySpan<byte> packet, long now)
    {
        if (RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(packet, rembSsrcs, out RtcpReceiverEstimatedMaximumBitrate remb) != RtcpPacketStatus.Success)
        {
            return false;
        }

        bool ours = false;
        foreach (uint ssrc in remb.Ssrcs.Span)
        {
            if (FindStream(ssrc) is { } sender)
            {
                sender.OnRemb();
                ours = true;
            }
        }

        if (ours && Feedback.ReceiverEstimatedMaximumBitrateCap)
        {
            CongestionSink?.OnRemoteBitrateLimit((long)Math.Min(remb.BitrateBitsPerSecond, long.MaxValue));
        }

        return ours;
    }

    /// <summary>Applies an XR packet (RFC 3611): the peer's RRTR and the DLRR that answers ours.</summary>
    private void ApplyExtendedReport(ReadOnlySpan<byte> packet, long now)
    {
        if (RtcpExtendedReportReader.TryParse(packet, xrSubBlocks, out RtcpExtendedReport report) != RtcpPacketStatus.Success)
        {
            Interlocked.Increment(ref unknownRtcp);
            return;
        }

        uint nowMiddle = (uint)(RtpRtcpScheduler.ToNtp(scheduler.Now) >> 16);
        if (receiveFeedback.OnExtendedReport(report, now, nowMiddle, out TimeSpan roundTrip, out TimeSpan age) && roundTrip > TimeSpan.Zero)
        {
            OnPeerHeard(age, now);
            Interlocked.Exchange(ref sampleXr, roundTrip.Ticks);
            Interlocked.Exchange(ref sampleXrAt, now);
            NoteRoundTrip();
            CongestionSink?.OnRoundTripTime(roundTrip);
        }
    }

    // Sequencer values ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the transport values of one new packet (design section 3.1): the transport-wide sequence number, when the packet has one (not -1) and the extension
    /// is negotiated for sending, with the <c>transport-wide-cc-02</c> request about every 100 ms when that is the only mechanism and we
    /// consume its feedback (design section 3.9), and the absolute send time.
    /// </summary>
    private RtpTransportValues StampTransportValues(in RtpTransportValues original, RtpHeaderExtensionMap map, long sequence, long sendTicks)
    {
        RtpTransportValues values = original;
        RtpHeaderExtensionKind? kind = map.TransportSequenceKind;
        if (sequence >= 0 && kind is { } sequenceKind && map.CanSend(sequenceKind))
        {
            ushort request = 0;
            if (sequenceKind == RtpHeaderExtensionKind.TransportSequenceNumberV2 && Feedback.ConsumeCongestionFeedback)
            {
                twccPacketsSinceRequest++;
                if (twccRequestedAt == long.MinValue || time.GetElapsedTime(twccRequestedAt, sendTicks).TotalMilliseconds >= TwccRequestIntervalMilliseconds)
                {
                    request = (ushort)Math.Min(twccPacketsSinceRequest, 0x7FFF);
                    twccPacketsSinceRequest = 0;
                    twccRequestedAt = sendTicks;
                }
            }

            values = values with
            {
                HasTransportSequence = true,
                TransportSequence = (ushort)sequence,
                FeedbackRequestCount = request,
                FeedbackRequestWithTiming = request != 0
            };
        }

        if (map.CanSend(RtpHeaderExtensionKind.AbsoluteSendTime))
        {
            values = values with { HasAbsoluteSendTime = true, AbsoluteSendTime = AbsoluteSendTimeOf(sendTicks) };
        }

        return values;
    }

    /// <summary>The 24-bit 6.18 fixed-point absolute send time of the abs-send-time extension: the NTP time modulo 64 s, in 1/2^18 s.</summary>
    private uint AbsoluteSendTimeOf(long sendTicks)
    {
        DateTimeOffset wall = scheduler.WallClockAt(sendTicks);
        return (uint)((RtpRtcpScheduler.ToNtp(wall) >> 14) & 0x00FF_FFFF);
    }
}
