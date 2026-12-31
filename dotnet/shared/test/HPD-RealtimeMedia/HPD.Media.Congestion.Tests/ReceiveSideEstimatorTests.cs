#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The receive-side estimator (V-S6 group video design section 5) against answers worked out from its equations and from the physics of a
/// path: nothing is taken from another implementation's tests.
/// </summary>
public sealed class KalmanDelayFilterTests
{
    [Fact]
    public void TheFirstStep_IsTheGainOfTheInitialOffsetVarianceOverTheMeasuredNoise()
    {
        // A group arrives 5 ms later than it should (15 ms apart, sent 10 ms apart), of the same size, so the slope has no part in it.
        var filter = new KalmanDelayFilter();
        filter.Update(arrivalDeltaMs: 15, sendDeltaMs: 10, sizeDeltaBytes: 0, BandwidthUsage.Normal);

        // The noise is measured first, over one 10 ms period: beta = (1 - 0.01)^(10 * 30 / 1000); mean = (1 - beta) * 5;
        // variance = beta * 50 + (1 - beta) * (mean - 5)^2.
        double beta = Math.Pow(0.99, 0.3);
        double mean = (1 - beta) * 5;
        double variance = (beta * 50) + ((1 - beta) * (mean - 5) * (mean - 5));

        // With a size difference of zero the gain is E11 / (variance + E11), where E11 = 0.1 + the process noise 0.001, and the offset moves
        // by the gain times the residual of 5 ms. The slope's gain is zero.
        double gain = 0.101 / (variance + 0.101);
        Assert.Equal(5 * gain, filter.Offset, 12);
        Assert.Equal(8.0 / 512.0, filter.Slope, 12);
        Assert.Equal(variance, filter.NoiseVariance, 12);
        Assert.Equal(1, filter.Deltas);
        Assert.InRange(filter.Offset, 0.0100, 0.0102);
    }

    [Fact]
    public void OnALinkOfOneMegabit_WithNoQueue_TheSlopeBecomesEightMicrosecondsAByte()
    {
        // At 1 Mbit/s a byte takes 8 us = 0.008 ms: a group 1000 bytes larger than the last arrives 8 ms later than it was sent apart.
        var filter = new KalmanDelayFilter();
        for (int i = 0; i < 2000; i++)
        {
            int size = i % 2 == 0 ? 1000 : -1000;
            filter.Update(arrivalDeltaMs: 33 + (0.008 * size), sendDeltaMs: 33, sizeDeltaBytes: size, BandwidthUsage.Normal);
        }

        Assert.Equal(0.008, filter.Slope, 4);
        Assert.Equal(0, filter.Offset, 2);
    }

    [Fact]
    public void AQueueThatGrowsByTwoMillisecondsAGroup_IsAnOffsetOfTwoMilliseconds()
    {
        var filter = new KalmanDelayFilter();
        for (int i = 0; i < 3000; i++)
        {
            filter.Update(arrivalDeltaMs: 12, sendDeltaMs: 10, sizeDeltaBytes: 0, BandwidthUsage.Normal);
        }

        Assert.Equal(2, filter.Offset, 1);
    }
}

/// <summary>The overuse detector's decisions on offsets chosen against its threshold of 12.5.</summary>
public sealed class OffsetOveruseDetectorTests
{
    [Fact]
    public void AnOveruse_NeedsMoreThanTenMillisecondsAndMoreThanOneSample()
    {
        // 60 deltas at an offset of 0.3 ms: T = 60 * 0.3 = 18, above 12.5. The time over starts at half a send delta (2.5 ms) and grows by
        // 5 ms a sample: 2.5, 7.5, 12.5. The third is the first above 10 ms.
        var detector = new OffsetOveruseDetector();

        Assert.Equal(BandwidthUsage.Normal, detector.Detect(0.3, 0.3, 5, 60, 0));
        Assert.Equal(BandwidthUsage.Normal, detector.Detect(0.3, 0.3, 5, 60, 5));
        Assert.Equal(BandwidthUsage.Overusing, detector.Detect(0.3, 0.3, 5, 60, 10));
    }

