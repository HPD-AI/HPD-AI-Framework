#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>A controller on a fake clock with helpers to send packets and build feedback.</summary>
internal sealed class ControllerRig
{
    public const long RemoteOffset = 900_000_000;

    private long sequence = 1;
    private readonly Dictionary<long, (long SendTicks, uint Ssrc, ushort RtpSequence, int Size)> sent = [];

    public ControllerRig(CongestionControllerOptions? options = null)
    {
        Clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
        Clock.Advance(TimeSpan.FromSeconds(1));
        Controller = new CongestionController((options ?? new CongestionControllerOptions()) with { TimeProvider = Clock });
    }

    public ManualTimeProvider Clock { get; }

    public CongestionController Controller { get; }

    public long Now => Clock.GetTimestamp();

    public long NextSequence => sequence;

    public void Advance(TimeSpan by) => Clock.Advance(by);

    /// <summary>Takes a transport sequence number without sending (the sequencer numbered it and the send failed).</summary>
    public long Skip() => sequence++;

    /// <summary>Sends one packet now and returns its transport sequence.</summary>
    public long Send(int size = 1000, uint ssrc = 1, CongestionPacketClass packetClass = CongestionPacketClass.Video, int cluster = 0)
    {
        long number = sequence++;
        ushort rtp = (ushort)number;
        Controller.OnPacketSent(new SentPacketInfo
        {
            TransportSequence = number,
            Ssrc = ssrc,
            RtpSequence = rtp,
            SendTicks = Now,
            SizeBytes = size,
            Class = packetClass,
            ProbeClusterId = cluster,
        });
        sent[number] = (Now, ssrc, rtp, size);
        return number;
    }

    /// <summary>Builds the observation of a sent packet received after <paramref name="delay"/> from its send time.</summary>
    public PacketObservation Received(long number, TimeSpan delay) => new()
    {
        TransportSequence = number,
        Ssrc = sent[number].Ssrc,
        RtpSequence = sent[number].RtpSequence,
        Received = true,
        ArrivalTicks = sent[number].SendTicks + delay.Ticks + RemoteOffset,
    };

    public PacketObservation Lost(long number) => new()
    {
        TransportSequence = number,
        Ssrc = sent[number].Ssrc,
        RtpSequence = sent[number].RtpSequence,
        Received = false,
    };

    /// <summary>Sends <paramref name="count"/> packets 10 ms apart, all arriving 25 ms after they left, and delivers their feedback 30 ms after the last.</summary>
    public void SteadyRound(int count = 10, int size = 1000, Func<long, bool>? lose = null)
    {
        var observations = new List<PacketObservation>();
        for (int i = 0; i < count; i++)
        {
            long number = Send(size);
            observations.Add(lose is not null && lose(number) ? Lost(number) : Received(number, TimeSpan.FromMilliseconds(25)));
            Advance(TimeSpan.FromMilliseconds(10));
        }

        Advance(TimeSpan.FromMilliseconds(20));
        Controller.OnTransportFeedback(observations.ToArray(), Now);
    }
}

