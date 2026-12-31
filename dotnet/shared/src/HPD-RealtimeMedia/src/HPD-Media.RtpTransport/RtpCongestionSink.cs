#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The transport's side of the congestion controller and the circuit breaker (design sections 3.3, 3.10 and 4.5): it maps what the transport
/// observes to the types of <c>HPD.Media.Congestion</c> and hands them over. It holds no lock of its own: the controller's and the breaker's leaf locks
/// are the only ones taken, and nothing is called while they are held, so every member may be called under the transport's receive gate or from the
/// egress loop.
/// </summary>
/// <remarks>
/// The observations of a feedback report are copied into one buffer the sink owns, which grows in steps (an allocation only at growth); the receive
/// gate serializes the calls that use it.
/// </remarks>
internal sealed class RtpCongestionSink : ICongestionFeedbackSink
{
    private readonly CongestionController controller;
    private readonly RtcpCircuitBreaker? breaker;
    private readonly RtpTransport transport;
    private PacketObservation[] scratch = [];

    public RtpCongestionSink(RtpTransport transport, CongestionController controller, RtcpCircuitBreaker? breaker)
    {
        this.transport = transport;
        this.controller = controller;
        this.breaker = breaker;
    }

    /// <summary>Gets the controller this sink feeds.</summary>
    public CongestionController Controller => controller;

    public void OnPacketSent(in SentPacket packet)
    {
        if (packet.TransportSequence < 0)
        {
            controller.OnUnreportedPacketSent(packet.SendTicks, packet.SizeBytes);
        }
        else
        {
            controller.OnPacketSent(new SentPacketInfo
            {
                TransportSequence = packet.TransportSequence,
                Ssrc = packet.Ssrc,
                RtpSequence = packet.RtpSequence,
                SendTicks = packet.SendTicks,
                SizeBytes = packet.SizeBytes,
                Class = (CongestionPacketClass)(byte)packet.Class,
                ProbeClusterId = packet.ProbeClusterId
            });
        }

        breaker?.OnPacketSent(packet.SendTicks, packet.Ssrc, packet.SizeBytes, packet.StartsFrame);
    }

    public void OnPacketNotSent(long transportSequence) => controller.OnPacketNotSent(transportSequence);

    public void OnCongestionFeedback(ReadOnlySpan<FeedbackObservation> observations, ObservationMatching matching, long feedbackTicks)
    {
        _ = matching; // the controller was made for the transport's mechanism, which names how packets are matched
        if (scratch.Length < observations.Length)
        {
            int size = Math.Max(512, scratch.Length);
            while (size < observations.Length)
            {
                size *= 2;
            }

            scratch = new PacketObservation[size];
        }

        for (int i = 0; i < observations.Length; i++)
        {
            ref readonly FeedbackObservation source = ref observations[i];
            scratch[i] = new PacketObservation
            {
                TransportSequence = source.TransportSequence,
                Ssrc = source.Ssrc,
                RtpSequence = source.RtpSequence,
                Received = source.Received,
                ArrivalTicks = source.ArrivalTicks
            };
        }

        controller.OnTransportFeedback(scratch.AsSpan(0, observations.Length), feedbackTicks);
        if (breaker is not null)
        {
            // What the feedback says of the path confirms or ends what the breaker concludes from the reports (design section 4.5).
            CongestionState path = controller.State;
            breaker.OnTransportFeedback(feedbackTicks, path.FeedbackLossFraction, path.FeedbackRoundTripTime);
        }
    }

    public void OnLossReport(in LossObservation report) =>
        controller.OnLossReport(new LossReport { ReceiveTicks = report.ReceiveTicks, LostPackets = report.LostPackets, ExpectedPackets = report.ExpectedPackets });

    public void OnReportBlock(in ReportBlockObservation block)
    {
        if (breaker is null)
        {
            return;
        }

        // The breaker's congestion check needs a round trip time (with none it never trips). The block's own measurement is the best; without one the
        // transport's ranked round trip stands in: SR/RR, then the ICE check, then RFC 3611, then 100 ms (design section 3.8, R10).
        TimeSpan roundTrip = block.RoundTripTime > TimeSpan.Zero ? block.RoundTripTime : transport.RoundTrip;
        CircuitBreakerVerdict verdict = breaker.OnReportBlock(new HPD.Media.Congestion.ReportBlockObservation
        {
            ReceiveTicks = block.ReceiveTicks,
            Ssrc = block.Ssrc,
            FractionLost = block.FractionLost,
            ExtendedHighestSequence = block.ExtendedHighestSequence,
            RoundTripTime = roundTrip,
            BlocksInReport = block.BlocksInReport,
            FromSenderReport = block.FromSenderReport
        });
        if (verdict.Action != CircuitBreakerAction.None)
        {
            transport.HandleBreakerVerdict(verdict);
        }
    }

    public void OnRemoteBitrateLimit(long bitsPerSecond) => controller.OnRemoteBitrateLimit(bitsPerSecond);

    public void OnRoundTripTime(TimeSpan roundTrip) => controller.OnRoundTripTime(roundTrip);

    public void OnRtcpReceived(long ticks, int sizeBytes) => breaker?.OnRtcpReceived(ticks, sizeBytes);
}
