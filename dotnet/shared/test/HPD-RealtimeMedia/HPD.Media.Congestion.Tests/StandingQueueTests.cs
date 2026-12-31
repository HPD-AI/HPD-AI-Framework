#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>The queue of design section 4.3, "Draining a queue".</summary>
public sealed class StandingQueueTests
{
    private const long Millisecond = 1_000;
    private const long Second = 1_000_000;

    // Reports of packets that arrive evenly: the spacing sets the delivered rate, 1,000 B every 10 ms being 800 kbit/s.
    private sealed class Path(long clockOffset = 0)
    {
        private long arrival = 20 * Second + clockOffset;

        public StandingQueue Queue { get; } = new();

        public long Now { get; set; } = 20 * Second;

        /// <summary>One report of 200 ms (or of <paramref name="count"/> packets), its packets <paramref name="queue"/> later than the fastest.</summary>
        public void Report(long queue = 0, long spacing = 10 * Millisecond, int count = 0, int size = 1000, int lost = 0)
        {
            count = count == 0 ? (int)(200 * Millisecond / spacing) : count;
            var packets = new AckedPacket[count];
            for (int i = 0; i < count; i++, arrival += spacing)
            {
                packets[i] = new AckedPacket { ArrivalMicroseconds = arrival, SendMicroseconds = arrival - clockOffset - 50 * Millisecond - queue, Size = size };
            }

            Now += count * spacing;
            Queue.Update(packets, Now, lost);
        }

        /// <summary>Moves the arrival clock, forward or back.</summary>
        public void Jump(long by) => arrival += by;

        public void Fast(int reports, long queue = 0)
        {
            for (int i = 0; i < reports; i++)
            {
                Report(queue);
            }
        }

        public void Slow(int reports, long queue = 0)
        {
            for (int i = 0; i < reports; i++)
            {
                Report(queue, 40 * Millisecond);
            }
        }

        /// <summary>A second at 800 kbit/s, then a fall to 200 kbit/s, and two reports of a long queue: draining.</summary>
        public Path Draining(long queue = 150 * Millisecond)
        {
            Fast(5);
            Slow(2);
            Slow(2, queue);
            Assert.True(Queue.Draining);
            return this;
        }
    }

    [Fact]
    public void DeliveredRate_IsThatOfTheWholeSlicesOfTheLast300Milliseconds()
    {
        var path = new Path();

        // Not known before 300 ms of arrivals.
        path.Report(count: 30);
        Assert.Equal(0, path.Queue.DeliveredBitrate);

        path.Fast(5);
        Assert.Equal(800_000, path.Queue.DeliveredBitrate);

        path.Slow(2);
        Assert.InRange(path.Queue.DeliveredBitrate, 180_000, 220_000);

        // 30 packets at one instant, then one in the next slice, which closes it.
        path.Report(spacing: 0, count: 30);
        path.Jump(25 * Millisecond);
        path.Report(count: 1);
        Assert.True(path.Queue.DeliveredBitrate > 800_000, $"{path.Queue.DeliveredBitrate}");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(-1000)]
    [InlineData(-200)]
    public void DeliveredRate_IsRightAgain_AfterAGapOrAJumpOfTheArrivalClock(int jumpMilliseconds)
    {
        var path = new Path();
        path.Fast(5);
        path.Jump(jumpMilliseconds * Millisecond);
        path.Report(count: 10);
        // A step back within the ring's reach counts some slices twice for a moment, never more.
        Assert.InRange(path.Queue.DeliveredBitrate, 0, 1_600_000);
        path.Fast(3);
        Assert.Equal(800_000, path.Queue.DeliveredBitrate);
    }

    [Fact]
    public void APauseOfTheLink_IsNoFallOfTheRate()
    {
        // Half a second without an arrival, then the queue it left, which drains at the rate of before.
        var path = new Path();
        path.Fast(5);
        path.Jump(500 * Millisecond);
        for (long queue = 500; queue > 100; queue -= 40)
        {
            path.Report(queue * Millisecond, count: 5);
            Assert.False(path.Queue.Draining);
            Assert.Equal(800_000, path.Queue.DeliveredBitrate);
        }
    }

    [Fact]
    public void AFallOfTheRateAfterAPause_IsSeen_Once300MillisecondsAreMeasured()
    {
        var path = new Path();
        path.Fast(5);
        path.Jump(500 * Millisecond);
        path.Slow(1, 150 * Millisecond);
        Assert.False(path.Queue.Draining);
        path.Slow(2, 150 * Millisecond);
        Assert.True(path.Queue.Draining);
    }

    [Fact]
    public void Queue_IsMeasuredAgainstTheShortestTransitOfTheLastTenSeconds_WhateverTheClocksDiffer()
    {
        foreach (long offset in new[] { 0, 900 * Second, -900 * Second })
        {
            var path = new Path(offset);
            path.Report();
            Assert.Equal(0, path.Queue.Delay);
            path.Report(70 * Millisecond);
            Assert.Equal(70 * Millisecond, path.Queue.Delay);
            path.Fast(3);
            Assert.Equal((0L, 800_000L), (path.Queue.Delay, path.Queue.DeliveredBitrate));

            // Ten seconds of a longer transit: it is the new shortest.
            path.Fast(45, 70 * Millisecond);
            Assert.Equal(70 * Millisecond, path.Queue.Delay);
            path.Fast(10, 70 * Millisecond);
            Assert.Equal(0, path.Queue.Delay);
        }
    }