public sealed class CongestionControllerTests
{
    [Fact]
    public void Options_AreValidatedUpFront()
    {
        Assert.Throws<ArgumentException>(() => new CongestionController(new CongestionControllerOptions { MinBitrate = 100_000, MaxBitrate = 50_000 }));
        Assert.Throws<ArgumentException>(() => new CongestionController(new CongestionControllerOptions { StartBitrate = 1_000_000, MaxBitrate = 500_000 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CongestionController(new CongestionControllerOptions { MinBitrate = 10 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CongestionController(new CongestionControllerOptions { StartBitrate = 1000, MinBitrate = 5000 }));
        Assert.Throws<ArgumentNullException>(() => new CongestionController(null!));
    }

    [Fact]
    public void BeforeAnyFeedback_TheTargetIsTheStartRateAndTheStateIsNoFeedback()
    {
        var rig = new ControllerRig();
        CongestionState state = rig.Controller.State;
        Assert.Equal(300_000, state.TargetBitrate);
        Assert.Equal(BandwidthState.NoFeedback, state.State);
        Assert.Equal(BandwidthLimit.Start, state.Limit);
        Assert.False(state.HasFeedback);
    }

    [Fact]
    public void FirstFeedback_LeavesTheNoFeedbackState()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        Assert.True(rig.Controller.State.HasFeedback);
        Assert.NotEqual(BandwidthState.NoFeedback, rig.Controller.State.State);
        Assert.Equal(1, rig.Controller.State.FeedbackReports);
    }

    [Fact]
    public void PacingRate_IsOnePointOneTimesTheTargetWithFeedbackAndTwoPointFiveWithout()
    {
        var with = new ControllerRig();
        Assert.Equal(330_000, with.Controller.Process(with.Now).PacingBitrate);

        var without = new ControllerRig(new CongestionControllerOptions { CongestionFeedbackNegotiated = false });
        Assert.Equal(750_000, without.Controller.Process(without.Now).PacingBitrate);
    }

    [Fact]
    public void PacingRate_UsesTheMinimumAllocatableWhenItIsLarger()
    {
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 500_000, MaxAllocatableBitrate = 1_000_000 });
        CongestionUpdate update = rig.Controller.Process(rig.Now);

        // The target is raised to the allocator's minimum, and the pacing rate is that times 1.1.
        Assert.Equal(500_000, update.TargetBitrate);
        Assert.Equal(550_000, update.PacingBitrate);
    }

    [Fact]
    public void AllocationLimits_CapTheTargetAtTwiceTheMaximum()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 300_000 });
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 100_000 });
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        Assert.Equal(200_000, update.TargetBitrate);
        Assert.Equal(BandwidthLimit.Start, rig.Controller.State.Limit);
    }

    // An audio-only connection: its packets are reported by nobody, and more senders join than it began with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutFeedback_ALargerMaximumGivesBackWhatTheSmallerOneTook(bool hadVideo)
    {
        AllocationLimits Senders(long maximum) => new() { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = maximum };
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 300_000 });
        if (hadVideo)
        {
            rig.Controller.OnAllocationLimits(Senders(4_000_000));
            for (int i = 0; i < 20; i++)
            {
                rig.SteadyRound();
                rig.Controller.Process(rig.Now);
            }
        }

        rig.Controller.OnAllocationLimits(Senders(40_000));
        Assert.Equal(80_000, rig.Controller.Process(rig.Now).TargetBitrate);
        rig.Advance(TimeSpan.FromSeconds(3));
        rig.Controller.Process(rig.Now);

        rig.Controller.OnAllocationLimits(Senders(145_000));
        long joined = rig.Controller.Process(rig.Now).TargetBitrate;
        Assert.InRange(joined, 145_000, 290_000);

        rig.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(joined, rig.Controller.Process(rig.Now).TargetBitrate);
    }

    [Fact]
    public void WithoutFeedback_ALargerMaximumLeavesATargetThatLossLowered()
    {
        AllocationLimits Senders(long maximum) => new() { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = maximum };
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 300_000 });
        rig.Controller.OnAllocationLimits(Senders(40_000));
        rig.Controller.Process(rig.Now);
        for (int i = 0; i < 3; i++)
        {
            rig.Advance(TimeSpan.FromSeconds(1));
            rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 25, ExpectedPackets = 50 });
            rig.Controller.Process(rig.Now);
        }

        long lowered = rig.Controller.State.TargetBitrate;
        Assert.True(lowered < 60_000, $"{lowered}");
        rig.Controller.OnAllocationLimits(Senders(145_000));
        Assert.InRange(rig.Controller.Process(rig.Now).TargetBitrate, 1, lowered);
    }

    [Fact]
    public void PaddingRate_IsZeroWithoutAnAskAndTheAskCappedByTheTargetWithOne()
    {
        var rig = new ControllerRig();
        Assert.Equal(0, rig.Controller.Process(rig.Now).PaddingBitrate);
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000, MaxPaddingBitrate = 150_000 });
        Assert.Equal(150_000, rig.Controller.Process(rig.Now).PaddingBitrate);
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000, MaxPaddingBitrate = 900_000 });
        Assert.Equal(300_000, rig.Controller.Process(rig.Now).PaddingBitrate);
    }

    [Fact]
    public void RemoteLimit_CapsTheTargetAndZeroRemovesIt()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        rig.Controller.OnRemoteBitrateLimit(100_000);
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        Assert.Equal(100_000, update.TargetBitrate);
        Assert.Equal(BandwidthLimit.RemoteLimit, rig.Controller.State.Limit);

        rig.Controller.OnRemoteBitrateLimit(0);
        Assert.True(rig.Controller.Process(rig.Now).TargetBitrate > 100_000);
    }

    [Fact]
    public void StartPhase_FollowsTheDelayEstimateButNeverExceedsTheRemoteLimit()
    {
        var rig = new ControllerRig();
        rig.Controller.OnRemoteBitrateLimit(250_000);
        for (int i = 0; i < 5; i++)
        {
            rig.SteadyRound();
        }

        Assert.True(rig.Controller.Process(rig.Now).TargetBitrate <= 250_000);
    }

    [Fact]
    public void Observations_OfPacketsNeverSentOrAlreadyForgotten_AreCountedAsUnmatched()
    {
        var rig = new ControllerRig();
        long number = rig.Send();
        rig.Advance(TimeSpan.FromMilliseconds(20));
        PacketObservation[] observations =
        [
            rig.Received(number, TimeSpan.FromMilliseconds(10)),
            new PacketObservation { TransportSequence = 9999, Received = true, ArrivalTicks = rig.Now },
        ];
        rig.Controller.OnTransportFeedback(observations, rig.Now);
        Assert.Equal(1, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void ARepeatedObservation_IsADuplicateAndIsNotCountedTwice()
    {
        var rig = new ControllerRig();
        long number = rig.Send();
        rig.Advance(TimeSpan.FromMilliseconds(20));
        PacketObservation observation = rig.Received(number, TimeSpan.FromMilliseconds(10));
        rig.Controller.OnTransportFeedback([observation], rig.Now);
        rig.Controller.OnTransportFeedback([observation], rig.Now + TimeSpan.TicksPerMillisecond);
        Assert.Equal(1, rig.Controller.State.DuplicateObservations);
    }

    [Fact]
    public void ANumberReportedNotSent_IsNotLoss()
    {
        var rig = new ControllerRig();
        long first = rig.Send();
        long second = rig.Skip();
        rig.Controller.OnPacketNotSent(second);
        rig.Advance(TimeSpan.FromMilliseconds(10));

        // Number "second" failed to leave; the next packet takes the number after it.
        long third = rig.Send();
        Assert.Equal(second + 1, third);
        rig.Advance(TimeSpan.FromMilliseconds(30));
        PacketObservation missing = new() { TransportSequence = second, Received = false };
        rig.Controller.OnTransportFeedback([rig.Received(first, TimeSpan.FromMilliseconds(20)), missing, rig.Received(third, TimeSpan.FromMilliseconds(20))], rig.Now);
        Assert.Equal(0, rig.Controller.State.UnmatchedObservations);
        Assert.Equal(0.0, rig.Controller.State.LossFraction);
    }

    [Fact]
    public void ALateArrival_AfterBeingReportedLost_IsStillProcessed()
    {
        var rig = new ControllerRig();
        long a = rig.Send();
        long b = rig.Send();
        rig.Advance(TimeSpan.FromMilliseconds(50));
        rig.Controller.OnTransportFeedback([rig.Received(a, TimeSpan.FromMilliseconds(20)), rig.Lost(b)], rig.Now);
        rig.Advance(TimeSpan.FromMilliseconds(50));
        rig.Controller.OnTransportFeedback([rig.Received(b, TimeSpan.FromMilliseconds(80))], rig.Now);
        Assert.Equal(0, rig.Controller.State.DuplicateObservations);
        Assert.Equal(0, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void SsrcAndRtpSequenceMatching_FindsPacketsWithoutTheTransportSequence()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { Matching = CongestionPacketMatching.SsrcAndRtpSequence });
        long a = rig.Send(ssrc: 11);
        long b = rig.Send(ssrc: 22);
        rig.Advance(TimeSpan.FromMilliseconds(40));
        PacketObservation[] observations =
        [
            new PacketObservation { Ssrc = 11, RtpSequence = (ushort)a, Received = true, ArrivalTicks = rig.Now + ControllerRig.RemoteOffset },
            new PacketObservation { Ssrc = 22, RtpSequence = (ushort)b, Received = true, ArrivalTicks = rig.Now + ControllerRig.RemoteOffset },
            new PacketObservation { Ssrc = 33, RtpSequence = 1, Received = true, ArrivalTicks = rig.Now },
        ];
        rig.Controller.OnTransportFeedback(observations, rig.Now);
        Assert.Equal(1, rig.Controller.State.UnmatchedObservations);
        Assert.True(rig.Controller.State.HasFeedback);
    }

    [Fact]
    public void SendHistory_GrowsWithThePacketRateAndStillMatchesOldPackets()
    {
        var rig = new ControllerRig();
        var observations = new List<PacketObservation>();
        for (int i = 0; i < 3000; i++)
        {
            long number = rig.Send(200);
            observations.Add(rig.Received(number, TimeSpan.FromMilliseconds(30)));
            rig.Advance(TimeSpan.FromMilliseconds(1));
        }

        rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now);
        Assert.Equal(0, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void SendHistory_ForgetsPacketsOlderThanTenSeconds()
    {
        var rig = new ControllerRig();
        long old = rig.Send();
        for (int i = 0; i < 60; i++)
        {
            rig.Advance(TimeSpan.FromMilliseconds(250));
            rig.Send();
        }

        rig.Controller.OnTransportFeedback([rig.Received(old, TimeSpan.FromMilliseconds(30))], rig.Now);
        Assert.Equal(1, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void SendHistory_MaintainsAFullRingOfThirtyTwoThousandEntries()
    {
        var rig = new ControllerRig();
        for (int i = 0; i < 40_000; i++)
        {
            rig.Send(100);
        }

        // 40,000 packets in one instant: only the last 32,768 can be matched.
        rig.Controller.OnTransportFeedback([rig.Received(1, TimeSpan.FromMilliseconds(30)), rig.Received(39_999, TimeSpan.FromMilliseconds(30))], rig.Now + TimeSpan.TicksPerMillisecond * 40);
        Assert.Equal(1, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void LossFromFeedback_ByteWeightedOverTheLastSecond_IsTheReportedFraction()
    {
        var rig = new ControllerRig();

        // Ten rounds with 15% loss: 100 packets in the last second, the window has more than 20.
        for (int i = 0; i < 20; i++)
        {
            rig.SteadyRound(10, 1000, number => number % 20 < 3);
            rig.Controller.Process(rig.Now);
        }

        Assert.InRange(rig.Controller.State.LossFraction, 0.10, 0.20);
    }

    [Fact]
    public void LossThatLasts_WithFeedback_LowersTheTarget_AndTheLimitIsLoss()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 1_000_000 });
        var random = new Random(1);
        for (int i = 0; i < 30; i++)
        {
            rig.SteadyRound(30, 1000, _ => random.NextDouble() < 0.3);
            rig.Controller.Process(rig.Now);
        }

        CongestionState state = rig.Controller.State;
        Assert.True(state.TargetBitrate < 1_000_000, $"{state.TargetBitrate}");
        Assert.Equal(BandwidthLimit.Loss, state.Limit);
    }

    [Fact]
    public void OneBurstOfLoss_WithFeedback_DoesNotKeepCutting()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 1_000_000 });
        for (int i = 0; i < 10; i++)
        {
            rig.SteadyRound(30);
            rig.Controller.Process(rig.Now);
        }

        long before = rig.Controller.State.TargetBitrate;
        rig.SteadyRound(30, lose: static number => number % 2 == 0);
        rig.Controller.Process(rig.Now);
        rig.SteadyRound(30);
        long lowest = rig.Controller.Process(rig.Now).TargetBitrate;
        for (int round = 0; round < 10; round++)
        {
            rig.SteadyRound(30);
            long target = rig.Controller.Process(rig.Now).TargetBitrate;
            Assert.True(target >= lowest, $"round {round}: cut again, {lowest} to {target}, {before} before the burst");
        }
    }

    [Fact]
    public void State_GivesTheLossAndTheRoundTripOfTheFeedback_AndARouteChangeForgetsThem()
    {
        var rig = new ControllerRig();
        Assert.Equal((0.0, TimeSpan.Zero), (rig.Controller.State.FeedbackLossFraction, rig.Controller.State.FeedbackRoundTripTime));

        // Five packets, too few for the loss statistic, one of them lost. The last arrived 25 ms after it left, and the report came 30 ms after it left.
        rig.SteadyRound(5, lose: static number => number == 1);
        CongestionState state = rig.Controller.State;
        Assert.Equal(0.2, state.FeedbackLossFraction, 9);
        Assert.Equal(TimeSpan.FromMilliseconds(30), state.FeedbackRoundTripTime);
        Assert.Equal(0.0, state.LossFraction);

        rig.Controller.OnNetworkRouteChanged();
        Assert.Equal((0.0, TimeSpan.Zero), (rig.Controller.State.FeedbackLossFraction, rig.Controller.State.FeedbackRoundTripTime));
    }

    [Fact]
    public void AProbeResult_LetsTheAcknowledgedRateMoveFaster()
    {
        long Acknowledged(bool probed)
        {
            var rig = new ControllerRig();
            rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
            int cluster = rig.Controller.Process(rig.Now).GetProbeCluster(0).Id;
            for (int i = 0; i < 10; i++)
            {
                rig.SteadyRound(10, 250);
            }

            var observations = new List<PacketObservation>();
            for (int i = 0; i < 10; i++)
            {
                observations.Add(rig.Received(rig.Send(1000, cluster: probed ? cluster : 0), TimeSpan.FromMilliseconds(25)));
                rig.Advance(TimeSpan.FromMilliseconds(10));
            }

            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now);
            rig.SteadyRound(20);
            return rig.Controller.State.AcknowledgedBitrate;
        }

        long with = Acknowledged(probed: true);
        long without = Acknowledged(probed: false);
        Assert.True(with > without, $"{with} with a probe result, {without} without");
    }

    // Only what a probe cannot have measured: the senders are turned down, the estimate stays, and the probe asked for when they are
    // turned up again is sized from the capped target, far below that estimate.
    [Theory]
    [InlineData(10, true)]      // received as fast as it was sent: the path carries at least that much, and says nothing of more
    [InlineData(20, false)]     // received at half the rate it was sent: the path is what it delivered
    public void AProbeSlowerThanTheEstimate_LowersItOnlyWhenThePathDidNotKeepUp(int arrivalMilliseconds, bool kept)
    {
        var rig = new ControllerRig();
        AllocationLimits Senders(long maximum) => new() { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = maximum };
        void Probe(int cluster, int sendMicroseconds, int receiveMicroseconds)
        {
            var observations = new List<PacketObservation>();
            long first = 0;
            for (int i = 0; i < 20; i++)
            {
                long number = rig.Send(1000, cluster: cluster);
                first = i == 0 ? rig.Now : first;
                long arrival = first + (i * TimeSpan.TicksPerMicrosecond * receiveMicroseconds) + (TimeSpan.TicksPerMillisecond * 25);
                observations.Add(rig.Received(number, TimeSpan.Zero) with { ArrivalTicks = arrival + ControllerRig.RemoteOffset });
                rig.Advance(TimeSpan.FromMicroseconds(sendMicroseconds));
            }

            rig.Advance(TimeSpan.FromMilliseconds(50));
            rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now);
            rig.Controller.Process(rig.Now);
        }

        // 8 Mbit/s are found.
        rig.Controller.OnAllocationLimits(Senders(4_000_000));
        Probe(rig.Controller.Process(rig.Now).GetProbeCluster(0).Id, 1000, 1000);
        for (int i = 0; i < 30; i++)
        {
            rig.SteadyRound();
            rig.Controller.Process(rig.Now);
        }

        long found = rig.Controller.State.TargetBitrate;
        Assert.True(found > 4_000_000, $"The estimate reached only {found}.");

        rig.Controller.OnAllocationLimits(Senders(250_000));
        rig.SteadyRound();
        rig.Controller.Process(rig.Now);
        Assert.Equal(500_000, rig.Controller.State.TargetBitrate);

        rig.Controller.OnAllocationLimits(Senders(3_200_000));
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        Assert.True(update.ProbeClusterCount > 0, "No probe for the senders that came back.");

        // 0.8 Mbit/s.
        Probe(update.GetProbeCluster(0).Id, 10_000, arrivalMilliseconds * 1000);
        for (int i = 0; i < 3; i++)
        {
            rig.SteadyRound();
            rig.Controller.Process(rig.Now);
        }

        long after = rig.Controller.State.TargetBitrate;
        Assert.True(kept ? after > 3_200_000 : after < 1_000_000, $"The target is {after}.");
    }

    // A path with one queue at a bottleneck: each packet leaves it a service time after the one before, and takes 10 ms more.
    private sealed class Bottleneck
    {
        private readonly Queue<(long Number, long Arrival)> travelling = new();
        private long free;
        private long nextSend;
        private int sinceReport;

        public Bottleneck()
        {
            Rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 1_000_000 });
            Rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 2_000_000 });
        }

        public ControllerRig Rig { get; }

        /// <summary>The clusters issued in the last <see cref="Run"/> calls.</summary>
        public int Clusters { get; set; }

        /// <summary>1,000 B packets at <paramref name="rate"/> (the target when null, and never above 1 Mbit/s), feedback and a timer call every 100 ms.</summary>
        public void Run(TimeSpan duration, long capacity, long? rate = null, Func<bool>? until = null)
        {
            long end = Rig.Now + duration.Ticks;
            while (Rig.Now < end && until?.Invoke() != true)
            {
                if (Rig.Now >= nextSend)
                {
                    long number = Rig.Send();
                    free = Math.Max(free, Rig.Now) + 8_000L * TimeSpan.TicksPerSecond / capacity;
                    travelling.Enqueue((number, free + TimeSpan.TicksPerMillisecond * 10));
                    nextSend = Rig.Now + 8_000L * TimeSpan.TicksPerSecond / (rate ?? Math.Min(Rig.Controller.State.TargetBitrate, 1_000_000));
                }

                Rig.Advance(TimeSpan.FromMilliseconds(1));
                if (++sinceReport < 100)
                {
                    continue;
                }

                sinceReport = 0;
                var observations = new List<PacketObservation>();
                while (travelling.TryPeek(out var packet) && packet.Arrival <= Rig.Now)
                {
                    travelling.Dequeue();
                    observations.Add(Rig.Received(packet.Number, TimeSpan.Zero) with { ArrivalTicks = packet.Arrival + ControllerRig.RemoteOffset });
                }

                Rig.Controller.OnTransportFeedback(observations.ToArray(), Rig.Now);
                Clusters += Rig.Controller.Process(Rig.Now).ProbeClusterCount;
            }
        }
    }

    [Fact]
    public void AtTheEndOfADrain_TheDelayBasedEstimateIsAt085OfTheDeliveredRate()
    {
        var path = new Bottleneck();
        path.Run(TimeSpan.FromSeconds(8), 2_000_000);

        // The path falls to 300 kbit/s. The sender goes on at 1 Mbit/s for 300 ms and then at the new capacity, so the queue stands and
        // the drain ends at its 5 s. The delay-based estimate has risen again meanwhile.
        path.Run(TimeSpan.FromMilliseconds(300), 300_000, rate: 1_000_000);
        path.Run(TimeSpan.FromSeconds(1), 300_000, rate: 300_000);
        Assert.InRange(path.Rig.Controller.State.TargetBitrate, 1, 190_000);
        path.Run(TimeSpan.FromSeconds(6), 300_000, rate: 300_000, until: () => path.Rig.Controller.State.TargetBitrate > 190_000);

        // 0.85 of the delivered rate, which is 320 kbit/s at the most here: whole packets in 300 ms.
        Assert.InRange(path.Rig.Controller.State.TargetBitrate, 200_000, 272_000);
    }

    // With every video paused, padding is all that is sent. Were it to stop here, no feedback would come to end the overuse.
    [Fact]
    public void APathThatIsOverused_OrWhoseQueueDrains_IsStillPadded()
    {
        var path = new Bottleneck();
        path.Rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 2_000_000, MaxPaddingBitrate = 150_000 });
        path.Run(TimeSpan.FromSeconds(8), 2_000_000);

        void Padded()
        {
            CongestionState state = path.Rig.Controller.State;
            Assert.Equal(Math.Min(150_000, state.TargetBitrate), state.PaddingBitrate);
        }

        path.Run(TimeSpan.FromSeconds(1), 300_000, rate: 1_000_000, until: () => path.Rig.Controller.State.State == BandwidthState.Decreasing);
        Assert.Equal(BandwidthState.Decreasing, path.Rig.Controller.State.State);
        Padded();
        path.Run(TimeSpan.FromSeconds(1), 300_000);
        path.Run(TimeSpan.FromSeconds(1), 300_000, rate: 300_000);
        Assert.InRange(path.Rig.Controller.State.TargetBitrate, 1, 190_000);
        Padded();
    }

    [Fact]
    public void WhileAQueueDrains_NoProbeIsAskedFor()
    {
        // The sender does not follow the target but sends at the new capacity: the queue stands, and the delay detector sees nothing.
        var path = new Bottleneck();
        path.Run(TimeSpan.FromSeconds(8), 2_000_000);
        path.Run(TimeSpan.FromSeconds(1), 300_000);
        path.Run(TimeSpan.FromSeconds(2), 300_000, rate: 300_000);
        Assert.InRange(path.Rig.Controller.State.TargetBitrate, 1, 190_000);
        Assert.Equal(BandwidthLimit.Delay, path.Rig.Controller.State.Limit);

        // A larger allocation asks for a probe at once, but not into the queue.
        path.Rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 4_000_000 });
        Assert.Equal(0, path.Rig.Controller.Process(path.Rig.Now).ProbeClusterCount);

        // After the drain, which ends at 5 s with the queue still there, the same is asked for.
        path.Run(TimeSpan.FromSeconds(4), 300_000, rate: 300_000);
        path.Rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 6_000_000 });
        Assert.True(path.Rig.Controller.Process(path.Rig.Now).ProbeClusterCount > 0, "no probe after the drain either");
    }

    [Fact]
    public void WhileAQueueDrains_TheLimitIsTheDelay_ThoughTheRoundTripIsPastTheBackOffs()
    {
        // A sender that does not follow the target builds a queue of more than 3 s, past the RTT back-off's limit, within the drain.
        var path = new Bottleneck();
        path.Run(TimeSpan.FromSeconds(8), 2_000_000);
        path.Run(TimeSpan.FromMilliseconds(4800), 300_000, rate: 1_000_000);
        Assert.True(path.Rig.Controller.State.FeedbackRoundTripTime > TimeSpan.FromSeconds(3), $"{path.Rig.Controller.State.FeedbackRoundTripTime}");
        Assert.InRange(path.Rig.Controller.State.TargetBitrate, 1, 190_000);
        Assert.Equal(BandwidthLimit.Delay, path.Rig.Controller.State.Limit);
    }

    [Fact]
    public void TheFirstFeedback_EndsTheReportRule_UntilTheRouteChanges()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        long target = rig.Controller.State.TargetBitrate;
        for (int i = 0; i < 3; i++)
        {
            rig.Advance(TimeSpan.FromSeconds(1));
            rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 60, ExpectedPackets = 100 });
        }

        Assert.Equal(target, rig.Controller.State.TargetBitrate);

        rig.Controller.OnNetworkRouteChanged();
        rig.Advance(TimeSpan.FromSeconds(1));
        rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 60, ExpectedPackets = 100 });
        Assert.True(rig.Controller.State.TargetBitrate < 300_000, $"{rig.Controller.State.TargetBitrate}");
    }

    [Fact]
    public void AfterTheFeedbackLossHalving_TheModelStartsFromTheHalvedRate_AndDoesNotJumpBack()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 2_000_000 });
        // Rounds of 120 ms: the 21st closes an observation of the loss model.
        for (int i = 0; i < 21; i++)
        {
            rig.SteadyRound();
            rig.Controller.Process(rig.Now);
        }

        long before = rig.Controller.State.TargetBitrate;
        long unreported = rig.Send(100, 2, CongestionPacketClass.Audio);
        for (int i = 0; i < 70; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        long halved = rig.Controller.State.TargetBitrate;
        Assert.InRange(halved, before / 2 - 1, before / 2 + 1);

        // The first report back says only that a packet of before the silence was lost: it says nothing about the rate, and closes
        // no observation.
        rig.Controller.OnTransportFeedback([rig.Lost(unreported)], rig.Now);
        Assert.Equal(halved, rig.Controller.Process(rig.Now).TargetBitrate);

        for (int i = 0; i < 10; i++)
        {
            rig.SteadyRound();
            long target = rig.Controller.Process(rig.Now).TargetBitrate;
            Assert.True(target < before * 3 / 4, $"round {i}: {halved} to {target}, {before} before the silence");
        }
    }

    // Design V-S8 section 5.4: the estimate halves from one second of silence on, before the path counts as silent, and returns.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterSendingWasHeld_TheTargetIsThatFromBeforeTheSilence_OnTheSamePath_AndTheStartRateOnANewOne(bool newPath)
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 2_000_000 });
        for (int i = 0; i < 21; i++)
        {
            rig.SteadyRound();
            rig.Controller.Process(rig.Now);
        }

        long before = rig.Controller.State.TargetBitrate;
        long unreported = rig.Send(100, 2, CongestionPacketClass.Audio);
        for (int i = 0; i < 400; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        Assert.True(rig.Controller.State.TargetBitrate < before / 8, $"{rig.Controller.State.TargetBitrate} of {before}");

        // Nothing is sent for a long while; a late report of what was lost meanwhile changes nothing.
        rig.Advance(TimeSpan.FromSeconds(20));
        rig.Controller.OnTransportFeedback([rig.Lost(unreported)], rig.Now);
        if (newPath)
        {
            rig.Controller.OnNetworkRouteChanged();
        }

        rig.Controller.OnSendingReleased(rig.Now);

        long expected = newPath ? 2_000_000 : before;
        Assert.InRange(rig.Controller.Process(rig.Now).TargetBitrate, expected - 1, expected + 1);
    }

    [Fact]
    public void WhileTheLossModelTriesAHigherRate_ThePaddingRateIsTheTarget()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { StartBitrate = 1_000_000 });
        var random = new Random(1);
        for (int i = 0; i < 30; i++)
        {
            rig.SteadyRound(30, 1000, _ => random.NextDouble() < 0.3);
            rig.Controller.Process(rig.Now);
        }

        Assert.Equal(BandwidthLimit.Loss, rig.Controller.State.Limit);
        Assert.Equal(0, rig.Controller.Process(rig.Now).PaddingBitrate);

        // The loss ends. No sender asks for padding, yet the rising rate is padded up to the target.
        int padded = 0;
        for (int i = 0; i < 40; i++)
        {
            rig.SteadyRound(30);
            CongestionUpdate update = rig.Controller.Process(rig.Now);
            if (update.PaddingBitrate != 0)
            {
                Assert.Equal(update.TargetBitrate, update.PaddingBitrate);
                Assert.Equal(update.TargetBitrate, rig.Controller.State.PaddingBitrate);
                padded++;
            }
        }

        Assert.True(padded > 0, "no padding");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Probes_AreNotSentWhileTheLossModelLimits(int lostOfFive)
    {
        // 40 kbit/s of audio: application limited, so a periodic probe is due every 5 s.
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
        var observations = new List<PacketObservation>();
        long issuedWhileLimited = 0;
        long issued = 0;
        for (int i = 0; i < 1000; i++)
        {
            long number = rig.Send(100, 2, CongestionPacketClass.Audio);
            observations.Add(i % 5 < lostOfFive ? rig.Lost(number) : rig.Received(number, TimeSpan.FromMilliseconds(25)));
            rig.Advance(TimeSpan.FromMilliseconds(20));
            if (i % 5 == 4)
            {
                rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now);
                observations.Clear();
            }

            int clusters = rig.Controller.Process(rig.Now).ProbeClusterCount;

            // The first six seconds have the start probes, asked for again while none has a result.
            if (i >= 300)
            {
                issued += clusters;
                if (rig.Controller.State.Limit == BandwidthLimit.Loss)
                {
                    issuedWhileLimited += clusters;
                }
            }
        }

        if (lostOfFive == 0)
        {
            Assert.True(issued >= 2, $"{issued} periodic probes in 14 s");
        }
        else
        {
            Assert.Equal(BandwidthLimit.Loss, rig.Controller.State.Limit);
            Assert.Equal(0, issuedWhileLimited);
            Assert.Equal(0, issued);
        }
    }

    [Fact]
    public void TwoPercentLoss_DoesNotDecreaseTheTarget()
    {
        var rig = new ControllerRig();
        long previous = 0;
        for (int i = 0; i < 40; i++)
        {
            rig.SteadyRound(10, 1000, number => number % 50 == 0);
            long target = rig.Controller.Process(rig.Now).TargetBitrate;
            Assert.True(target >= previous, $"The target fell from {previous} to {target} at round {i}.");
            previous = target;
        }
    }

    [Fact]
    public void RtcpReportLoss_IsUsedUntilFeedbackArrives_ThenIgnored()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { CongestionFeedbackNegotiated = false });
        rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 5, ExpectedPackets = 100 });
        Assert.Equal(5 * 256 / 100 / 256.0, rig.Controller.State.LossFraction, 3);

        rig.SteadyRound();
        rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 60, ExpectedPackets = 100 });
        Assert.True(rig.Controller.State.LossFraction < 0.5);
    }

    [Fact]
    public void RtcpReportLoss_OverTenPercent_Decreases()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { CongestionFeedbackNegotiated = false });
        long before = rig.Controller.State.TargetBitrate;
        rig.Advance(TimeSpan.FromSeconds(1));
        rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 30, ExpectedPackets = 100 });
        Assert.True(rig.Controller.State.TargetBitrate < before);
    }

    [Fact]
    public void NoFeedbackWhileSending_HoldsAfterHalfASecond_ThenHalvesOncePerSecond()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        long held = rig.Controller.Process(rig.Now).TargetBitrate;

        // Keep sending a packet every 20 ms with no further feedback.
        long Run(TimeSpan span)
        {
            long end = rig.Now + span.Ticks;
            long target = 0;
            while (rig.Now < end)
            {
                rig.Send(100, 2, CongestionPacketClass.Audio);
                rig.Advance(TimeSpan.FromMilliseconds(20));
                target = rig.Controller.Process(rig.Now).TargetBitrate;
            }

            return target;
        }

        // The last feedback arrived about 30 ms after the round; hold begins 500 ms after it.
        Run(TimeSpan.FromMilliseconds(400));
        Assert.NotEqual(BandwidthState.NoFeedback, rig.Controller.State.State);
        Run(TimeSpan.FromMilliseconds(200));
        Assert.Equal(BandwidthState.NoFeedback, rig.Controller.State.State);
        Assert.Equal(held, rig.Controller.State.TargetBitrate);

        // After a second of silence the target halves, and again each further second.
        long afterOneSecond = Run(TimeSpan.FromMilliseconds(500));
        Assert.Equal(held / 2, afterOneSecond);
        long afterTwoSeconds = Run(TimeSpan.FromSeconds(1));
        Assert.Equal(held / 4, afterTwoSeconds);

        // It never goes below the minimum.
        long floor = Run(TimeSpan.FromSeconds(30));
        Assert.Equal(5_000, floor);
    }

    [Fact]
    public void NoFeedback_ForPacketsThePeerDoesNotReport_ChangesNothing()
    {
        // The video paused and the voice goes on, whose arrival the peer never reports: silence is what is expected.
        var rig = new ControllerRig();
        for (int i = 0; i < 20; i++)
        {
            rig.SteadyRound();
        }

        long held = rig.Controller.Process(rig.Now).TargetBitrate;
        for (int i = 0; i < 1500; i++)
        {
            rig.Controller.OnUnreportedPacketSent(rig.Now, 100);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        Assert.NotEqual(BandwidthState.NoFeedback, rig.Controller.State.State);
        Assert.Equal(held, rig.Controller.State.TargetBitrate);

        // What the voice sent in the 30 s is no burst of the first video packet after it.
        long before = rig.Controller.State.AcknowledgedBitrate;
        rig.SteadyRound();
        Assert.InRange(rig.Controller.State.AcknowledgedBitrate, 0, before * 3 / 2);
    }

    [Fact]
    public void PacketsThePeerDoesNotReport_CountInTheAcknowledgedRate()
    {
        long Acknowledged(int unreported)
        {
            var rig = new ControllerRig();
            for (int round = 0; round < 40; round++)
            {
                var observations = new List<PacketObservation>();
                for (int i = 0; i < 10; i++)
                {
                    if (unreported > 0)
                    {
                        rig.Controller.OnUnreportedPacketSent(rig.Now, unreported);
                    }

                    observations.Add(rig.Received(rig.Send(500), TimeSpan.FromMilliseconds(25)));
                    rig.Advance(TimeSpan.FromMilliseconds(10));
                }

                rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now + TimeSpan.FromMilliseconds(20).Ticks);
            }

            return rig.Controller.State.AcknowledgedBitrate;
        }

        // 500 bytes every 10 ms is 400 kbit/s, with as much again unreported 800 kbit/s.
        Assert.InRange(Acknowledged(0), 380_000, 420_000);
        Assert.InRange(Acknowledged(500), 760_000, 840_000);
    }

    [Fact]
    public void NoFeedback_NoHalvingWithoutANegotiatedMechanism()
    {
        var rig = new ControllerRig(new CongestionControllerOptions { CongestionFeedbackNegotiated = false });
        for (int i = 0; i < 300; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        Assert.Equal(300_000, rig.Controller.State.TargetBitrate);
    }

    [Fact]
    public void NoFeedback_NotWhileIdle()
    {
        // Silence does not count when nothing is being sent: after the sender pauses there is nothing to report on.
        var rig = new ControllerRig();
        rig.SteadyRound();
        long held = rig.Controller.Process(rig.Now).TargetBitrate;
        rig.Advance(TimeSpan.FromSeconds(10));
        rig.Controller.Process(rig.Now);
        Assert.NotEqual(BandwidthState.NoFeedback, rig.Controller.State.State);
        Assert.Equal(held, rig.Controller.State.TargetBitrate);
    }

    [Fact]
    public void FeedbackResuming_EndsTheHoldAndTheNormalRulesApplyFromTheHeldValue()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        for (int i = 0; i < 100; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        long halved = rig.Controller.State.TargetBitrate;
        Assert.True(halved < 300_000);
        Assert.Equal(BandwidthState.NoFeedback, rig.Controller.State.State);

        for (int i = 0; i < 10; i++)
        {
            rig.SteadyRound();
            rig.Controller.Process(rig.Now);
        }

        Assert.NotEqual(BandwidthState.NoFeedback, rig.Controller.State.State);
        Assert.True(rig.Controller.State.TargetBitrate >= halved);
    }

    [Fact]
    public void RouteChange_RestartsFromTheStartRate()
    {
        var rig = new ControllerRig();
        rig.Controller.OnRemoteBitrateLimit(100_000);
        for (int i = 0; i < 5; i++)
        {
            rig.SteadyRound();
        }

        rig.Controller.OnNetworkRouteChanged();
        CongestionState state = rig.Controller.State;
        Assert.Equal(300_000, state.TargetBitrate);
        Assert.False(state.HasFeedback);
        Assert.Equal(BandwidthState.NoFeedback, state.State);
        Assert.Equal(BandwidthLimit.Start, state.Limit);

        // Observations of packets sent before the change no longer match.
        rig.Controller.OnTransportFeedback([new PacketObservation { TransportSequence = 1, Received = true, ArrivalTicks = rig.Now }], rig.Now);
        Assert.Equal(1, rig.Controller.State.UnmatchedObservations);
    }

    [Fact]
    public void RouteChange_KeepsTheAllocationLimits()
    {
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 500_000, MaxAllocatableBitrate = 2_000_000 });
        rig.Controller.OnNetworkRouteChanged();
        Assert.Equal(500_000, rig.Controller.Process(rig.Now).TargetBitrate);
    }

    [Fact]
    public void RoundTripTime_IsReportedAndIgnoredWhenNotPositive()
    {
        var rig = new ControllerRig();
        rig.Controller.OnRoundTripTime(TimeSpan.FromMilliseconds(80));
        rig.Controller.OnRoundTripTime(TimeSpan.Zero);
        rig.Controller.OnRoundTripTime(TimeSpan.FromMilliseconds(-5));
        Assert.Equal(TimeSpan.FromMilliseconds(80), rig.Controller.State.RoundTripTime);
    }

    [Fact]
    public void InitialProbe_IsIssuedWhenTheMaximumAllocationFirstExceedsTheStartRate()
    {
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        Assert.Equal(2, update.ProbeClusterCount);
        Assert.Equal(900_000, update.GetProbeCluster(0).TargetBitrate);
        Assert.Equal(1_800_000, update.GetProbeCluster(1).TargetBitrate);
        Assert.Equal(BandwidthState.NoFeedback, rig.Controller.State.State);

        // The clusters are delivered once.
        Assert.Equal(0, rig.Controller.Process(rig.Now).ProbeClusterCount);
        Assert.Equal(2, rig.Controller.State.ProbeClustersIssued);
    }

    [Fact]
    public void AudioOnlyAllocation_NeverProbesAndNeverPads()
    {
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 32_000 });
        for (int i = 0; i < 100; i++)
        {
            rig.SteadyRound(5, 100);
            CongestionUpdate update = rig.Controller.Process(rig.Now);
            Assert.Equal(0, update.ProbeClusterCount);
            Assert.Equal(0, update.PaddingBitrate);
        }
    }

    [Fact]
    public void ProbeCopyHelpers_ValidateTheirArguments()
    {
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        Assert.Throws<ArgumentOutOfRangeException>(() => update.GetProbeCluster(2));
        Assert.Throws<ArgumentException>(() => update.CopyProbeClustersTo(new ProbeClusterConfig[1]));
        var all = new ProbeClusterConfig[2];
        update.CopyProbeClustersTo(all);
        Assert.Equal(900_000, all[0].TargetBitrate);
    }

    [Fact]
    public void Process_ReportsAChangeOnlyWhenSomethingChanged()
    {
        var rig = new ControllerRig();
        rig.Controller.Process(rig.Now);
        Assert.False(rig.Controller.Process(rig.Now).Changed);
        rig.Controller.OnRemoteBitrateLimit(100_000);
        Assert.True(rig.Controller.Process(rig.Now).Changed);
        Assert.False(rig.Controller.Process(rig.Now).Changed);
    }

    [Fact]
    public void ProbeResult_RaisesTheTargetToTheMeasuredRate()
    {
        // A probe cluster at 900 kbit/s on a path that carries it: 5 packets of 1,200 B sent every 10.67 ms arrive at the same spacing.
        var rig = new ControllerRig();
        rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
        CongestionUpdate update = rig.Controller.Process(rig.Now);
        int cluster = update.GetProbeCluster(0).Id;
        var observations = new List<PacketObservation>();
        for (int i = 0; i < 5; i++)
        {
            long number = rig.Send(1200, 1, CongestionPacketClass.Padding, cluster);
            observations.Add(rig.Received(number, TimeSpan.FromMilliseconds(25)));
            rig.Advance(TimeSpan.FromTicks(106_667));
        }

        rig.Advance(TimeSpan.FromMilliseconds(30));
        rig.Controller.OnTransportFeedback(observations.ToArray(), rig.Now);
        rig.Controller.Process(rig.Now);
        Assert.InRange(rig.Controller.State.TargetBitrate, 850_000, 950_000);
    }

    [Fact]
    public void TheSameInputsGiveTheSameOutputs()
    {
        long Run()
        {
            var rig = new ControllerRig();
            rig.Controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000 });
            var random = new Random(7);
            long hash = 17;
            for (int i = 0; i < 300; i++)
            {
                rig.SteadyRound(10, 1000, _ => random.NextDouble() < 0.05);
                CongestionUpdate update = rig.Controller.Process(rig.Now);
                hash = hash * 31 + update.TargetBitrate;
                hash = hash * 31 + update.PacingBitrate;
                hash = hash * 31 + update.ProbeClusterCount;
            }

            return hash;
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public async Task ConcurrentCallers_DoNotCorruptTheController()
    {
        var rig = new ControllerRig();
        using var stop = new CancellationTokenSource();
        Task processing = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                rig.Controller.Process(rig.Now);
                _ = rig.Controller.State;
            }
        });
        Task reports = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                rig.Controller.OnRemoteBitrateLimit(200_000);
                rig.Controller.OnRoundTripTime(TimeSpan.FromMilliseconds(50));
                rig.Controller.OnLossReport(new LossReport { ReceiveTicks = rig.Now, LostPackets = 0, ExpectedPackets = 50 });
            }
        });
        for (int i = 0; i < 200; i++)
        {
            rig.SteadyRound();
        }

        stop.Cancel();
        await processing;
        await reports;
        Assert.True(rig.Controller.State.FeedbackReports > 0);
    }

    [Fact]
    public void SortByArrival_OrdersByArrivalThenSendTime_WhateverTheDisorder()
    {
        var random = new Random(13);
        foreach (int count in new[] { 0, 1, 2, 7, 64, 500 })
        {
            var packets = new AckedPacket[count];
            for (int i = 0; i < count; i++)
            {
                packets[i] = new AckedPacket { ArrivalMicroseconds = random.Next(0, 50), SendMicroseconds = random.Next(0, 1000), Size = i };
            }

            AckedPacket[] expected = [.. packets.OrderBy(packet => packet.ArrivalMicroseconds).ThenBy(packet => packet.SendMicroseconds)];
            CongestionController.SortByArrival(packets);
            Assert.Equal(expected.Select(packet => (packet.ArrivalMicroseconds, packet.SendMicroseconds)), packets.Select(packet => (packet.ArrivalMicroseconds, packet.SendMicroseconds)));
        }
    }

    [Fact]
    public void SortByArrival_HandlesAReversedReportThroughTheHeapSortFallback()
    {
        var packets = new AckedPacket[2000];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = new AckedPacket { ArrivalMicroseconds = packets.Length - i };
        }

        CongestionController.SortByArrival(packets);
        Assert.True(packets.Select(packet => packet.ArrivalMicroseconds).SequenceEqual(Enumerable.Range(1, packets.Length).Select(value => (long)value)));
    }

    [Fact]
    public void RouteChange_WhileSending_DoesNotStartAFeedbackHoldAtOnce()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        for (int i = 0; i < 100; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        rig.Controller.OnNetworkRouteChanged();
        rig.Send(100, 2, CongestionPacketClass.Audio);
        rig.Advance(TimeSpan.FromMilliseconds(20));
        rig.Controller.Process(rig.Now);
        Assert.Equal(300_000, rig.Controller.State.TargetBitrate);
    }

    [Fact]
    public void ANewRoundTripTime_IsReportedAsAChange()
    {
        var rig = new ControllerRig();
        rig.Controller.Process(rig.Now);
        rig.Controller.OnRoundTripTime(TimeSpan.FromMilliseconds(80));
        Assert.True(rig.Controller.Process(rig.Now).Changed);
        rig.Controller.OnRoundTripTime(TimeSpan.FromMilliseconds(80));
        Assert.False(rig.Controller.Process(rig.Now).Changed);
    }
}
