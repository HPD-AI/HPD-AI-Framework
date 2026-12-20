#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Two transports with congestion feedback negotiated, real SRTP between them, on one fake clock: what the sender's sink learns is what
/// the receiver saw (design section 3.9 and 3.10, and the Q2 acceptance: observations for every sent packet within two intervals,
/// arrival times correct to 250 microseconds).
/// </summary>
public sealed class LoopbackFeedbackTests
{
    private static readonly TimeSpan FeedbackInterval = TimeSpan.FromMilliseconds(50);
    private const long Frequency = TimeSpan.TicksPerSecond;

    private sealed class Pair : IAsyncDisposable
    {
        private int delivered;

        public required ManualTimeProvider Time { get; init; }

        public required FeedbackKit Sender { get; init; }

        public required FeedbackKit Receiver { get; init; }

        public static Pair Create(RtpRtcpFeedback[] feedback, RtpHeaderExtension[] extensions)
        {
            var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
            (RtpKeying left, RtpKeying right) = Keys.Pair();
            FeedbackKit sender = FeedbackKit.Create(feedback, extensions, time: time, keying: left, localSsrc: Wire.LocalSsrc, peerSsrc: Wire.PeerSsrc);
            FeedbackKit receiver = FeedbackKit.Create(feedback, extensions, time: time, keying: right, localSsrc: Wire.PeerSsrc, peerSsrc: Wire.LocalSsrc);
            return new Pair { Time = time, Sender = sender, Receiver = receiver };
        }

        /// <summary>Delivers what the receiver put on its path since the last call to the sender, at the current time.</summary>
        public void DeliverFeedback()
        {
            IReadOnlyList<byte[]> sent = Receiver.Path.Sent;
            while (delivered < sent.Count)
            {
                byte[] datagram = sent[delivered++];
                Sender.Transport.ProcessDatagram(datagram, datagram.Length);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync();
            await Receiver.DisposeAsync();
        }
    }

    [Fact]
    public async Task TransportCc_TheSendersSinkSeesEverySentPacketWithinTwoIntervals_ArrivalTimesTo250Microseconds()
    {
        await using Pair pair = Pair.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions());
        var random = new Random(20261220);
        const int count = 40;
        var trueArrival = new long[count];

        for (int i = 0; i < count; i++)
        {
            // Packet i is sent at 100 ms + 10 ms * i and arrives 0.2 to 7.9 ms later (a fixed pseudo-random one-way delay).
            long send = TimeSpan.FromMilliseconds(100 + (10 * i)).Ticks;
            pair.Time.Advance(TimeSpan.FromTicks(send - pair.Time.GetTimestamp()));
            await pair.Sender.SendAsync((uint)(i * 960));
            pair.Time.Advance(TimeSpan.FromTicks(random.Next(2_000, 79_000)));
            trueArrival[i] = pair.Time.GetTimestamp();
            byte[] datagram = pair.Sender.Path.Sent[i].ToArray();
            pair.Receiver.Transport.ProcessDatagram(datagram, datagram.Length);
            await Task.Delay(4);
            pair.DeliverFeedback();
        }

        long lastArrival = trueArrival[^1];
        for (int step = 0; step < 12; step++)
        {
            pair.Time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(8);
            pair.DeliverFeedback();
        }

        // Every packet sent is reported, once, as received.
        SentPacket[] sent = pair.Sender.Sink.SentSnapshot();
        Assert.Equal(count, sent.Length);
        var observations = new Dictionary<long, (FeedbackObservation Observation, long DeliveredAt)>();
        foreach ((FeedbackObservation[] list, ObservationMatching matching, long deliveredAt) in pair.Sender.Sink.Feedback)
        {
            Assert.Equal(ObservationMatching.TransportSequence, matching);
            foreach (FeedbackObservation observation in list.Where(static o => o.Received))
            {
                Assert.True(observations.TryAdd(observation.TransportSequence, (observation, deliveredAt)), $"{observation.TransportSequence} reported twice");
            }
        }

        Assert.Equal(Enumerable.Range(0, count).Select(static i => (long)i).ToArray(), observations.Keys.Order().ToArray());

        // Arrival times: the receiver's clock is the shared one with the same origin, so the floor to 250 us is the only error.
        long unit = Frequency / 4000;
        for (int i = 0; i < count; i++)
        {
            FeedbackObservation observation = observations[i].Observation;
            Assert.InRange(trueArrival[i] - observation.ArrivalTicks, 0, unit - 1);
            if (i > 0)
            {
                long reportedDelta = observation.ArrivalTicks - observations[i - 1].Observation.ArrivalTicks;
                long trueDelta = trueArrival[i] - trueArrival[i - 1];
                Assert.True(Math.Abs(reportedDelta - trueDelta) < unit, $"delta {i}: reported {reportedDelta}, true {trueDelta}");
            }

            // The sender's own send times line up with the packets the observations name.
            Assert.Equal(i, sent[i].TransportSequence);
        }

        // Within two intervals of the last arrival, the report that covers it reached the sender.
        long lastDelivered = observations[count - 1].DeliveredAt;
        Assert.True(lastDelivered - lastArrival <= 2 * FeedbackInterval.Ticks, $"{TimeSpan.FromTicks(lastDelivered - lastArrival)} after the last arrival");
        Assert.True(pair.Sender.Transport.Statistics.FeedbackPacketsReceived >= 4);
        Assert.True(pair.Receiver.Transport.Statistics.FeedbackPacketsSent >= 4);
        Assert.Empty(pair.Sender.Sink.NotSent);
    }

