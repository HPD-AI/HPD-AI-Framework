#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtcp.Twcc;
using HPD.Media.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The one RTCP account (design section 3.8): RFC 4585 section 3.5.2 early feedback on the AVPF timer, the priority of repair requests,
/// and the RFC 5506 rules for reduced-size packets, with the delivery-failure fallback.
/// </summary>
public sealed class RtcpAccountTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static RtpRtcpTiming Timing(int bandwidth = 1_000_000) =>
        new(new RtpRtcpOptions { Interval = TimeSpan.FromSeconds(5), SessionBandwidth = bandwidth }, Frequency, static () => 0.5, initialAverageSize: 128);

    private static double Seconds(long ticks) => ticks / (double)Frequency;

    // The AVPF interval of a receiver alone with one remote sender: n = members - senders = 1, c = avg / (75% of the RTCP bandwidth).
    private static double ExpectedTrr(double averageSize, long sessionBandwidth) => averageSize / (sessionBandwidth * 0.05 / 8 * 0.75);

    [Fact]
    public void TheAvpfTimer_StartsAtTheCalculatedIntervalWithAMinimumOfZero()
    {
        // RFC 4585 section 3.5.1: Tmin is 0 for a point-to-point session, so the interval is the bandwidth's, not 2.5 s.
        RtpRtcpTiming timing = Timing();

        timing.Start(0);

        Assert.Equal(ExpectedTrr(128, 1_000_000), Seconds(timing.EarlyNextDue), 6);
        Assert.Equal(timing.EarlyNextDue, timing.EarlyInterval);
        Assert.True(timing.AllowEarly(0));
    }

    [Fact]
    public void AnEarlyPacket_ClearsAllowEarly_MovesTnToTpPlusTwoTrr_AndTpToThePreviousTn()
    {
        // RFC 4585 section 3.5.2 step 6.
        RtpRtcpTiming timing = Timing();
        timing.Start(0);
        long trr = timing.EarlyInterval;
        long firstTn = timing.EarlyNextDue;

        timing.OnEarlySent(trr / 4, 100);

        Assert.False(timing.AllowEarly(trr / 4));
        Assert.Equal(2 * trr, timing.EarlyNextDue);               // tn = tp (0) + 2 * T_rr
        (long tp, long tn, bool allow) = timing.EarlyState;
        Assert.Equal(firstTn, tp);                                  // tp = the previous tn
        Assert.Equal(2 * trr, tn);
        Assert.False(allow);
    }

    [Fact]
    public void AllowEarlyIsSetAgainAtTheNewTn_AndNotBefore()
    {
        RtpRtcpTiming timing = Timing();
        timing.Start(0);
        long trr = timing.EarlyInterval;
        timing.OnEarlySent(trr / 4, 100);

        Assert.False(timing.AllowEarly((2 * trr) - 1));
        Assert.True(timing.AllowEarly(2 * trr));
    }

    [Fact]
    public void AnEarlyPacketIsAlwaysFollowedByAGapOfAtLeastOneTrr_SoTheShortTermRateIsBounded()
    {
        // Sending an early packet whenever allowed, the packets are at least T_rr apart and on average 1.5 T_rr (step 6: tn = tp + 2 T_rr).
        RtpRtcpTiming timing = Timing();
        timing.Start(0);
        long now = 0;
        var sentAt = new List<long>();
        long first = timing.EarlyInterval;
        long step = first / 10;
        for (int i = 0; i < 2000; i++)
        {
            now += step;
            if (timing.AllowEarly(now))
            {
                timing.OnEarlySent(now, 100);
                sentAt.Add(now);
            }
        }

        long last = timing.EarlyInterval;
        Assert.True(sentAt.Count > 20);
        for (int i = 1; i < sentAt.Count; i++)
        {
            // T_rr shrinks as the average size falls toward 100 bytes; every gap is between the last and twice the first.
            Assert.True(sentAt[i] - sentAt[i - 1] >= last - step, $"{sentAt[i] - sentAt[i - 1]} < {last}");
            Assert.True(sentAt[i] - sentAt[i - 1] <= (2 * first) + step);
        }
    }

    [Fact]
    public void TheIntervalFollowsTheAverageSizeAndTheBandwidth()
    {
        RtpRtcpTiming small = Timing(bandwidth: 1_000_000);
        RtpRtcpTiming large = Timing(bandwidth: 4_000_000);
        small.Start(0);
        large.Start(0);

        Assert.Equal(4.0, small.EarlyInterval / (double)large.EarlyInterval, 3);

        small.OnReceived(1000);
        small.Start(0);
        Assert.True(Seconds(small.EarlyInterval) > ExpectedTrr(128, 1_000_000));
    }

    [Fact]
    public void TheSessionBandwidthRisesToTheTargetRate_NeverBelowTheConfiguredOne()
    {
        RtpRtcpTiming timing = Timing(bandwidth: 1_000_000);

        timing.SetSessionBandwidth(4_000_000);
        Assert.Equal(4_000_000, timing.SessionBandwidth);
        timing.SetSessionBandwidth(300_000);
        Assert.Equal(1_000_000, timing.SessionBandwidth);
        timing.SetSessionBandwidth(0);
        Assert.Equal(1_000_000, timing.SessionBandwidth);
    }

    // What an endpoint mostly receives says how large its session is: with the RTCP bandwidth of the configured 200 kbit/s, or of its own low target,
    // its repair requests and its congestion feedback wait for slots that are made for a session twelve times smaller.
    [Fact]
    public void TheSessionBandwidthRisesToTheReceivedRate_BesideTheTargetRate()
    {
        RtpRtcpTiming timing = Timing(bandwidth: 1_000_000);

        timing.SetReceivedBandwidth(2_400_000);
        Assert.Equal(2_400_000, timing.SessionBandwidth);
        timing.SetSessionBandwidth(300_000);
        Assert.Equal(2_400_000, timing.SessionBandwidth);
        timing.SetSessionBandwidth(4_000_000);
        Assert.Equal(4_000_000, timing.SessionBandwidth);
        timing.SetReceivedBandwidth(0);
        timing.SetSessionBandwidth(0);
        Assert.Equal(1_000_000, timing.SessionBandwidth);
    }

    [Fact]
    public void ALongIdleSpell_RestartsTheTimerInsteadOfCountingEveryMissedExpiry()
    {
        RtpRtcpTiming timing = Timing();
        timing.Start(0);

        Assert.True(timing.AllowEarly(10 * 3600 * Frequency));
        Assert.True(timing.EarlyNextDue > 10 * 3600 * Frequency);
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(3, 1, true)]
    [InlineData(6, 2, false)]
    [InlineData(40, 20, false)]
    [InlineData(40, 21, true)]
    public void TheAvpfIntervalCountsTheTwoEndsOfThePath_NotTheirStreams(int members, int senders, bool weSent)
    {
        RtpRtcpTiming timing = Timing();
        timing.SetGroup(members, senders, weSent, now: 0);
        timing.Start(0);

        // Someone sends, so more than a quarter of the two members do, and both share the whole RTCP bandwidth: n = 2.
        Assert.Equal(2 * 128 / (1_000_000 * 0.05 / 8), Seconds(timing.EarlyInterval), 6);
    }

    [Fact]
    public void TheAvpfInterval_OfTwoEndsThatOnlyListen_IsTwoSharesOfTheReceiversBandwidth()
    {
        RtpRtcpTiming timing = Timing();
        timing.SetGroup(membersNow: 6, sendersNow: 0, weSentNow: false, now: 0);
        timing.Start(0);

        Assert.Equal(2 * 128 / (1_000_000 * 0.05 / 8 * 0.75), Seconds(timing.EarlyInterval), 6);
    }

    // A peer with many streams, as an SFU: its sender takes a second without feedback for a broken path and halves its rate.
    [Fact]
    public async Task CongestionFeedbackKeepsItsPace_HoweverManyStreamsThePeerHas()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        for (uint stream = 0; stream < 16; stream++)
        {
            byte[] report = Wire.ReceiverReport(0x7000 + stream);
            kit.Transport.ProcessDatagram(report, report.Length);
        }

        kit.Time.Advance(TimeSpan.FromSeconds(6));
        await kit.SettleAsync();
        int seen = Feedback();
        int since = 0;
        int longest = 0;
        for (int i = 1; i <= 600; i++, since += 5)
        {
            if (i % 100 == 0)
            {
                for (uint stream = 0; stream < 16; stream++)
                {
                    byte[] report = Wire.ReceiverReport(0x7000 + stream);
                    kit.Transport.ProcessDatagram(report, report.Length);
                }
            }

            kit.ReceivePacket((ushort)i, (ushort)i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(5));
            await kit.SettleAsync();
            if (Feedback() is int now && now > seen)
            {
                longest = Math.Max(longest, since);
                (seen, since) = (now, 0);
            }
        }

        Assert.True(Math.Max(longest, since) <= 150, $"{Math.Max(longest, since)} ms without feedback; T_rr {Seconds(kit.Transport.RtcpAccount.EarlyInterval) * 1000:F0} ms.");

        int Feedback() => Packets(kit).Count(static packet => packet.Type == 205 && packet.Format == 15);
    }

    // The component, with the transport: priority, merging and reduced size -----------------------------------------

    // Packets 2 ms apart, as padding and a paced picture are, and timers that fire 3 ms late, as real ones do.
    [Fact]
    public async Task CongestionFeedbackKeepsItsPace_WhenTimersAreLateAndPacketsKeepComing()
    {
        await using FeedbackKit kit = FeedbackKit.Create(
            reducedSize: true,
            time: new ManualTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero)) { TimerLateness = TimeSpan.FromMilliseconds(3) });
        await SendFirstCompoundAsync(kit);
        int seen = 0;
        int since = 0;
        int longest = 0;
        for (int i = 1; i <= 1000; i++, since += 2)
        {
            kit.ReceivePacket((ushort)i, (ushort)i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(2));
            await kit.SettleAsync();
            int now = Packets(kit).Count(static packet => packet.Type == 205 && packet.Format == 15);
            if (now > seen)
            {
                longest = Math.Max(longest, since);
                (seen, since) = (now, 0);
            }
        }

        Assert.True(Math.Max(longest, since) <= 150, $"{Math.Max(longest, since)} ms without feedback.");
    }

    private static List<(byte Type, int Format, byte[] Bytes)> Packets(FeedbackKit kit) => kit.SentRtcpPackets();

    private static byte[] RembPacketFiller(int entries) => Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, Enumerable.Range(0, entries).Select(static i => (ushort)(i * 40)).ToArray());

    [Fact]
    public async Task RepairRequestsGoBeforeCongestionFeedback_InOnePacket_NackThenPliThenFirThenFeedback()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        int before = kit.Path.SentCount;

        // An arrival at t0 makes feedback due 50 ms later. An early packet at t0 + 30 ms closes allow_early until at least t0 + 57 ms
        // (T_rr is 27 ms), so the requests queued after it wait, out of priority order, and meet the feedback in the same slot.
        kit.ReceivePacket(1, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(30));
        long now = kit.Time.GetTimestamp();
        kit.Transport.RtcpAccount.OnEarlySent(now, 100, compound: false);
        long expiry = kit.Transport.RtcpAccount.EarlyNextDue;
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.FullIntra, Wire.Fir(Wire.LocalSsrc, Wire.PeerSsrc)));
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.PictureLoss, Wire.Pli(Wire.LocalSsrc, Wire.PeerSsrc)));
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 5)));
        Assert.Equal(3, kit.Transport.ReceiveFeedback.PendingEventCount);
        Assert.Equal(before, kit.Path.SentCount);

        kit.Time.Advance(TimeSpan.FromTicks(Math.Max(expiry, TimeSpan.FromMilliseconds(50).Ticks) + TimeSpan.FromMilliseconds(5).Ticks - now));
        await kit.SettleAsync();

        byte[] datagram = kit.Path.Sent[before];
        var packets = new List<(byte Type, int Format)>();
        var enumerator = new RtcpCompoundPacketEnumerator(datagram);
        while (enumerator.MoveNext())
        {
            packets.Add(((byte)enumerator.Current.PacketType, enumerator.Current.Packet[0] & 0x1F));
        }

        Assert.Equal(new (byte, int)[] { (205, 1), (206, 1), (206, 4), (205, 15) }, packets.ToArray());
        Assert.Equal(before + 1, kit.Path.SentCount);
        Assert.Equal(0, kit.Transport.ReceiveFeedback.PendingEventCount);
    }

    [Fact]
    public async Task WhenTheRepairRequestsFillThePacket_TheCongestionFeedbackWaitsForTheNextSlot_AndIsNotDropped()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        kit.ReceivePacket(1, 1);
        kit.ReceivePacket(2, 2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(50));
        await kit.SettleAsync();
        int feedbackBefore = Packets(kit).Count(static p => p is { Type: 205, Format: 15 });
        Assert.Equal(1, feedbackBefore);

        // A NACK of 1150 bytes leaves no room for a feedback packet (28 bytes at least) in a 1200-byte datagram.
        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        kit.ReceivePacket(3, 3);
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, RembPacketFiller(285)));
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();

        var packets = Packets(kit);
        int nacks = packets.Count(static p => p is { Type: 205, Format: 1 });
        Assert.Equal(1, nacks);
        // The arrival of packet 3 is still pending after that slot, and goes in the one after.
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        await kit.SettleAsync();
        Assert.Equal(2, Packets(kit).Count(static p => p is { Type: 205, Format: 15 }));
        Assert.Equal(0, kit.Transport.ReceiveFeedback.PendingArrivals);
    }

    [Fact]
    public async Task ARepairRequestQueuedWhileAllowEarlyIsFalse_GoesAtTheNextExpiryOfTheAvpfTimer()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        long trr = kit.Transport.RtcpAccount.EarlyInterval;

        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 1)));
        await kit.SettleAsync();
        int first = Packets(kit).Count(static p => p is { Type: 205, Format: 1 });
        Assert.Equal(1, first);

        // A second request at once: allow_early is false now, so it is stored (RFC 4585 section 3.5.2 step 4a) and sent at the expiry.
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 2)));
        await kit.SettleAsync();
        Assert.Equal(1, kit.Transport.ReceiveFeedback.PendingEventCount);
        Assert.Equal(1, Packets(kit).Count(static p => p is { Type: 205, Format: 1 }));

        kit.Time.Advance(TimeSpan.FromTicks(trr * 3));
        await kit.SettleAsync();

        Assert.Equal(0, kit.Transport.ReceiveFeedback.PendingEventCount);
        Assert.Equal(2, Packets(kit).Count(static p => p is { Type: 205, Format: 1 }));
    }

    private static async Task SendFirstCompoundAsync(FeedbackKit kit)
    {
        // A regular compound report is the first compound packet (RFC 5506 section 4: reduced-size only follows one).
        kit.ReceivePlain(1);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        kit.Time.Advance(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task RegularReportsAreCompound_EvenWhenReducedSizeWasNegotiated()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        kit.ReceivePlain(1);

        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        byte[] datagram = Assert.Single(kit.SentRtcp());
        Assert.InRange(datagram[1], (byte)200, (byte)201);          // SR or RR first (RFC 3550 section 6.1)
        Assert.Contains(kit.SentRtcpPackets(), static p => p.Type == 202);  // and the SDES CNAME
    }

    [Fact]
    public async Task NoReducedSizePacketBeforeTheFirstCompoundWasSent()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);

        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 1)));
        await kit.SettleAsync();

        byte[] datagram = Assert.Single(kit.SentRtcp());
        // RFC 5506 section 4: "SHALL NOT be used before at least one compound packet has been sent": the early packet is a compound one.
        Assert.Equal((byte)201, datagram[1]);
        var packets = kit.SentRtcpPackets();
        Assert.Equal(new byte[] { 201, 202, 205 }, packets.Select(static p => p.Type).ToArray());
    }

    [Fact]
    public async Task AfterTheFirstCompound_EarlyFeedbackIsReducedSize_JustTheFeedbackPackets()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        int before = kit.Path.SentCount;

        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 1)));
        await kit.SettleAsync();

        byte[] datagram = kit.Path.Sent[before];
        Assert.Equal((byte)205, datagram[1]);
        Assert.Equal(1, datagram[0] & 0x1F);
        Assert.Equal(12 + 4, datagram.Length);
    }

    [Fact]
    public async Task WithoutReducedSizeNegotiated_AsOnAnAvpProfile_EarlyFeedbackIsAlwaysCompound()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: false);
        await SendFirstCompoundAsync(kit);
        int before = kit.Path.SentCount;

        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 1)));
        await kit.SettleAsync();

        byte[] datagram = kit.Path.Sent[before];
        Assert.Equal((byte)201, datagram[1]);
    }

    [Fact]
    public async Task ThreeNackRoundsWithoutARetransmission_WhileThePeerHearsUs_EndReducedSizeForTheSession()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        Assert.False(kit.Transport.Statistics.ReducedSizeFallback);

        for (int round = 1; round <= 3; round++)
        {
            Assert.False(kit.Transport.Statistics.ReducedSizeFallback);
            Unanswered(kit.Transport, kit.Time);
        }

        Assert.True(kit.Transport.Statistics.ReducedSizeFallback);
        int before = kit.Path.SentCount;
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 1)));
        await kit.SettleAsync();
        Assert.Equal((byte)201, kit.Path.Sent[before][1]);        // compound again
        kit.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, 2)));
        await kit.SettleAsync();
        Assert.Equal((byte)201, kit.Path.Sent[kit.Path.SentCount - 1][1]);   // and for the rest of the session
    }

    [Fact]
    public async Task ARetransmissionInBetween_OrASilentPath_ResetsTheCount()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);

        Unanswered(kit.Transport, kit.Time);
        Unanswered(kit.Transport, kit.Time);
        kit.Transport.ReportNackRound(retransmissionObserved: true);
        Unanswered(kit.Transport, kit.Time);
        Unanswered(kit.Transport, kit.Time);
        kit.Transport.SetMediaHeld(true);
        kit.Transport.SetMediaHeld(false);
        Unanswered(kit.Transport, kit.Time);
        Unanswered(kit.Transport, kit.Time);

        Assert.False(kit.Transport.Statistics.ReducedSizeFallback);
    }

    [Fact]
    public async Task RoundsCount_OnlyWhenThePeerGotAReportSentAfterThem_AndOnceForEach()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);

        for (int i = 0; i < 10; i++)
        {
            kit.Transport.ReportNackRound(retransmissionObserved: false);
            kit.Time.Advance(TimeSpan.FromMilliseconds(40));
            kit.Transport.OnPeerHeard(TimeSpan.FromSeconds(1), kit.Time.GetTimestamp());      // of a report from before the rounds
        }

        for (int i = 0; i < 10; i++)
        {
            kit.Transport.OnPeerHeard(TimeSpan.FromMilliseconds(10), kit.Time.GetTimestamp());
        }

        Assert.False(kit.Transport.Statistics.ReducedSizeFallback);
    }

    /// <summary>A round that gets no answer, and a report sent after it that the peer got.</summary>
    private static void Unanswered(RtpTransport transport, ManualTimeProvider time)
    {
        transport.ReportNackRound(retransmissionObserved: false);
        time.Advance(TimeSpan.FromMilliseconds(40));
        transport.OnPeerHeard(TimeSpan.FromMilliseconds(10), time.GetTimestamp());
    }

    [Fact]
    public async Task TheFallbackIsLoggedOnce()
    {
        var logs = new CapturingLoggerFactory();
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new FakePath(),
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = time,
            LoggerFactory = logs
        });
        await using (transport)
        {
            for (int i = 0; i < 6; i++)
            {
                Unanswered(transport, time);
            }

            CapturedLog log = Assert.Single(logs.Logs, static l => l.Id.Id == 5852);
            Assert.Equal(LogLevel.Warning, log.Level);
            Assert.DoesNotContain("0x", log.Message);
        }
    }

    [Fact]
    public async Task EarlyFeedbackChargesTheAccount_TheAverageSizeFollowsEveryPacket()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        await SendFirstCompoundAsync(kit);
        double before = kit.Transport.RtcpAccount.AverageSize;

        Assert.True(kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, RembPacketFiller(250)));
        await kit.SettleAsync();

        Assert.True(kit.Transport.RtcpAccount.AverageSize > before);
    }

    [Fact]
    public async Task TheRtcpBandwidthRisesWithTheReceivedRate_WithNoCongestionFeedbackNegotiated()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver, nack: true));

        // 1,212 bytes every 4 ms: 2.4 Mbit/s for a second and a half.
        for (ushort sequence = 0; sequence < 375; sequence++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence * 192u, 111, 1200, false, 1));
            kit.Time.Advance(TimeSpan.FromMilliseconds(4));
        }

        Assert.InRange(kit.Transport.RtcpAccount.SessionBandwidth, 2_300_000, 2_600_000);
    }

    [Fact]
    public async Task TheRtcpBandwidthRisesWithTheTargetRate()
    {
        await using FeedbackKit kit = FeedbackKit.Create(sessionBandwidth: 200_000);
        Assert.Equal(200_000, kit.Transport.RtcpAccount.SessionBandwidth);

        kit.Transport.SetRtcpTargetBitrate(2_000_000);
        Assert.Equal(2_000_000, kit.Transport.RtcpAccount.SessionBandwidth);

        kit.Transport.SetRtcpTargetBitrate(100_000);
        Assert.Equal(200_000, kit.Transport.RtcpAccount.SessionBandwidth);
    }
}
