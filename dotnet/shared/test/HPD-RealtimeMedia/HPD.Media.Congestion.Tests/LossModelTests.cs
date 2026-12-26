#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>The loss model of design section 4.3 alone, fed synthetic observations: one feedback of 250 ms of packets each.</summary>
public sealed class LossModelTests
{
    private const long ObservationMicroseconds = 250_000;
    private const long Unbounded = 20_000_000;

    /// <summary>A model and a sender: each step is one observation at a rate, with a share of the packets lost, spread evenly or, with a seed, at random.</summary>
    private sealed class Sender(int? seed = null)
    {
        private readonly Random? random = seed is { } value ? new Random(value) : null;
        private long time = 1_000_000;
        private double lossCarry;
        private bool started;

        public LossModel Model { get; } = new();

        public long Result => Model.Result;

        public LossModelState State => Model.State;

        public void Step(long rate, double loss, long delayBased = Unbounded, long acknowledged = 0, bool inAlr = false)
        {
            int count = (int)Math.Clamp(rate / 8 / 4 / 1000, 10, 2000);
            int size = (int)(rate / 8 / 4 / count);
            var packets = new List<LossPacket>();
            if (!started)
            {
                started = true;
                packets.Add(new LossPacket { SendMicroseconds = time, Size = 1 });
            }

            for (int i = 1; i <= count; i++)
            {
                lossCarry += loss;
                bool lost = random is null ? lossCarry >= 1 - 1e-9 : random.NextDouble() < loss;
                if (lost && random is null)
                {
                    lossCarry -= 1;
                }

                packets.Add(new LossPacket { SendMicroseconds = time + ObservationMicroseconds * i / count, Size = size, Lost = lost });
            }

            time += ObservationMicroseconds;
            Assert.True(Model.Update(packets.ToArray(), delayBased, acknowledged, inAlr));
        }
    }

    [Fact]
    public void IsReadyFromTheThirdObservation_AndFollowsTheDelayBasedEstimateUntilThen()
    {
        var sender = new Sender();
        sender.Step(1_000_000, 0.5, delayBased: 3_000_000);
        sender.Step(1_000_000, 0.5, delayBased: 2_000_000);
        Assert.False(sender.Model.IsReady);
        Assert.Equal(2_000_000, sender.Result);
        Assert.Equal(LossModelState.DelayBased, sender.State);
        sender.Step(1_000_000, 0.5, delayBased: 2_000_000);
        Assert.True(sender.Model.IsReady);
        Assert.True(sender.Result < 2_000_000);
    }

    [Fact]
    public void LessThan250Milliseconds_IsNoObservation()
    {
        var model = new LossModel();
        var packets = new[] { new LossPacket { SendMicroseconds = 1_000_000, Size = 1000 }, new LossPacket { SendMicroseconds = 1_249_999, Size = 1000 } };
        Assert.False(model.Update(packets, 1_000_000, 0, false));
        Assert.True(model.Update([new LossPacket { SendMicroseconds = 1_250_000, Size = 1000 }], 1_000_000, 0, false));
    }

