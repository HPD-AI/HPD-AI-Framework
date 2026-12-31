#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Congestion feedback arriving at the sender (design section 3.10): transport-cc and RFC 8888 become observations for the sink, REMB is
/// validated, reception reports become loss and report-block summaries, and any RTCP at all is told to the circuit breaker's input.
/// </summary>
public sealed class FeedbackInTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static async Task<FeedbackKit> SendPacketsAsync(FeedbackKit kit, int count)
    {
        for (uint i = 0; i < count; i++)
        {
            await kit.SendAsync(i * 960);
        }

        // A packet has its number once it left the pacer.
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets >= count);
        return kit;
    }

    private static void Process(FeedbackKit kit, params byte[][] packets)
    {
        byte[] datagram = Wire.Join([Wire.ReceiverReport(Wire.PeerSsrc), .. packets]);
        kit.Transport.ProcessDatagram(datagram, datagram.Length);
    }

    // 250 microsecond units to timestamp ticks at this clock (1e7 ticks/s): 2500 ticks per unit.
    private static long Ticks(long units) => units * (Frequency / 4000);

    [Fact]
    public async Task ATransportCcReportBecomesOneObservationPerStatus_WithExtendedNumbersAndArrivalTimes()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        await SendPacketsAsync(kit, 6);
        // Base 0, six statuses, reference 100 x 64 ms = 6.4 s = 25600 units; first delta 30, then 40, lost, 50, large 300, -20 (a late one).
        byte[] report = FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 100, 0, (true, 30), (true, 40), (false, 0), (true, 50), (true, 300), (true, -20));

        kit.Time.Advance(TimeSpan.FromMilliseconds(7));
        Process(kit, report);

        var (observations, matching, ticks) = Assert.Single(kit.Sink.Feedback);
        Assert.Equal(ObservationMatching.TransportSequence, matching);
        Assert.Equal(TimeSpan.FromMilliseconds(7).Ticks, ticks);
        Assert.Equal([0L, 1, 2, 3, 4, 5], observations.Select(static o => o.TransportSequence).ToArray());
        Assert.Equal([true, true, false, true, true, true], observations.Select(static o => o.Received).ToArray());
        long units = 25600;
        Assert.Equal(Ticks(units += 30), observations[0].ArrivalTicks);
        Assert.Equal(Ticks(units += 40), observations[1].ArrivalTicks);
        Assert.Equal(0, observations[2].ArrivalTicks);
        Assert.Equal(Ticks(units += 50), observations[3].ArrivalTicks);
        Assert.Equal(Ticks(units += 300), observations[4].ArrivalTicks);
        Assert.Equal(Ticks(units += -20), observations[5].ArrivalTicks);
        Assert.Equal(1, kit.Transport.Statistics.FeedbackPacketsReceived);
    }

    [Fact]
    public async Task TheSixteenBitBaseIsExtendedAgainstTheLatestSentNumber_AcrossTheWrap()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Transport.Sequencer.StartAt(65530);
        await SendPacketsAsync(kit, 12);
        byte[] report = FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 65530, 1, 0, Enumerable.Repeat((true, 10), 12).ToArray());

        Process(kit, report);

        FeedbackObservation[] observations = Assert.Single(kit.Sink.Feedback).Observations;
        Assert.Equal(Enumerable.Range(65530, 12).Select(static i => (long)i).ToArray(), observations.Select(static o => o.TransportSequence).ToArray());
        Assert.Equal(Enumerable.Range(65530, 12).Select(static i => (long)i).ToArray(), kit.Sink.SentSnapshot().Select(static p => p.TransportSequence).ToArray());
    }

    [Fact]
    public async Task TheReferenceTimeIsExtendedAcrossItsTwentyFourBitWrap_SoArrivalTimesKeepOneOrigin()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        await SendPacketsAsync(kit, 4);

        Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 0x00FFFFFE, 0, (true, 10), (true, 10)));
        Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 2, 0x00000001, 1, (true, 10), (true, 10)));

        FeedbackObservation[] all = kit.Sink.AllObservations();
        Assert.Equal(4, all.Length);
        // 0x00FFFFFE is -2 as a signed 24-bit integer, 0x000001 is 1: three 64 ms steps apart, not 16.7 million. The second status of the
        // first report is at -2 * 256 + 10 + 10 = -492 units; the first of the second report is at 1 * 256 + 10 = 266 units.
        Assert.Equal(Ticks(-492), all[1].ArrivalTicks);
        Assert.Equal(Ticks(266), all[2].ArrivalTicks);
    }

    [Fact]
    public async Task AFeedbackPacketCountThatIsNotAboveTheNewest_IsCountedLate()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        await SendPacketsAsync(kit, 6);

        foreach (byte count in new byte[] { 5, 6, 6, 4, 7 })
        {
            Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, count, (true, 1)));
        }

        Assert.Equal(2, kit.Transport.Statistics.TransportFeedbackLate);
        Assert.Equal(5, kit.Transport.Statistics.FeedbackPacketsReceived);
        Assert.Equal(5, kit.Sink.Feedback.Count);       // a late report still carries observations: the controller matches them by number
    }

    [Fact]
    public async Task AFeedbackPacketCountWrapsAtTwoHundredFiftySix_NotLate()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        await SendPacketsAsync(kit, 2);

        foreach (byte count in new byte[] { 254, 255, 0, 1 })
        {
            Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, count, (true, 1)));
        }

        Assert.Equal(0, kit.Transport.Statistics.TransportFeedbackLate);
    }

    [Fact]
    public async Task TheSecondVersionIsConsumedLikeTheFirst()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true));
        await SendPacketsAsync(kit, 2);

        Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, 0, (true, 5), (true, 5)));

        Assert.Equal(2, kit.Sink.AllObservations().Length);
    }

    [Fact]
    public async Task CongestionFeedbackOfAMechanismThatWasNotNegotiated_IsUnknown()
    {
        await using FeedbackKit nack = FeedbackKit.Create([RtpRtcpFeedback.Nack]);
        await SendPacketsAsync(nack, 2);
        Process(nack, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, 0, (true, 5), (true, 5)));
        Assert.Empty(nack.Sink.Feedback);
        Assert.Equal(1, nack.Transport.Statistics.UnknownRtcpPackets);

        await using FeedbackKit twcc = FeedbackKit.Create();
        await SendPacketsAsync(twcc, 2);
        Process(twcc, FeedbackWire.Ccfb(Wire.PeerSsrc, 1, (Wire.LocalSsrc, 0, [RtcpCongestionControlMetric.ReceivedPacket(1)])));
        Assert.Empty(twcc.Sink.Feedback);
        Assert.Equal(1, twcc.Transport.Statistics.UnknownRtcpPackets);
    }

    [Fact]
    public async Task AFeedbackWithAnInvalidStructure_IsUnknown_AndOneBeforeAnyPacketWasSentHasNothingToMatch()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        byte[] before = FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, 0, (true, 5));
        Process(kit, before);
        Assert.Empty(kit.Sink.Feedback);
        Assert.Equal(1, kit.Transport.Statistics.UnknownRtcpPackets);

        await SendPacketsAsync(kit, 1);
        byte[] broken = [.. before];
        broken[15] = 9;      // the packet status count says 9, the chunks cover 1
        Process(kit, broken);
        Assert.Empty(kit.Sink.Feedback);
        Assert.Equal(2, kit.Transport.Statistics.UnknownRtcpPackets);
    }

    [Fact]
    public async Task AnRfc8888ReportBecomesObservationsNamedBySsrcAndRtpSequence_WithArrivalTimesFromTheReportTimestamp()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.CongestionControlFeedback], FeedbackKit.Extensions(v1: false));
        await SendPacketsAsync(kit, 3);
        // Report timestamp 0x0010.0000 = 16 s. Offsets of 512 and 1024 units of 1/1024 s: 0.5 s and 1 s before it; 0x1FFE over-range; unavailable.
        uint rts = 0x0010_0000;
        byte[] report = FeedbackWire.Ccfb(
            Wire.PeerSsrc,
            rts,
            (Wire.LocalSsrc, 0xFFFF, [RtcpCongestionControlMetric.ReceivedPacket(512), RtcpCongestionControlMetric.NotReceived, RtcpCongestionControlMetric.ReceivedPacket(1024), RtcpCongestionControlMetric.ReceivedPacket(RtcpCongestionControlMetric.OverRangeOffset)]),
            (0x33333333, 7, [RtcpCongestionControlMetric.ReceivedPacket(RtcpCongestionControlMetric.UnavailableOffset)]));

        kit.Time.Advance(TimeSpan.FromSeconds(20));
        Process(kit, report);

        var (observations, matching, _) = Assert.Single(kit.Sink.Feedback);
        Assert.Equal(ObservationMatching.SsrcAndRtpSequence, matching);
        Assert.Equal(5, observations.Length);
        long reportTicks = 16 * Frequency;
        Assert.Equal((Wire.LocalSsrc, (ushort)0xFFFF, true, reportTicks - (Frequency / 2)), (observations[0].Ssrc, observations[0].RtpSequence, observations[0].Received, observations[0].ArrivalTicks));
        Assert.Equal((Wire.LocalSsrc, (ushort)0, false), (observations[1].Ssrc, observations[1].RtpSequence, observations[1].Received));
        Assert.Equal((ushort)1, observations[2].RtpSequence);
        Assert.Equal(reportTicks - Frequency, observations[2].ArrivalTicks);
        Assert.Equal((ushort)2, observations[3].RtpSequence);
        Assert.Equal(reportTicks - (0x1FFE * Frequency / 1024), observations[3].ArrivalTicks);          // over-range: no more than that is known
        Assert.Equal((0x33333333u, (ushort)7, true, reportTicks), (observations[4].Ssrc, observations[4].RtpSequence, observations[4].Received, observations[4].ArrivalTicks));
    }

    [Fact]
    public async Task AnRfc8888ReportTimestampIsExtendedAcrossItsThirtyTwoBitWrap()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.CongestionControlFeedback], FeedbackKit.Extensions(v1: false));
        await SendPacketsAsync(kit, 2);

        Process(kit, FeedbackWire.Ccfb(Wire.PeerSsrc, 0xFFFF_F000, (Wire.LocalSsrc, 0, [RtcpCongestionControlMetric.ReceivedPacket(0)])));
        Process(kit, FeedbackWire.Ccfb(Wire.PeerSsrc, 0x0000_1000, (Wire.LocalSsrc, 1, [RtcpCongestionControlMetric.ReceivedPacket(0)])));

        FeedbackObservation[] all = kit.Sink.AllObservations();
        // 0x2000 units of 1/65536 s later (0.125 s), across the wrap.
        Assert.Equal(Frequency / 8, all[1].ArrivalTicks - all[0].ArrivalTicks);
    }

    [Fact]
    public async Task ARembIsValidated_ThenGivenToTheSinkAsTheRemoteLimit()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate]);

        Process(kit, FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 1_000_000, Wire.LocalSsrc));

        Assert.Equal([1_000_000L], kit.Sink.RemoteLimits.ToArray());
        Assert.Equal(1, kit.Sender.GetStatistics(0).RembReceived);
    }

    [Fact]
    public async Task ARembThatBreaksARule_OrNamesNoStreamOfOurs_IsNotALimit()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate]);
        byte[] nonZeroMedia = FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 800_000, Wire.LocalSsrc);
        nonZeroMedia[8] = 0x01;
        byte[] wrongId = FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 800_000, Wire.LocalSsrc);
        wrongId[12] = (byte)'X';
        byte[] otherStream = FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 800_000, 0x99999999);

        Process(kit, nonZeroMedia);
        Process(kit, wrongId);
        Process(kit, otherStream);

        Assert.Empty(kit.Sink.RemoteLimits);
        Assert.Equal(0, kit.Sender.GetStatistics(0).RembReceived);
        Assert.Equal(3, kit.Transport.Statistics.UnknownRtcpPackets);
    }

    [Fact]
    public async Task ARembWithoutGoogRembNegotiated_IsCountedButNeverALimit()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        Process(kit, FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 1_000_000, Wire.LocalSsrc));

        Assert.Empty(kit.Sink.RemoteLimits);
        Assert.Equal(1, kit.Sender.GetStatistics(0).RembReceived);
    }

    [Fact]
    public async Task ARembNamingSeveralStreams_IsOneLimit()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate]);

        Process(kit, FeedbackWire.RembPacket(Wire.PeerSsrc, 0, 262_144, 0x99999999, Wire.LocalSsrc, 0x88888888));

        Assert.Equal([262_144L], kit.Sink.RemoteLimits.ToArray());
    }

    [Fact]
    public async Task EveryAuthenticatedRtcpCompound_IsToldToTheSink_WhatEverItHolds()
    {
        // RFC 8083 section 5: any RTCP from the peer resets the RTCP timeout, whether or not it has a report about us.
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Time.Advance(TimeSpan.FromMilliseconds(40));

        byte[] sdesOnly = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Sdes(Wire.PeerSsrc, "peer"));
        kit.Transport.ProcessDatagram(sdesOnly, sdesOnly.Length);
        byte[] unknown = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Unknown());
        kit.Transport.ProcessDatagram(unknown, unknown.Length);
        byte[] nack = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, 0x99999999, 3));
        kit.Transport.ProcessDatagram(nack, nack.Length);

        Assert.Equal(3, kit.Sink.RtcpReceived.Count);
        Assert.All(kit.Sink.RtcpReceived, static r => Assert.Equal(TimeSpan.FromMilliseconds(40).Ticks, r.Ticks));
        Assert.Equal(sdesOnly.Length, kit.Sink.RtcpReceived[0].Size);
    }

    [Fact]
    public async Task ReceptionReportBlocksAboutOurStreamsBecomeBlocksAndALossSummary()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        RtcpReceptionReportBlock First() => new()
        {
            Ssrc = Wire.LocalSsrc, FractionLost = 0, CumulativePacketsLost = 2, ExtendedHighestSequenceNumberReceived = 1000,
            InterarrivalJitter = 7, LastSenderReport = 0, DelaySinceLastSenderReport = 0
        };
        RtcpReceptionReportBlock Second() => new()
        {
            Ssrc = Wire.LocalSsrc, FractionLost = 13, CumulativePacketsLost = 7, ExtendedHighestSequenceNumberReceived = 1100,
            InterarrivalJitter = 7, LastSenderReport = 0, DelaySinceLastSenderReport = 0
        };

        byte[] first = Wire.ReceiverReport(Wire.PeerSsrc, First(), Wire.Block(0x99999999));
        kit.Transport.ProcessDatagram(first, first.Length);
        Assert.Empty(kit.Sink.Losses);           // the first block only gives the baseline
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        byte[] second = Wire.ReceiverReport(Wire.PeerSsrc, Second());
        kit.Transport.ProcessDatagram(second, second.Length);

        LossObservation loss = Assert.Single(kit.Sink.Losses);
        Assert.Equal(5, loss.LostPackets);                   // 7 - 2
        Assert.Equal(100, loss.ExpectedPackets);             // 1100 - 1000
        Assert.Equal(TimeSpan.FromSeconds(1).Ticks, loss.ReceiveTicks);
        Assert.Equal(2, kit.Sink.Blocks.Count);
        ReportBlockObservation block = kit.Sink.Blocks[1];
        Assert.Equal((Wire.LocalSsrc, (byte)13, 7, 1100u, 1, false), (block.Ssrc, block.FractionLost, block.CumulativeLost, block.ExtendedHighestSequence, block.BlocksInReport, block.FromSenderReport));
    }

    // 1 of 100 and 6 of 59 lost, as chance gives on a path that loses 5%. By stream the second is over the 10% that cuts the rate.
    [Fact]
    public async Task TheBlocksOfOneReportAreOneLossSummary_SoThatNoSmallStreamDecidesAlone()
    {
        const uint second = 0x5151;
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = second });
        byte[] baseline = Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, highest: 1000), Wire.Block(second, highest: 500));
        kit.Transport.ProcessDatagram(baseline, baseline.Length);
        kit.Time.Advance(TimeSpan.FromSeconds(1));

        byte[] report = Wire.ReceiverReport(Wire.PeerSsrc, Lost(Wire.LocalSsrc, 1, 1100), Lost(second, 6, 559));
        kit.Transport.ProcessDatagram(report, report.Length);

        LossObservation loss = Assert.Single(kit.Sink.Losses);
        Assert.Equal((7, 159), (loss.LostPackets, loss.ExpectedPackets));

        static RtcpReceptionReportBlock Lost(uint ssrc, int lost, uint highest) => new()
        {
            Ssrc = ssrc, FractionLost = 0, CumulativePacketsLost = lost, ExtendedHighestSequenceNumberReceived = highest,
            InterarrivalJitter = 0, LastSenderReport = 0, DelaySinceLastSenderReport = 0
        };
    }

    [Fact]
    public async Task ASenderReportsBlocksAreFlaggedAsFromASenderReport()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        byte[] sr = Wire.SenderReport(Wire.PeerSsrc, blocks: Wire.Block(Wire.LocalSsrc, highest: 5));
        kit.Transport.ProcessDatagram(sr, sr.Length);

        Assert.True(Assert.Single(kit.Sink.Blocks).FromSenderReport);
    }

    [Fact]
    public async Task ANackOfMoreEntriesThanAnyFixedBufferIsReadInFull()
    {
        // 300 entries: more than the 64-entry buffer the old parse had (code review I-09). Every one of the 300 packets sent is asked for.
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc]);
        await SendPacketsAsync(kit, 300);
        ushort first = Wire.Sequence(kit.Path.Sent[0]);
        ushort[] lost = Enumerable.Range(0, 300).Select(i => (ushort)(first + i)).ToArray();
        byte[] nack = Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, lost);
        Assert.True(nack.Length > 1200);

        Process(kit, nack);

        Assert.Equal(1, kit.Sender.GetStatistics(0).NacksReceived);
        Assert.Equal(300, kit.Sender.GetStatistics(0).RetransmittedPackets + kit.Sender.GetStatistics(0).RetransmissionsSkipped);
        Assert.Equal(0, kit.Transport.Statistics.UnknownRtcpPackets);
    }

    [Fact]
    public async Task TheSinkIsOptional_FeedbackWithNoSinkIsParsedAndDropped()
    {
        await using FeedbackKit kit = FeedbackKit.Create(attachSink: false);
        await SendPacketsAsync(kit, 2);

        Process(kit, FeedbackWire.TransportCc(Wire.PeerSsrc, Wire.LocalSsrc, 0, 1, 0, (true, 5), (true, 5)));

        Assert.Equal(1, kit.Transport.Statistics.FeedbackPacketsReceived);
        Assert.Equal(0, kit.Transport.Statistics.UnknownRtcpPackets);
    }
}
