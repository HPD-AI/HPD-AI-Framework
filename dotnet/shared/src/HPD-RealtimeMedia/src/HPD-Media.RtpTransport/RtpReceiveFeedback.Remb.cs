#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.RtpTransport;

internal sealed partial class RtpReceiveFeedback
{
    /// <summary>The most media SSRCs a REMB names.</summary>
    private const int MaximumRembStreams = 16;

    /// <summary>
    /// REMB (draft-alvestrand-rmcat-remb-03) from the receive-side estimate (V-S6 group video design section 5): it takes the packets that
    /// carry an absolute send time and no transport-wide sequence number, and says what <see cref="RembPolicy"/> decides to say, naming the
    /// media SSRCs of the codecs that negotiated <c>goog-remb</c>. A stream that is silent while another is heard is left out. When all are
    /// silent they stay named: a server that stopped the video still probes the path with packets on the repair stream, and starts the video
    /// again only on what is said about them, while it ignores an empty list.
    /// </summary>
    private sealed class RtpRembGenerator(RtpReceiveFeedback owner) : IRtpFeedbackGenerator
    {
        // As long as the estimator keeps its groups.
        private const long StreamTimeoutUs = 2_000_000;

        private readonly RembPolicy policy = new();
        private readonly uint[] ssrcs = new uint[MaximumRembStreams];
        private readonly long[] heard = new long[MaximumRembStreams];
        private ReceiveSideEstimator? estimator;
        private int streams;
        private bool due;

        public long? Estimate => estimator?.Estimate;

        public bool IsLimited => policy.IsLimited;

        public bool Urgent => due && streams > 0;

        public void OnRtp(in RtpFeedbackArrival arrival)
        {
            // Each packet chooses its feedback: with a transport-wide sequence number it is the sender's to judge.
            if (!arrival.HasAbsoluteSendTime || arrival.HasTransportSequence)
            {
                return;
            }

            long now = owner.Microseconds(arrival.ArrivalTicks);
            estimator ??= new ReceiveSideEstimator();
            if (arrival.RembStream)
            {
                Heard(arrival.Ssrc, now);
                policy.OnMedia(now);
            }

            estimator.OnPacket(arrival.AbsoluteSendTime, now, arrival.WireSize, arrival.IsProbe);
            due = policy.Update(estimator, now);
        }

        public long SlotDue(long now)
        {
            long next = policy.NextDueMicroseconds;
            if (streams == 0 || next == long.MaxValue)
            {
                return long.MaxValue;
            }

            long wait = next - owner.Microseconds(now);
            return wait <= 0 ? now : now + owner.Ticks(wait);
        }

        public bool Prepare(long now)
        {
            if (estimator is null)
            {
                return false;
            }

            long time = owner.Microseconds(now);
            Expire(time);
            long roundTrip = owner.transport.RoundTrip.Ticks / TimeSpan.TicksPerMicrosecond;
            if (roundTrip > 0)
            {
                estimator.SetRoundTrip(roundTrip);
            }

            due = policy.Update(estimator, time);
            return Urgent;
        }

        public int Write(Span<byte> destination, long now, out bool more)
        {
            more = false;
            if (!Urgent)
            {
                return 0;
            }

            var remb = new RtcpReceiverEstimatedMaximumBitrate
            {
                SenderSsrc = owner.transport.ReporterSsrc,
                MediaSsrc = 0,
                BitrateBitsPerSecond = (ulong)policy.Value,
                Ssrcs = ssrcs.AsMemory(0, streams)
            };
            if (RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(remb, destination, out int written) != RtcpPacketStatus.Success)
            {
                more = true;
                return 0;
            }

            policy.Sent(owner.Microseconds(now));
            due = false;
            owner.transport.CountRembSent();
            return written;
        }

        public void Completed(long now)
        {
        }

        public void Reset()
        {
            estimator?.Reset();
            policy.Reset();
            streams = 0;
            due = false;
        }

        private void Heard(uint ssrc, long now)
        {
            for (int i = 0; i < streams; i++)
            {
                if (ssrcs[i] == ssrc)
                {
                    heard[i] = now;
                    return;
                }
            }

            if (streams == MaximumRembStreams)
            {
                Expire(now);
                if (streams == MaximumRembStreams)
                {
                    return;
                }
            }

            ssrcs[streams] = ssrc;
            heard[streams++] = now;
        }

        // Forgets the streams that are silent while another is not.
        private void Expire(long now)
        {
            bool any = false;
            for (int i = 0; i < streams; i++)
            {
                any |= now - heard[i] < StreamTimeoutUs;
            }

            if (!any)
            {
                return;
            }

            int kept = 0;
            for (int i = 0; i < streams; i++)
            {
                if (now - heard[i] < StreamTimeoutUs)
                {
                    ssrcs[kept] = ssrcs[i];
                    heard[kept++] = heard[i];
                }
            }

            streams = kept;
        }

        // A stream that ended is not named again.
        public void OnBye(uint ssrc)
        {
            for (int i = 0; i < streams; i++)
            {
                if (ssrcs[i] == ssrc)
                {
                    streams--;
                    ssrcs[i] = ssrcs[streams];
                    heard[i] = heard[streams];
                    return;
                }
            }
        }
    }

    private long Ticks(long microseconds) => ((microseconds / 1_000_000) * frequency) + (((microseconds % 1_000_000) * frequency) / 1_000_000);
}