    [Fact]
    public void Drain_StartsOnlyOnTheSecondReportInARowOfALongQueue()
    {
        var path = new Path();
        path.Fast(5);
        path.Slow(2);
        path.Slow(1, 150 * Millisecond);
        Assert.False(path.Queue.Draining);
        path.Slow(1);
        path.Slow(1, 150 * Millisecond);
        Assert.False(path.Queue.Draining);
        path.Slow(1, 150 * Millisecond);
        Assert.True(path.Queue.Draining);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void Drain_StartsAtTheFirstReportOfALongQueue_WhenItLostMoreThanItDelivered(int lost, bool drains)
    {
        var path = new Path();
        path.Fast(5);
        path.Slow(2);
        path.Report(150 * Millisecond, 40 * Millisecond, lost: lost);
        Assert.Equal(drains, path.Queue.Draining);
    }

    [Fact]
    public void Drain_DoesNotStart_ForLossAlone()
    {
        // Lost packets with a short queue, or with the rate as before, are the path's own loss or a competing flow's.
        var shortQueue = new Path();
        shortQueue.Fast(5);
        shortQueue.Slow(2);
        shortQueue.Report(100 * Millisecond, 40 * Millisecond, lost: 20);
        Assert.False(shortQueue.Queue.Draining);

        var sameRate = new Path();
        sameRate.Fast(5);
        sameRate.Report(150 * Millisecond, lost: 40);
        Assert.False(sameRate.Queue.Draining);
    }

    [Fact]
    public void Drain_DoesNotStart_AtAQueueOf100Milliseconds_OrWithoutAFallOfTheRate()
    {
        var shortQueue = new Path();
        shortQueue.Fast(5);
        shortQueue.Slow(10, 100 * Millisecond);
        Assert.False(shortQueue.Queue.Draining);

        // The queue of a competing flow: the rate has not fallen to half.
        var competing = new Path();
        competing.Fast(5);
        for (int i = 0; i < 20; i++)
        {
            competing.Report(300 * Millisecond, 18 * Millisecond);
            Assert.False(competing.Queue.Draining);
        }
    }

    [Fact]
    public void Drain_EndsWhenTheQueueIsAt20Milliseconds()
    {
        Path path = new Path().Draining();
        path.Slow(1, 20 * Millisecond + 1);
        Assert.True(path.Queue.Draining);
        path.Slow(1, 20 * Millisecond);
        Assert.False(path.Queue.Draining);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Drain_EndsAfterFiveSeconds_AlsoByAReportOfLossesOnly(bool lossesOnly)
    {
        Path path = new Path().Draining();
        long started = path.Now;
        void Next(long at)
        {
            if (lossesOnly)
            {
                path.Queue.Update([], at);
            }
            else
            {
                path.Now = at - 200 * Millisecond;
                path.Report(150 * Millisecond, 40 * Millisecond);
            }
        }

        Next(started + 5 * Second - 1);
        Assert.True(path.Queue.Draining);
        Next(started + 5 * Second);
        Assert.False(path.Queue.Draining);
    }

    [Fact]
    public void Drain_DoesNotStartAgain_UntilTheQueueWasGone()
    {
        Path path = new Path().Draining();
        path.Slow(30, 150 * Millisecond);
        Assert.False(path.Queue.Draining);

        // The rate rises and falls again with the queue still there.
        path.Fast(5, 150 * Millisecond);
        path.Slow(5, 150 * Millisecond);
        Assert.False(path.Queue.Draining);

        path.Fast(5);
        path.Slow(2);
        path.Slow(2, 150 * Millisecond);
        Assert.True(path.Queue.Draining);
    }

    [Theory]
    [InlineData(21, 0.6)]
    [InlineData(400, 0.6)]
    [InlineData(500, 0.5)]
    [InlineData(700, 0.3)]
    [InlineData(2000, 0.3)]
    public void DrainFactor_IsOneLessTheQueueOverASecond_Between03And06(int queueMilliseconds, double factor)
    {
        Path path = new Path().Draining();
        path.Slow(1, queueMilliseconds * Millisecond);
        Assert.Equal(factor, path.Queue.DrainFactor, 9);
    }

    [Fact]
    public void AFeedbackClockThatStandsStillOrSteps_LeavesTheQueueMeasured()
    {
        var path = new Path();
        path.Fast(5);
        long now = path.Now;
        for (int i = 0; i < 3; i++)
        {
            path.Now = now - 200 * Millisecond;
            path.Report(70 * Millisecond);
            Assert.Equal(70 * Millisecond, path.Queue.Delay);
        }

        path.Now -= 5 * Second;
        path.Report(70 * Millisecond);
        Assert.Equal(70 * Millisecond, path.Queue.Delay);

        // Half a minute on, nothing of before is left to compare with.
        path.Now += 30 * Second;
        path.Report(70 * Millisecond);
        Assert.Equal(0, path.Queue.Delay);
    }

    [Fact]
    public void Reset_ForgetsTheDrainAndTheShortestTransit()
    {
        Path path = new Path().Draining();
        path.Queue.Reset();
        Assert.Equal((false, 0L, 0L), (path.Queue.Draining, path.Queue.Delay, path.Queue.DeliveredBitrate));
        path.Slow(1, 150 * Millisecond);
        Assert.Equal(0, path.Queue.Delay);
    }
}