    [Fact]
    public void NoLoss_FollowsTheDelayBasedEstimateUp()
    {
        var sender = new Sender();
        for (int i = 0; i < 10; i++)
        {
            long delayBased = 1_000_000 + i * 200_000;
            sender.Step(1_000_000, 0, delayBased);
            Assert.Equal(delayBased, sender.Result);
            Assert.Equal(LossModelState.DelayBased, sender.State);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void FivePercentRandomLossFarBelowCapacity_DoesNotCutTheRate_AndItRises(int seed)
    {
        var sender = new Sender(seed);
        long rate = 1_000_000;
        for (int i = 0; i < 80; i++)
        {
            sender.Step(rate, 0.05, delayBased: i == 0 ? rate : Unbounded, acknowledged: rate * 95 / 100);
            if (sender.Model.IsReady)
            {
                Assert.True(sender.Result >= 950_000, $"observation {i}: {sender.Result}");
                rate = Math.Min(sender.Result, 10_000_000);
            }
        }

        Assert.True(sender.Result >= 2_000_000, $"{sender.Result}");
    }

    [Fact]
    public void ACapacityBelowTheRate_IsFound()
    {
        const long capacity = 1_000_000;
        var sender = new Sender();
        long rate = 3_000_000;
        for (int i = 0; i < 80; i++)
        {
            double loss = Math.Max(0, (double)(rate - capacity) / rate);
            sender.Step(rate, loss, delayBased: i == 0 ? rate : Unbounded, acknowledged: Math.Min(rate, capacity));
            if (sender.Model.IsReady)
            {
                rate = sender.Result;
            }

            if (i >= 30)
            {
                Assert.InRange(sender.Result, 900_000, 1_250_000);
            }
        }
    }

    [Fact]
    public void UpperBound_IsOneHundredKilobitOverTheLossAboveFivePercent()
    {
        var sender = new Sender();
        for (int i = 0; i < 5; i++)
        {
            sender.Step(1_000_000, 0.5);
        }

        // 100 kbit/s / (0.5 - 0.05), give or take how evenly the packets lose.
        Assert.InRange(sender.Result, 215_000, 230_000);
    }

    [Fact]
    public void UpperBound_IsNoneUpToFivePercent()
    {
        var sender = new Sender();
        for (int i = 0; i < 20; i++)
        {
            sender.Step(1_000_000, 0.04, delayBased: 8_000_000, acknowledged: 960_000);
        }

        Assert.True(sender.Result >= 1_000_000, $"{sender.Result}");
    }

    [Fact]
    public void LowerBound_IsTheAcknowledgedRate_AndTheConfiguredMinimum()
    {
        var acknowledged = new Sender();
        for (int i = 0; i < 5; i++)
        {
            acknowledged.Step(1_000_000, 0.5, acknowledged: 500_000);
        }

        Assert.Equal(500_000, acknowledged.Result);

        var minimum = new Sender();
        minimum.Model.SetMinMax(400_000, 1_000_000_000);
        for (int i = 0; i < 5; i++)
        {
            minimum.Step(1_000_000, 0.9);
        }

        Assert.Equal(400_000, minimum.Result);
    }

    [Fact]
    public void TheDelayBasedEstimateAndTheConfiguredMaximum_BoundTheResult()
    {
        var sender = new Sender();
        sender.Model.SetMinMax(5_000, 2_000_000);
        for (int i = 0; i < 5; i++)
        {
            sender.Step(1_000_000, 0, delayBased: 1_000_000);
        }

        sender.Step(1_000_000, 0, delayBased: 8_000_000);
        Assert.Equal(2_000_000, sender.Result);
        sender.Step(1_000_000, 0, delayBased: 700_000);
        Assert.Equal(700_000, sender.Result);
    }

    /// <summary>Five observations at 30% loss: decreasing, at the upper bound of 400 kbit/s.</summary>
    private static Sender Decreasing()
    {
        var sender = new Sender();
        for (int i = 0; i < 5; i++)
        {
            sender.Step(1_000_000, 0.3);
        }

        Assert.Equal(LossModelState.Decreasing, sender.State);
        return sender;
    }

    // An acknowledged rate above the result raises it whether it is held or not; only when it is not held is that a rise to pad for.
    private static LossModelState RaisedByTheAcknowledgedRate(Sender sender)
    {
        long acknowledged = sender.Result + 20_000;
        sender.Step(1_000_000, 0, delayBased: 5_000_000, acknowledged: acknowledged);
        Assert.Equal(acknowledged, sender.Result);
        return sender.State;
    }

    private static void Spike(Sender sender)
    {
        long before = sender.Result;
        sender.Step(1_000_000, 0.9, delayBased: 5_000_000);
        Assert.True(sender.Result < before, $"{before} -> {sender.Result}");
        Assert.Equal(LossModelState.Decreasing, sender.State);
    }

    [Fact]
    public void Hold_KeepsTheDecreaseForThreeHundredMilliseconds_AndTheNextOneTwiceAsLong()
    {
        var sender = new Sender();
        for (int i = 0; i < 8; i++)
        {
            sender.Step(1_000_000, 0, delayBased: 5_000_000);
        }

        sender.Step(1_000_000, 0.9, delayBased: 5_000_000);
        Spike(sender);

        // 300 ms: the observation 250 ms after the entry is held, the one 500 ms after it is not.
        Assert.Equal(LossModelState.Decreasing, RaisedByTheAcknowledgedRate(sender));
        Assert.Equal(LossModelState.IncreasingWithPadding, RaisedByTheAcknowledgedRate(sender));

        // The next decrease, with no return to the delay-based state between, holds for 600 ms.
        Spike(sender);
        Assert.Equal(LossModelState.Decreasing, RaisedByTheAcknowledgedRate(sender));
        Assert.Equal(LossModelState.Decreasing, RaisedByTheAcknowledgedRate(sender));
        Assert.Equal(LossModelState.IncreasingWithPadding, RaisedByTheAcknowledgedRate(sender));
    }

    [Fact]
    public void PaddingPhase_LastsTwoSeconds_WhileTheRateDoesNotPassIt()
    {
        Sender sender = Decreasing();
        long rate = sender.Result;
        int clean = 0;
        while (sender.State != LossModelState.IncreasingWithPadding)
        {
            sender.Step(rate, 0, acknowledged: rate);
            Assert.True(++clean < 30, "no padding phase");
        }

        // An acknowledged rate a third of the estimate keeps it from rising: it stays equal, and in the padding state for 2 s.
        long padded = sender.Result;
        for (int i = 1; i <= 7; i++)
        {
            sender.Step(padded, 0, acknowledged: padded / 3);
            Assert.Equal((padded, LossModelState.IncreasingWithPadding), (sender.Result, sender.State));
        }

        sender.Step(padded, 0, acknowledged: padded / 3);
        Assert.Equal(LossModelState.Decreasing, sender.State);
    }

    private static LossPacket[] Span(long from, int count, int lostEvery = 0, int observation = 0) =>
        [.. Enumerable.Range(1, count).Select(i => new LossPacket { SendMicroseconds = from + i * 10_000, Size = 1000, Lost = lostEvery != 0 && i % lostEvery == 0, LossObservation = observation })];

    private static (long, LossModelState) Run(bool lose, bool takeBack, bool takeBackLate)
    {
        var model = new LossModel();
        long time = 1_000_000;
        // A clean observation and a half lost one.
        model.Update(Span(time, 26), 4_000_000, 0, false);
        model.Update(Span(time += 260_000, 25, lostEvery: 2), 4_000_000, 0, false);
        time += 250_000;

        // The first 100 ms of an observation, five packets of it lost.
        LossPacket[] early = Span(time, 10, lostEvery: lose ? 2 : 0);
        int open = model.OpenObservation;
        Assert.False(model.Update(early, 4_000_000, 0, false));
        LossPacket[] back = [.. early.Where(p => p.Lost).Select(p => p with { Lost = false, LossObservation = open })];
        if (takeBack && !takeBackLate)
        {
            Assert.False(model.Update(back, 4_000_000, 0, false));
        }

        Assert.True(model.Update(Span(time + 100_000, 15), 4_000_000, 0, false));
        if (takeBack && takeBackLate)
        {
            model.Update(back, 4_000_000, 0, false);
        }

        model.Update(Span(time + 250_000, 25), 4_000_000, 0, false);
        return (model.Result, model.State);
    }

    [Fact]
    public void ALossTakenBack_InsideItsObservationIsNoLoss_AndAfterItStays()
    {
        (long, LossModelState) clean = Run(lose: false, takeBack: false, takeBackLate: false);
        (long, LossModelState) lost = Run(lose: true, takeBack: false, takeBackLate: false);
        Assert.NotEqual(clean, lost);
        Assert.Equal(clean, Run(lose: true, takeBack: true, takeBackLate: false));
        Assert.Equal(lost, Run(lose: true, takeBack: true, takeBackLate: true));
    }

    // The average loss shows in the upper bound: with a spike left out there is none.
    private static long AfterASpike(long spikeRate)
    {
        var sender = new Sender();
        for (int i = 0; i < 8; i++)
        {
            sender.Step(1_000_000, 0, delayBased: 5_000_000);
        }

        sender.Step(spikeRate, 0.6, delayBased: 5_000_000);
        return sender.Result;
    }

    [Fact]
    public void OneSpike_IsLeftOutOfTheAverageLoss_UnlessTheSenderBurst()
    {
        // At the median rate the spike is left out: no upper bound from it.
        Assert.True(AfterASpike(1_000_000) > 1_000_000, $"{AfterASpike(1_000_000)}");

        // At 8 times the median rate the loss may be the sender's own: it counts.
        Assert.True(AfterASpike(8_000_000) < 1_000_000, $"{AfterASpike(8_000_000)}");
    }

    [Fact]
    public void UpToThreeObservations_NoneIsLeftOut()
    {
        var sender = new Sender();
        sender.Step(1_000_000, 0);
        sender.Step(1_000_000, 0);
        sender.Step(1_000_000, 0.6);

        // 0.6 of a third of the bytes, the newest weighing most: an average of about 22%, so about 100 / 0.17 kbit/s.
        Assert.InRange(sender.Result, 500_000, 700_000);
    }

    [Fact]
    public void ATie_GoesToTheHigherBandwidth()
    {
        Assert.True(LossModel.Wins(-10, 2_000_000, -10, 1_000_000));
        Assert.False(LossModel.Wins(-10, 1_000_000, -10, 2_000_000));
        Assert.True(LossModel.Wins(-9, 1_000_000, -10, 2_000_000));
    }

    [Fact]
    public void Reset_StartsOver_AndDoesNotReuseAnObservationNumber()
    {
        Sender used = Decreasing();
        int open = used.Model.OpenObservation;
        used.Model.Reset();
        Assert.False(used.Model.IsReady);
        Assert.Equal(LossModelState.DelayBased, used.State);
        Assert.Equal(0, used.Result);
        Assert.True(used.Model.OpenObservation > open);

        var fresh = new LossModel();
        long time = 100_000_000;
        for (int i = 0; i < 6; i++, time += 250_000)
        {
            LossPacket[] packets = Span(time, 25, lostEvery: 4);
            Assert.Equal(fresh.Update(packets, 3_000_000, 0, false), used.Model.Update(packets, 3_000_000, 0, false));
            Assert.Equal((fresh.Result, fresh.State), (used.Result, used.State));
        }
    }
}