    [Fact]
    public void AnOffsetThatFalls_IsNoOveruse()
    {
        var detector = new OffsetOveruseDetector();
        double offset = 0.5;
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(BandwidthUsage.Normal, detector.Detect(offset - 0.01, offset, 5, 60, i * 5));
            offset -= 0.01;
        }
    }

    [Fact]
    public void ADrainingQueue_IsUnderuse()
    {
        var detector = new OffsetOveruseDetector();

        Assert.Equal(BandwidthUsage.Underusing, detector.Detect(-0.3, -0.3, 5, 60, 0));
    }

    [Fact]
    public void TheThreshold_FollowsAValueNearIt_AndIgnoresOneFarAbove()
    {
        var detector = new OffsetOveruseDetector();
        detector.Detect(0.3, 0.3, 5, 60, 0);
        Assert.Equal(12.5, detector.Threshold, 12);

        // 18 is within 15 of the threshold, above it: the threshold moves up by 0.0087 * (18 - 12.5) * 5 ms.
        detector.Detect(0.3, 0.3, 5, 60, 5);
        Assert.Equal(12.5 + (0.0087 * 5.5 * 5), detector.Threshold, 12);

        // T = 60 * 1 = 60 is more than 15 above it: a spike does not widen the threshold.
        double before = detector.Threshold;
        detector.Detect(1, 1, 5, 60, 10);
        Assert.Equal(before, detector.Threshold, 12);
    }
}

/// <summary>The one-second window of the rate that arrives.</summary>
public sealed class IncomingRateWindowTests
{
    [Fact]
    public void AThousandBytesEveryTenMilliseconds_IsEightHundredKilobits()
    {
        var window = new IncomingRateWindow();
        for (int at = 0; at < 2000; at += 10)
        {
            window.Add(at, 1000);
        }

        // The last second holds 100 packets of 1000 bytes.
        Assert.Equal(800_000, window.Rate(1990));
    }

    [Fact]
    public void AWindowThatEmptied_StartsOver()
    {
        var window = new IncomingRateWindow();
        window.Add(0, 1000);
        window.Add(10, 1000);
        Assert.NotNull(window.Rate(10));

        Assert.Null(window.Rate(1500));
    }
}

/// <summary>The estimator on streams of packets whose send times and arrivals are chosen.</summary>
public sealed class ReceiveSideEstimatorTests
{
    private static uint SendTime(long microseconds) => (uint)(((microseconds << 18) / 1_000_000) & 0xFF_FFFF);

    // One 1000-byte packet every 10 ms of arrival, sent every spacing microseconds.
    private static void Feed(ReceiveSideEstimator estimator, int packets, long spacingUs, ref long sentUs, ref long arrivalUs)
    {
        for (int i = 0; i < packets; i++)
        {
            sentUs += spacingUs;
            arrivalUs += 10_000;
            estimator.OnPacket(SendTime(sentUs), arrivalUs, 1000, isProbe: false);
        }
    }

    [Fact]
    public void ASteadyStream_GivesItsOwnRateAsTheFirstEstimate_AfterFiveSeconds()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 0, arrived = 0;
        Feed(estimator, 499, 10_000, ref sent, ref arrived);
        Assert.Null(estimator.Estimate);

        Feed(estimator, 2, 10_000, ref sent, ref arrived);