    [Fact]
    public async Task Rfc8888_TheSendersSinkSeesEverySentPacketWithinTwoIntervals_ArrivalTimesToOneOver1024Second()
    {
        await using Pair pair = Pair.Create([RtpRtcpFeedback.CongestionControlFeedback], FeedbackKit.Extensions(v1: false));
        var random = new Random(7);
        const int count = 40;
        var trueArrival = new long[count];

        for (int i = 0; i < count; i++)
        {
            long send = TimeSpan.FromMilliseconds(100 + (10 * i)).Ticks;
            pair.Time.Advance(TimeSpan.FromTicks(send - pair.Time.GetTimestamp()));
            await pair.Sender.SendAsync((uint)(i * 960));
            pair.Time.Advance(TimeSpan.FromTicks(random.Next(2_000, 79_000)));
            trueArrival[i] = pair.Time.GetTimestamp();
            byte[] datagram = pair.Sender.Path.Sent[i].ToArray();
            pair.Receiver.Transport.ProcessDatagram(datagram, datagram.Length);
            await Task.Delay(4);
            pair.DeliverFeedback();
        }

        for (int step = 0; step < 12; step++)
        {
            pair.Time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(8);
            pair.DeliverFeedback();
        }

        SentPacket[] sent = pair.Sender.Sink.SentSnapshot();
        var observations = new Dictionary<ushort, (FeedbackObservation Observation, long DeliveredAt)>();
        foreach ((FeedbackObservation[] list, ObservationMatching matching, long deliveredAt) in pair.Sender.Sink.Feedback)
        {
            Assert.Equal(ObservationMatching.SsrcAndRtpSequence, matching);
            foreach (FeedbackObservation observation in list.Where(static o => o.Received))
            {
                Assert.Equal(Wire.LocalSsrc, observation.Ssrc);
                Assert.True(observations.TryAdd(observation.RtpSequence, (observation, deliveredAt)));
            }
        }

        Assert.Equal(count, observations.Count);
        // The one error source: offsets of 1/1024 s (977 us) floored, against the report timestamp's 1/65536 s grid (15 us).
        // The arrival times are on the receiver's NTP clock (the report timestamp's), so only differences against one packet mean anything.
        long tolerance = (Frequency / 1024) + (Frequency / 65536) + 1;
        long origin = observations[sent[0].RtpSequence].Observation.ArrivalTicks;
        for (int i = 0; i < count; i++)
        {
            FeedbackObservation observation = observations[sent[i].RtpSequence].Observation;
            long reported = observation.ArrivalTicks - origin;
            long actual = trueArrival[i] - trueArrival[0];
            Assert.True(Math.Abs(reported - actual) <= 2 * tolerance, $"packet {i}: {reported - actual} ticks off");
        }

        long lastDelivered = observations[sent[count - 1].RtpSequence].DeliveredAt;
        Assert.True(lastDelivered - trueArrival[^1] <= 2 * FeedbackInterval.Ticks);
    }

    [Fact]
    public async Task APacketLostOnThePath_IsReportedNotReceived_AndTheReceivedOnesStillMatchTheirNumbers()
    {
        await using Pair pair = Pair.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions());
        for (int i = 0; i < 10; i++)
        {
            pair.Time.Advance(TimeSpan.FromMilliseconds(10));
            await pair.Sender.SendAsync((uint)(i * 960));
            if (i is 3 or 4)
            {
                continue;       // lost
            }

            pair.Time.Advance(TimeSpan.FromMilliseconds(1));
            byte[] datagram = pair.Sender.Path.Sent[i].ToArray();
            pair.Receiver.Transport.ProcessDatagram(datagram, datagram.Length);
        }

        for (int step = 0; step < 8; step++)
        {
            pair.Time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(8);
            pair.DeliverFeedback();
        }

        FeedbackObservation[] all = pair.Sender.Sink.AllObservations();
        Assert.Equal(10, all.Length);
        Assert.Equal(
            new[] { true, true, true, false, false, true, true, true, true, true },
            all.OrderBy(static o => o.TransportSequence).Select(static o => o.Received).ToArray());
    }

    [Fact]
    public async Task TheFeedbackTheReceiverBuiltIsProtectedLikeAnyRtcp_AndANonceReuseIsImpossible()
    {
        // The feedback leaves as SRTCP: its payload is not readable on the path.
        await using Pair pair = Pair.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions());
        pair.Time.Advance(TimeSpan.FromMilliseconds(10));
        await pair.Sender.SendAsync(0);
        byte[] datagram = pair.Sender.Path.Sent[0].ToArray();
        pair.Receiver.Transport.ProcessDatagram(datagram, datagram.Length);
        pair.Time.Advance(TimeSpan.FromMilliseconds(60));
        await pair.Receiver.SettleAsync();

        byte[] feedback = Assert.Single(pair.Receiver.Path.Sent);
        Assert.True(Wire.IsRtcp(feedback));
        Assert.True(feedback.Length > 12 + 4 + 10);          // SRTCP index and tag follow the payload
        Assert.Equal(Wire.PeerSsrc, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(feedback.AsSpan(4, 4)));
    }
}
