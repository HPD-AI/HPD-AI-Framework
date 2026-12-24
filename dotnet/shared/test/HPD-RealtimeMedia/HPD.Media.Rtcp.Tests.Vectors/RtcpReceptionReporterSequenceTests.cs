#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Tests.Vectors;

/// <summary>
/// <see cref="RtcpReceptionReporter"/> validates sequence numbers as RFC 3550 appendix A.1 does (probation,
/// MAX_DROPOUT 3000, MAX_MISORDER 100, restarts after two sequential packets), so the extended highest sequence number,
/// cumulative loss, and fraction lost stay right across a sender restart, a stray packet, reordering, and wraparound.
/// The reports match a port of the RFC's reference code (appendix A.1 and A.3).
/// </summary>
public sealed class RtcpReceptionReporterSequenceTests
{
    private const uint Ssrc = 0x01020304;

    [Fact]
    public void ASingleProbationPacket_GivesNoReport_TheSecondInSequenceMakesTheSourceValid()
    {
        var reporter = new RtcpReceptionReporter();
        Feed(reporter, 500);
        Assert.False(TryReport(reporter, out _));

        // Not in sequence: probation continues from 700.
        Feed(reporter, 700);
        Assert.False(TryReport(reporter, out _));

        Feed(reporter, 701);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(701u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
        Assert.Equal(0, block.FractionLost);
    }

    [Fact]
    public void ProbationAcrossTheWrap_IsInSequence()
    {
        var reporter = new RtcpReceptionReporter();
        Feed(reporter, 65535);
        Feed(reporter, 0);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(0u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
    }

    [Fact]
    public void BackwardRestart_StartsTheStatisticsAfreshAtTheSecondPacketOfTheNewSpace()
    {
        var reporter = new RtcpReceptionReporter();
        FeedRange(reporter, 20_000, 100);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock before));
        Assert.Equal(20_099u, before.ExtendedHighestSequenceNumberReceived);

        // The sender restarts 15000 back. The first packet of the new space is held; the second restarts the statistics.
        Feed(reporter, 5_000);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock held));
        Assert.Equal(20_099u, held.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, held.CumulativePacketsLost);

        FeedRange(reporter, 5_001, 49);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock after));
        Assert.Equal(5_049u, after.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, after.CumulativePacketsLost);
        Assert.Equal(0, after.FractionLost);

        // Loss in the new space is measured from its base.
        FeedRange(reporter, 5_060, 30);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock lossy));
        Assert.Equal(5_089u, lossy.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(10, lossy.CumulativePacketsLost);
        Assert.Equal((10 << 8) / 40, lossy.FractionLost);
    }

    [Fact]
    public void BackwardJumpOfMaxMisorder_IsAPossibleRestart_LessIsReordering()
    {
        var reporter = new RtcpReceptionReporter();
        FeedRange(reporter, 1_000, 100);
        FeedRange(reporter, 1_101, 99);

        // 99 behind the highest (1199) is reordering: it counts once, and nothing restarts.
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock missing));
        Assert.Equal(1, missing.CumulativePacketsLost);
        Feed(reporter, 1_100);
        Feed(reporter, 1_100);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock reordered));
        Assert.Equal(1_199u, reordered.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, reordered.CumulativePacketsLost);

        // 100 behind is out of range (MAX_MISORDER): not counted.
        Feed(reporter, 1_099);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock held));
        Assert.Equal(1_199u, held.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, held.CumulativePacketsLost);

        // 101 behind, continued by the next sequence number (100 behind), restarts.
        Feed(reporter, 1_098);
        Feed(reporter, 1_099);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock restarted));
        Assert.Equal(1_099u, restarted.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, restarted.CumulativePacketsLost);
    }

    [Fact]
    public void ForwardRestart_PastMaxDropout_StartsAfresh_WithinItIsLoss()
    {
        var reporter = new RtcpReceptionReporter();
        FeedRange(reporter, 100, 50);

        // 2999 ahead of the highest (149) is within MAX_DROPOUT: a gap of lost packets.
        Feed(reporter, 3_148);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock gap));
        Assert.Equal(3_148u, gap.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(2_998, gap.CumulativePacketsLost);

        // 3000 ahead is out of range: a lone packet there is ignored; two in sequence restart.
        Feed(reporter, 6_148);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock held));
        Assert.Equal(3_148u, held.ExtendedHighestSequenceNumberReceived);
        Feed(reporter, 6_149);
        FeedRange(reporter, 6_150, 10);
        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock restarted));
        Assert.Equal(6_159u, restarted.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, restarted.CumulativePacketsLost);
        Assert.Equal(0, restarted.FractionLost);
    }

    [Fact]
    public void StrayPacket_ChangesNothing()
    {
        var reporter = new RtcpReceptionReporter();
        FeedRange(reporter, 1_000, 20);
        Feed(reporter, 40_000);
        FeedRange(reporter, 1_020, 20);

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(1_039u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
        Assert.Equal(0, block.FractionLost);
    }

    [Fact]
    public void Reordering_WithinTheWindow_IsCountedOnce()
    {
        var reporter = new RtcpReceptionReporter();
        ushort[] order = [10, 11, 14, 12, 13, 17, 15, 16, 20, 19, 18];
        foreach (ushort sequence in order)
        {
            Feed(reporter, sequence);
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(20u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
        Assert.Equal(0, block.FractionLost);
    }

    [Fact]
    public void Wraparound_AddsACycle_AndKeepsLossAcrossIt()
    {
        var reporter = new RtcpReceptionReporter();
        FeedRange(reporter, 65_500, 30);  // 65500..65529
        FeedRange(reporter, 65_532, 10);  // 65532..65535, 0..5; 65530 and 65531 lost

        // A packet from before the wrap arrives late: reordering, not a new cycle.
        Feed(reporter, 65_530);

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(65_536u + 5, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(1, block.CumulativePacketsLost);
    }

    [Fact]
    public void Jitter_IsNotTakenAcrossARestart()
    {
        var reporter = new RtcpReceptionReporter();

        // Constant transit in each space; the restarted space's timestamps are far from the first's.
        for (int i = 0; i < 50; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(1_000 + i), (uint)(i * 160), (uint)(i * 160));
        }

        // A stray with a wild timestamp, then the restarted space.
        reporter.OnRtpPacket(Ssrc, 50_000, 3_000_000_000, 50 * 160);
        for (int i = 0; i < 50; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(30_000 + i), 2_000_000_000u + (uint)(i * 160), (uint)((51 + i) * 160));
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(30_049u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0u, block.InterarrivalJitter);
    }

    [Fact]
    public void PacketsThatAreNotJitterSamples_CountForLoss_ButLeaveTheJitterAndItsReferenceAlone()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 20; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(200 + i), (uint)(i * 160), (uint)(i * 160), updatesJitter: true);
        }

        // Event packets repeat one timestamp while time passes; then audio continues on time.
        for (int i = 0; i < 10; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(220 + i), 20 * 160, (uint)((20 + i) * 160), updatesJitter: false);
        }

        for (int i = 30; i < 60; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(200 + i), (uint)(i * 160), (uint)(i * 160), updatesJitter: true);
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(0u, block.InterarrivalJitter);
        Assert.Equal(259u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.CumulativePacketsLost);
    }

    [Fact]
    public void ARestartWhoseFirstPacketIsNotAJitterSample_TakesTheNextSampleAsTheReference()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 20; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(1_000 + i), (uint)(i * 160), (uint)(i * 160));
        }

        reporter.OnRtpPacket(Ssrc, 40_000, 9_000_000, 20 * 160, updatesJitter: false);
        for (int i = 1; i < 20; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(40_000 + i), 5_000_000u + (uint)(i * 160), (uint)((20 + i) * 160));
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(0u, block.InterarrivalJitter);
    }

    [Fact]
    public void ResetJitter_StartsTheEstimateAfresh_AndKeepsTheLossStatistics()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 40; i++)
        {
            // Alternate packets 80 units late: jitter builds up.
            reporter.OnRtpPacket(Ssrc, (ushort)i, (uint)(i * 160), (uint)(i * 160 + (i % 2) * 80));
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock before));
        Assert.True(before.InterarrivalJitter > 50);

        // A clock change: transits in the new clock are not comparable with the old ones.
        reporter.ResetJitter();
        for (int i = 40; i < 60; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)i, 1_000_000u + (uint)(i * 960), 7_777_777u + (uint)(i * 960));
        }

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock after));
        Assert.Equal(0u, after.InterarrivalJitter);
        Assert.Equal(59u, after.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, after.CumulativePacketsLost);
    }

    [Theory]
    [InlineData(20261130)]
    [InlineData(1)]
    [InlineData(77)]
    [InlineData(31337)]
    public void LossAccounting_MatchesTheRfcReferenceAlgorithm(int seed)
    {
        var random = new Random(seed);
        var reporter = new RtcpReceptionReporter();
        Rfc3550Source? reference = null;
        var blocks = new RtcpReceptionReportBlock[1];

        int compared = 0;
        foreach (ushort sequence in GenerateArrivals(random, 20_000))
        {
            reporter.OnRtpPacket(Ssrc, sequence, sequence * 160u, sequence * 160u);
            if (reference is null)
            {
                reference = new Rfc3550Source(sequence);
            }

            reference.UpdateSeq(sequence);

            if (random.Next(40) == 0)
            {
                bool created = reporter.TryCreateReceiverReport(1, Ssrc, DateTimeOffset.UnixEpoch, blocks, out _);
                Assert.Equal(reference.IsValid, created);
                if (created)
                {
                    (uint extendedMax, int lost, byte fraction) = reference.Report();
                    Assert.Equal(extendedMax, blocks[0].ExtendedHighestSequenceNumberReceived);
                    Assert.Equal(lost, blocks[0].CumulativePacketsLost);
                    Assert.Equal(fraction, blocks[0].FractionLost);
                    compared++;
                }
            }
        }

        Assert.True(compared > 300, $"{compared} reports compared.");
        Assert.True(reference!.Restarts >= 5, $"{reference.Restarts} restarts.");
    }

    /// <summary>
    /// Arrivals with about 5% loss, reordering up to 20 places, lost packets that arrive 70-99 places late (past the
    /// 64-packet duplicate window, within MAX_MISORDER), occasional strays, and sender restarts forward and backward.
    /// No duplicates: the reporter does not count duplicates of recent packets, the reference does.
    /// </summary>
    private static IEnumerable<ushort> GenerateArrivals(Random random, int count)
    {
        var pending = new List<ushort>();
        var emitted = new HashSet<ushort>();
        ushort next = (ushort)random.Next(65_536);
        int produced = 0;
        while (produced < count)
        {
            int roll = random.Next(1_000);
            if (roll < 3)
            {
                // A sender restart, 10000-55000 away (forward or, modulo 2^16, backward).
                foreach (ushort queued in pending)
                {
                    yield return queued;
                    produced++;
                }

                pending.Clear();
                emitted.Clear();
                next = unchecked((ushort)(next + 10_000 + random.Next(45_000)));
            }
            else if (roll < 6)
            {
                yield return unchecked((ushort)(next + 20_000 + random.Next(25_000)));
                produced++;
            }
            else if (roll < 30)
            {
                for (int back = 70; back < 100; back++)
                {
                    ushort late = unchecked((ushort)(next - back));
                    if (!emitted.Contains(late) && !pending.Contains(late) && random.Next(4) == 0)
                    {
                        emitted.Add(late);
                        yield return late;
                        produced++;
                        break;
                    }
                }
            }

            if (random.Next(20) != 0)
            {
                pending.Insert(Math.Max(0, pending.Count - random.Next(4)), next);
                emitted.Add(next);
            }

            next++;
            if (pending.Count > 20 || (pending.Count > 0 && random.Next(3) == 0))
            {
                yield return pending[0];
                pending.RemoveAt(0);
                produced++;
            }
        }
    }

    // RFC 3550 appendix A.3: the loss a call reports as AudioStatistics.LostPackets is expected less received, read without
    // taking the reporting interval a receiver report takes.
    [Fact]
    public void PacketsLost_IsTheCumulativeLoss_AndReadingItDoesNotStartAReportingInterval()
    {
        var reporter = new RtcpReceptionReporter();
        Assert.Equal(0, reporter.PacketsLost);

        Feed(reporter, 500);
        Assert.Equal(0, reporter.PacketsLost);

        FeedRange(reporter, 501, 8);
        Assert.Equal(0, reporter.PacketsLost);

        // 509 to 514 never arrive.
        FeedRange(reporter, 515, 5);
        Assert.Equal(6, reporter.PacketsLost);
        Assert.Equal(6, reporter.PacketsLost);

        Assert.True(TryReport(reporter, out RtcpReceptionReportBlock block));
        Assert.Equal(6, block.CumulativePacketsLost);
        // The first packet is the probation packet and is not counted, so the first interval expects 19 packets.
        Assert.Equal((6 << 8) / 19, block.FractionLost);
        Assert.Equal(6, reporter.PacketsLost);

        // A duplicate never lowers it below zero.
        Feed(reporter, 519);
        Assert.Equal(6, reporter.PacketsLost);
    }

    private static void Feed(RtcpReceptionReporter reporter, ushort sequence) =>
        reporter.OnRtpPacket(Ssrc, sequence, sequence * 160u, sequence * 160u);

    private static void FeedRange(RtcpReceptionReporter reporter, ushort first, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Feed(reporter, unchecked((ushort)(first + i)));
        }
    }

    private static bool TryReport(RtcpReceptionReporter reporter, out RtcpReceptionReportBlock block)
    {
        var blocks = new RtcpReceptionReportBlock[1];
        bool created = reporter.TryCreateReceiverReport(1, Ssrc, DateTimeOffset.UnixEpoch, blocks, out _);
        block = blocks[0];
        return created;
    }

    /// <summary>
    /// A port of RFC 3550 appendix A.1 (<c>init_seq</c>, <c>update_seq</c>) and the loss computation of A.3. The probation
    /// test compares sequence numbers modulo 2^16 (the C code's <c>max_seq + 1</c> promotes to int and misses the wrap).
    /// </summary>
    private sealed class Rfc3550Source
    {
        private const int RtpSeqMod = 1 << 16;
        private const int MaxDropout = 3000;
        private const int MaxMisorder = 100;
        private const int MinSequential = 2;

        private ushort maxSeq;
        private uint cycles;
        private uint baseSeq;
        private uint badSeq;
        private int probation;
        private uint received;
        private uint expectedPrior;
        private uint receivedPrior;

        public Rfc3550Source(ushort seq)
        {
            InitSeq(seq);
            maxSeq = unchecked((ushort)(seq - 1));
            probation = MinSequential;
        }

        public bool IsValid => probation == 0;

        public int Restarts { get; private set; }

        public bool UpdateSeq(ushort seq)
        {
            ushort udelta = unchecked((ushort)(seq - maxSeq));
            if (probation > 0)
            {
                if (seq == unchecked((ushort)(maxSeq + 1)))
                {
                    probation--;
                    maxSeq = seq;
                    if (probation == 0)
                    {
                        InitSeq(seq);
                        received++;
                        return true;
                    }
                }
                else
                {
                    probation = MinSequential - 1;
                    maxSeq = seq;
                }

                return false;
            }
            else if (udelta < MaxDropout)
            {
                if (seq < maxSeq)
                {
                    cycles += RtpSeqMod;
                }

                maxSeq = seq;
            }
            else if (udelta <= RtpSeqMod - MaxMisorder)
            {
                if (seq == badSeq)
                {
                    InitSeq(seq);
                    Restarts++;
                }
                else
                {
                    badSeq = (uint)((seq + 1) & (RtpSeqMod - 1));
                    return false;
                }
            }

            received++;
            return true;
        }

        public (uint ExtendedMax, int Lost, byte Fraction) Report()
        {
            uint extendedMax = cycles + maxSeq;
            uint expected = extendedMax - baseSeq + 1;
            long lost = (long)expected - received;
            int clamped = (int)Math.Clamp(lost, -8_388_608, 8_388_607);
            uint expectedInterval = expected - expectedPrior;
            expectedPrior = expected;
            uint receivedInterval = received - receivedPrior;
            receivedPrior = received;
            long lostInterval = (long)expectedInterval - receivedInterval;
            // The C code stores 256 (all of an interval lost) in a u_int8; the 8-bit field saturates at 255 instead.
            byte fraction = expectedInterval == 0 || lostInterval <= 0 ? (byte)0 : (byte)Math.Min(255, (lostInterval << 8) / expectedInterval);
            return (extendedMax, clamped, fraction);
        }

        private void InitSeq(ushort seq)
        {
            baseSeq = seq;
            maxSeq = seq;
            badSeq = RtpSeqMod + 1;
            cycles = 0;
            received = 0;
            receivedPrior = 0;
            expectedPrior = 0;
        }
    }
}