        Assert.InRange(estimator.Estimate!.Value, 800_000, 900_000);
        Assert.Equal(0, estimator.OveruseCount);
    }

    [Fact]
    public void TheSendTimeWraps_EverySixtyFourSeconds_WithoutAnOveruse()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 60_000_000, arrived = 0;

        Feed(estimator, 1000, 10_000, ref sent, ref arrived);

        Assert.True(sent > 64_000_000);
        Assert.Equal(0, estimator.OveruseCount);

        // Every packet is a group of its own, and each from the third gives the filter a delta: a wrap that started the groups over would cost some.
        Assert.Equal(998, estimator.Filter.Deltas);
        Assert.InRange(estimator.Estimate!.Value, 800_000, 1_300_000);
    }

    [Fact]
    public void AQueueThatGrows_IsAnOveruse_AndTheEstimateIsBelowWhatArrives()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 0, arrived = 0;
        Feed(estimator, 100, 10_000, ref sent, ref arrived);

        // Sent every 8 ms, arriving every 10 ms. What arrives is 800 kbit/s; the decrease is to 0.85 of it less 5 kbit/s: 675 kbit/s.
        while (estimator.OveruseCount == 0)
        {
            Feed(estimator, 1, 8_000, ref sent, ref arrived);
        }

        Feed(estimator, 1, 8_000, ref sent, ref arrived);

        Assert.InRange(estimator.Estimate!.Value, 660_000, 690_000);
    }

    [Fact]
    public void APacketSentEarlier_ThatArrivesLate_DoesNotMoveTheSendClockBack()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 0, arrived = 0;
        Feed(estimator, 300, 10_000, ref sent, ref arrived);

        for (int i = 0; i < 300; i++)
        {
            sent += 10_000;
            arrived += 10_000;
            estimator.OnPacket(SendTime(i % 20 == 0 ? sent - 30_000 : sent), arrived, 1000, isProbe: false);
        }

        Assert.Equal(0, estimator.OveruseCount);
    }

    [Fact]
    public void ASilence_StartsTheGroupsOver_HoweverOftenTheSendTimeWrappedInIt()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 0, arrived = 0;
        Feed(estimator, 600, 10_000, ref sent, ref arrived);

        // Ten seconds with nothing, and a sender whose clock is anywhere after it.
        arrived += 10_000_000;
        sent += 40_000_000;
        Feed(estimator, 600, 10_000, ref sent, ref arrived);

        Assert.Equal(0, estimator.OveruseCount);
    }

    [Fact]
    public void Reset_ForgetsTheEstimate()
    {
        var estimator = new ReceiveSideEstimator();
        long sent = 0, arrived = 0;
        Feed(estimator, 600, 10_000, ref sent, ref arrived);
        Assert.NotNull(estimator.Estimate);

        estimator.Reset();

        Assert.Null(estimator.Estimate);
        Assert.Null(estimator.LastPacketMicroseconds);
    }

    [ReleaseOnlyFact]
    public void ReceivingAndDeciding_AllocatesNothingPerPacket()
    {
        var estimator = new ReceiveSideEstimator();
        var policy = new RembPolicy();
        long sent = 0, arrived = 0;

        void Run(int packets)
        {
            for (int i = 0; i < packets; i++)
            {
                // Now and then the path overloads, and now and then the sender probes.
                sent += i % 400 < 100 ? 8_000 : 10_000;
                arrived += 10_000;
                estimator.OnPacket(SendTime(sent), arrived, 1000, isProbe: i % 500 > 450);
                if (policy.Update(estimator, arrived))
                {
                    policy.Sent(arrived);
                }
            }
        }

        Run(2000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(5000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated == 0, $"{allocated} bytes were allocated over 5000 packets.");
    }
}

/// <summary>The rules of what is sent and when, on estimator states given directly.</summary>
public sealed class RembPolicyTests
{
    private const long Ms = 1000;
    private const long High = RembPolicy.UnlimitedBitrate;

    private sealed class Script
    {
        public RembPolicy Policy { get; } = new();

        public long Now { get; private set; }

        public long? Estimate { get; set; } = 1_000_000;

        public long Overuses { get; set; }

        public bool Normal { get; set; } = true;

        public bool Probing { get; set; }

        public long GoodProbes { get; set; }

        public bool Silent { get; set; }

        /// <summary>No media, while other packets still come, as when a server pauses the video and probes.</summary>
        public bool Stopped { get; set; }

        private long lastPacket;

        /// <summary>Moves time on and updates, saying whether something went out.</summary>
        public bool Step(long milliseconds)
        {
            Now += milliseconds * Ms;
            if (!Silent)
            {
                lastPacket = Now;
                if (!Stopped)
                {
                    Policy.OnMedia(Now);
                }
            }

            bool due = Policy.Update(Now, new RembPolicy.Input(Estimate, Overuses, Normal, Probing, GoodProbes, lastPacket));
            if (due)
            {
                Policy.Sent(Now);
            }

            return due;
        }

        public void Run(long milliseconds)
        {
            for (long at = 0; at < milliseconds; at += 100)
            {
                Step(100);
            }
        }

        /// <summary>A second overuse 100 ms after a first.</summary>
        public void Overload()
        {
            Overuses++;
            Step(100);
            Overuses++;
            Step(100);
        }
    }

    [Fact]
    public void ASingleOveruse_ThatGoesAway_KeepsTheHighValue()
    {
        var script = new Script();
        script.Step(100);
        script.Overuses++;
        script.Step(100);

        script.Run(3000);

        Assert.Equal(High, script.Policy.Value);
        Assert.False(script.Policy.IsLimited);
    }

    [Fact]
    public void ASecondOveruseWithinOneAndAHalfSeconds_Lasts()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overuses++;
        script.Step(100);
        script.Run(1300);
        Assert.Equal(High, script.Policy.Value);

        script.Overuses++;
        script.Step(100);

        Assert.Equal(400_000, script.Policy.Value);
        Assert.True(script.Policy.IsLimited);
    }

    [Fact]
    public void ASecondOveruseAfterOneAndAHalfSeconds_IsAFirstOneAgain()
    {
        var script = new Script();
        script.Step(100);
        script.Overuses++;
        script.Step(100);
        script.Run(1600);

        script.Overuses++;
        script.Step(100);

        Assert.Equal(High, script.Policy.Value);
    }

    [Fact]
    public void ADetectorNotBackToNormalAfterOneAndAHalfSeconds_Lasts()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overuses++;
        script.Normal = false;
        script.Step(100);
        script.Run(1400);
        Assert.Equal(High, script.Policy.Value);

        script.Step(100);

        Assert.Equal(400_000, script.Policy.Value);
    }

    [Fact]
    public void AMeasuredValue_DoesNotRiseForSevenSeconds_ThenFollows()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Estimate = 900_000;
        script.Run(3000);
        long steady = script.Policy.Value;

        script.Run(3800);
        Assert.Equal(steady, script.Policy.Value);

        script.Run(400);
        Assert.Equal(900_000, script.Policy.Value);
    }

    // What the field of a REMB keeps of a value: an 18-bit mantissa, the rest cut off.
    private static long OnTheWire(long value)
    {
        int exponent = 0;
        while (value >> exponent > 0x3FFFF)
        {
            exponent++;
        }

        return value >> exponent << exponent;
    }

    // What goes out in the 4 s after the script's state changed, with the times.
    private static List<(long At, long Value)> Sent(Script script, int milliseconds = 4000)
    {
        List<(long At, long Value)> sent = [];
        for (int i = 0; i < milliseconds / 10; i++)
        {
            if (script.Step(10))
            {
                sent.Add((script.Now / Ms, script.Policy.Value));
            }
        }

        return sent;
    }

    // Fifteen falling values from sent[0], then the level alone: no settling while media comes.
    private static void AssertFalling(IReadOnlyList<(long At, long Value)> sent)
    {
        for (int i = 1; i < 15; i++)
        {
            Assert.Equal(100, sent[i].At - sent[i - 1].At);
            Assert.Equal(sent[i - 1].Value - (sent[i - 1].Value / 200), sent[i].Value);
            Assert.True(OnTheWire(sent[i].Value) < OnTheWire(sent[i - 1].Value));
        }

        long level = sent[14].Value;
        Assert.InRange(level, sent[0].Value * 92 / 100, sent[0].Value * 94 / 100);
        Assert.All(sent.Skip(15), one => Assert.Equal(level, one.Value));
        Assert.Equal(200, sent[^1].At - sent[^2].At);
    }

    // The twelve values that settle, from sent[from], and after them the level alone.
    private static void AssertSettling(IReadOnlyList<(long At, long Value)> sent, int from, long level)
    {
        for (int i = 0; i < 12; i++)
        {
            (long at, long value) = sent[from + i];
            if (i > 0)
            {
                Assert.Equal(100, at - sent[from + i - 1].At);
            }

            if (i % 2 == 0)
            {
                // Under the level by enough to be another number on the wire, and by next to nothing.
                Assert.InRange(value, level - Math.Max(16, level / 65536), level - 1);
                Assert.True(OnTheWire(value) < OnTheWire(level), $"{value} and {level} are one number on the wire.");
            }
            else
            {
                Assert.Equal(level, value);
            }
        }

        Assert.All(sent.Skip(from + 12), one => Assert.Equal(level, one.Value));
    }

    // Where the settling values begin: the first under the level.
    private static int FirstUnder(List<(long At, long Value)> sent, long level) => sent.FindIndex(one => one.Value < level);

    // A script whose overload lasted, run with media until the falling series is over.
    private static Script Limited(long estimate = 400_000, int after = 2000)
    {
        var script = new Script { Estimate = estimate };
        script.Step(100);
        script.Overload();
        script.Run(after);
        return script;
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(100_000)]
    [InlineData(1_200_000)]
    [InlineData(4_500_000)]
    [InlineData(45_000_000)]
    public void AfterAnOverloadThatLasts_FifteenFallingValuesGoOut_AndTheLevelStaysWhileMediaComes(long estimate)
    {
        var script = new Script { Estimate = estimate };
        script.Step(100);
        script.Overuses++;
        script.Step(100);
        script.Run(500);
        Assert.Equal(High, script.Policy.Value);
        script.Overuses++;

        List<(long At, long Value)> sent = Sent(script);

        Assert.Equal(estimate, sent[0].Value);
        AssertFalling(sent);
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(1_200_000)]
    [InlineData(4_500_000)]
    [InlineData(45_000_000)]
    public void WhenTheMediaStops_TheSettlingSeriesGoesOutOnce_WithinTwoSeconds(long estimate)
    {
        Script script = Limited(estimate);
        long level = script.Policy.Value;
        long stopped = script.Now / Ms;
        script.Stopped = true;

        List<(long At, long Value)> sent = Sent(script, 3000);

        int from = FirstUnder(sent, level);
        Assert.InRange(sent[from].At - stopped, 500, 800);
        AssertSettling(sent, from, level);
        Assert.InRange(sent[from + 11].At - stopped, 0, 2000);
    }

    // A server starts its pause with packets still on the way: the media can stop while the falling series runs. No packet at all comes
    // here, and the settling series still goes out to its end, past the 2 s of silence; then nothing does.
    [Fact]
    public void WhenEverythingStopsDuringTheFallingSeries_TheSettlingFollowsItToItsEnd()
    {
        Script script = Limited(after: 500);
        long stopped = script.Now / Ms;
        script.Silent = true;

        List<(long At, long Value)> sent = Sent(script);

        // The falling values are the ones that fall by a half percent.
        int from = 1 + sent.Zip(sent.Skip(1)).TakeWhile(static pair => pair.Second.Value == pair.First.Value - (pair.First.Value / 200)).Count();
        AssertSettling(sent, from, sent[from - 1].Value);
        Assert.Equal(from + 12, sent.Count);
        Assert.InRange(sent[^1].At - stopped, 2000, 2500);
        Assert.Equal(long.MaxValue, script.Policy.NextDueMicroseconds);
    }

    [Fact]
    public void MediaThatComesAgain_ArmsTheSettlingAgain()
    {
        Script script = Limited();
        long level = script.Policy.Value;
        script.Stopped = true;
        script.Run(1500);
        script.Stopped = false;
        script.Run(500);

        script.Stopped = true;
        List<(long At, long Value)> sent = Sent(script, 2500);

        AssertSettling(sent, FirstUnder(sent, level), level);
    }

    [Fact]
    public void AStopAfterTheHold_WhileThePathIsLimited_BringsTheSettling()
    {
        Script script = Limited(after: 8000);
        Assert.True(script.Policy.IsLimited);

        script.Stopped = true;
        List<(long At, long Value)> sent = Sent(script, 3000);

        AssertSettling(sent, FirstUnder(sent, 400_000), 400_000);
    }

    [Fact]
    public void AStopOnAPathNoLongerLimited_BringsNothing()
    {
        Script script = Limited();
        script.GoodProbes = 1;
        script.Run(8000);

        script.Stopped = true;

        Assert.All(Sent(script, 3000), static one => Assert.Equal(400_000, one.Value));
    }

    [Fact]
    public void AnOverloadThatLastsAgainInTheHold_WithNoLowerEstimate_ChangesNothing()
    {
        Script script = Limited(after: 3000);
        long level = script.Policy.Value;

        script.Overload();

        Assert.All(Sent(script, 2000), one => Assert.Equal(level, one.Value));
    }

    [Theory]
    [InlineData(1000)] // while the falling series runs
    [InlineData(4000)] // while the level is held
    public void AFallOfMoreThanThreePercentInTheHold_StartsTheFallingSeriesAgainFromIt(int after)
    {
        Script script = Limited(after: after);

        script.Estimate = 300_000;
        List<(long At, long Value)> sent = Sent(script);

        Assert.Equal(300_000, sent[0].Value);
        AssertFalling(sent);
    }

    [Fact]
    public void ASmallerFallAfterTheFallingSeries_IsSentAsItIs()
    {
        Script script = Limited();
        long before = script.Policy.Value;

        script.Estimate = before - (before / 100);

        Assert.All(Sent(script), one => Assert.Equal(script.Estimate, one.Value));
    }

    [Theory]
    [InlineData(20)] // 5 % down: a falling series of its own, then the settling
    [InlineData(100)] // 1 % down: the settling alone
    public void AFallAfterTheSettling_WhileTheMediaIsStopped_BringsItAgain(int divisor)
    {
        Script script = Limited();
        script.Stopped = true;
        script.Run(2500);
        long before = script.Policy.Value;

        script.Estimate = before - (before / divisor);
        List<(long At, long Value)> sent = Sent(script);

        int falling = divisor == 20 ? 15 : 0;
        long level = falling == 0 ? script.Estimate!.Value : sent[14].Value;
        AssertSettling(sent, falling, level);
    }

    [Fact]
    public void ASmallerFallDuringTheFallingSeries_GoesOnFromIt()
    {
        Script script = Limited(after: 500);
        long before = script.Policy.Value;

        script.Estimate = before - (before / 50);
        List<(long At, long Value)> sent = Sent(script);

        // The nine or so that are left of the fifteen, then the level: no new series.
        int falling = 1 + sent.Zip(sent.Skip(1)).TakeWhile(static pair => pair.Second.Value == pair.First.Value - (pair.First.Value / 200)).Count();
        Assert.InRange(falling, 6, 11);
        Assert.All(sent.Skip(falling), one => Assert.Equal(sent[falling - 1].Value, one.Value));
    }

    [Fact]
    public void AfterTheHold_AnOverloadThatLastsBringsANewSeries()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(8000);
        Assert.Equal(400_000, script.Policy.Value);

        script.Overload();
        script.Run(2000);

        Assert.InRange(script.Policy.Value, 368_000, 376_000);
    }

    [Fact]
    public void AFallWhileHeld_IsTaken_AndBeginsTheSevenSecondsAnew()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(5000);
        script.Estimate = 300_000;
        script.Step(100);
        Assert.Equal(300_000, script.Policy.Value);

        // The level is the last of the falling values from there.
        script.Estimate = 900_000;
        script.Run(3000);
        long level = script.Policy.Value;
        Assert.InRange(level, 276_000, 282_000);
        script.Run(3800);
        Assert.Equal(level, script.Policy.Value);

        script.Run(400);
        Assert.Equal(900_000, script.Policy.Value);
    }

    [Fact]
    public void AfterTheHold_AFallNeedsAnOverloadThatLasts()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(8000);

        script.Estimate = 200_000;
        script.Overuses++;
        script.Run(3000);
        Assert.Equal(400_000, script.Policy.Value);

        script.Overload();
        Assert.Equal(200_000, script.Policy.Value);
    }

    [Fact]
    public void AfterTheHold_AProbeThatOverloads_LowersTheValueWhileItRuns()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(8000);

        script.Probing = true;
        script.Overuses++;
        script.Step(100);
        script.Estimate = 300_000;
        script.Step(100);

        Assert.Equal(300_000, script.Policy.Value);
    }

    [Fact]
    public void AValue_GoesOutEvery200Ms_AndEvery100MsWhileAProbeRuns()
    {
        var script = new Script();
        Assert.True(script.Step(100));
        Assert.False(script.Step(100));
        Assert.True(script.Step(100));
        script.Probing = true;

        Assert.True(script.Step(100));
        Assert.True(script.Step(100));
    }

    [Theory]
    [InlineData(950, true)]
    [InlineData(990, false)]
    public void AFallOfMoreThanThreePercent_GoesOutAtOnce(long fallenPerMille, bool atOnce)
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(3000);
        while (!script.Step(10))
        {
        }

        script.Estimate = script.Policy.Value * fallenPerMille / 1000;

        Assert.Equal(atOnce, script.Step(10));
    }

    [Fact]
    public void AfterTwoSecondsWithoutAPacket_NothingIsSent_AndTheLimitStays()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        script.Run(3000);
        script.Silent = true;

        script.Run(1700);
        Assert.NotEqual(long.MaxValue, script.Policy.NextDueMicroseconds);

        script.Run(300);
        Assert.Equal(long.MaxValue, script.Policy.NextDueMicroseconds);
        Assert.False(script.Step(1000));
        Assert.True(script.Policy.IsLimited);
    }

    [Fact]
    public void AGoodProbe_EndsTheLimit()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();
        Assert.True(script.Policy.IsLimited);

        script.GoodProbes = 1;
        script.Step(100);

        Assert.False(script.Policy.IsLimited);
    }

    [Fact]
    public void Reset_GoesBackToTheHighValue()
    {
        var script = new Script { Estimate = 400_000 };
        script.Step(100);
        script.Overload();

        script.Policy.Reset();

        Assert.Equal(High, script.Policy.Value);
        Assert.False(script.Policy.IsLimited);
    }
}
