#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The sizes of one sender (design V-S6 section 3.5). Three encodings of minimum, target and maximum 100/250/300, 400/700/800 and
/// 1,000/2,000/2,500 kbit/s: the second turns on when the rate has held 250 + 1.2 x 400 = 730 kbit/s for 2 s and stays on from 650; the
/// third when it has held 250 + 700 + 1.2 x 1,000 = 2,150 kbit/s and stays on from 1,950.
/// </summary>
public sealed class SimulcastAllocationTests
{
    private static readonly EncodingRange Small = new(100_000, 250_000, 300_000);
    private static readonly EncodingRange Middle = new(400_000, 700_000, 800_000);
    private static readonly EncodingRange Large = new(1_000_000, 2_000_000, 2_500_000);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(25);

    private sealed class Rig
    {
        private readonly EncodingAllocation[] result = new EncodingAllocation[3];

        public Rig(bool elastic = false, bool screen = false, long? total = null)
        {
            Allocator = new BitrateAllocator(Clock);
            Config = new AllocationConfig
            {
                Kind = AllocationKind.Video,
                Elastic = elastic,
                ScreenContent = screen,
                MaxTotalBitrate = total,
                Encodings = new[] { Small, Middle, Large },
            };
            Handle = Allocator.Register(Config);
        }

        public ManualTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));

        public BitrateAllocator Allocator { get; }

        public AllocationHandle Handle { get; }

        public AllocationConfig Config { get; private set; }

        public long? Next { get; private set; }

        public long[] Allocate(long target)
        {
            Next = Allocator.Allocate(target, result);
            return [.. result.Select(static entry => entry.Bitrate)];
        }

        /// <summary>Allocates every 25 ms for a time and returns the last result.</summary>
        public long[] Hold(long target, TimeSpan time)
        {
            long[] last = Allocate(target);
            for (TimeSpan spent = TimeSpan.Zero; spent < time; spent += Step)
            {
                Clock.Advance(Step);
                last = Allocate(target);
            }

            return last;
        }

        public void SetActive(int encoding, bool active)
        {
            EncodingRange[] ranges = [Small, Middle, Large];
            EncodingRange[] current = Config.Encodings.ToArray();
            current[encoding] = new EncodingRange(ranges[encoding].MinBitrate, ranges[encoding].TargetBitrate, ranges[encoding].MaxBitrate, active);
            Config = Config with { Encodings = current };
            Allocator.Update(Handle, Config);
        }
    }

    [Theory]
    [InlineData(false, 729_999L, false)]
    [InlineData(false, 730_000L, true)]
    [InlineData(true, 789_999L, false)]
    [InlineData(true, 790_000L, true)]
    public void ALargerSizeNeedsItsMinimumAndTheHysteresis_CameraAndScreen(bool screen, long target, bool on)
    {
        long[] result = new Rig(screen: screen).Hold(target, TimeSpan.FromSeconds(10));

        Assert.Equal(on, result[1] > 0);
        Assert.Equal(on ? 250_000 : 300_000, result[0]);        // the smallest alone takes up to its maximum
    }

    [Fact]
    public void TheHysteresisIsNoMoreThanTheTarget()
    {
        // A size whose target is under 1.2 times its minimum is turned on at its target.
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var allocator = new BitrateAllocator(clock);
        allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Video,
            Encodings = new[] { new EncodingRange(30_000, 150_000, 200_000), new EncodingRange(400_000, 440_000, 500_000) },
        });
        var result = new EncodingAllocation[2];
        allocator.Allocate(589_999, result);
        clock.Advance(BitrateAllocator.EnableAfter);
        allocator.Allocate(589_999, result);
        Assert.True(result[1].Paused);
        allocator.Allocate(590_000, result);
        clock.Advance(BitrateAllocator.EnableAfter);
        allocator.Allocate(590_000, result);
        Assert.Equal(440_000, result[1].Bitrate);
    }

    [Fact]
    public void ALargerSizeTurnsOnAfterTwoSeconds_AndTheAllocatorSaysWhen()
    {
        var rig = new Rig();
        long start = rig.Clock.GetTimestamp();

        Assert.Equal([300_000L, 0, 0], rig.Allocate(1_000_000));
        Assert.Equal(start + BitrateAllocator.EnableAfter.Ticks, rig.Next);
        rig.Clock.Advance(BitrateAllocator.EnableAfter - TimeSpan.FromTicks(1));
        Assert.Equal([300_000L, 0, 0], rig.Allocate(1_000_000));
        rig.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal([250_000L, 750_000, 0], rig.Allocate(1_000_000));
    }

    [Fact]
    public void ABreakInTheRate_StartsTheTwoSecondsAgain()
    {
        var rig = new Rig();
        rig.Hold(1_000_000, TimeSpan.FromSeconds(1.9));
        rig.Allocate(729_999);
        Assert.Equal(0, rig.Hold(1_000_000, TimeSpan.FromSeconds(1.9))[1]);
        Assert.NotEqual(0, rig.Hold(1_000_000, TimeSpan.FromSeconds(0.2))[1]);
    }

    [Theory]
    [InlineData(650_000L, true)]
    [InlineData(649_999L, false)]
    public void ASizeThatIsOn_StaysWhileItsPlainMinimumFits(long target, bool on)
    {
        var rig = new Rig();
        rig.Hold(1_000_000, TimeSpan.FromSeconds(3));

        Assert.Equal(on, rig.Allocate(target)[1] > 0);
    }

    [Theory]
    [InlineData(1_200_000L, 250_000L, 800_000L, 0L)]        // what is above the middle one's maximum is not sent
    [InlineData(2_150_000L, 250_000L, 700_000L, 1_200_000L)]
    [InlineData(3_450_000L, 250_000L, 700_000L, 2_500_000L)]
    [InlineData(9_000_000L, 250_000L, 700_000L, 2_500_000L)]
    public void SizesGetTheirTargetFromTheSmallestUp_AndTheRestGoesToTheLargestThatIsOn(long target, long small, long middle, long large)
    {
        Assert.Equal([small, middle, large], new Rig().Hold(target, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AnElasticSenderGivesTheSurplusToTheLastSize_AndNoneToAMiddleOne()
    {
        Assert.Equal([250_000L, 700_000, 4_050_000], new Rig(elastic: true).Hold(5_000_000, TimeSpan.FromSeconds(5)));
    }

    // Noise of 5 % about the rate at which a size turns on, and about the one at which it goes, for 10 s.
    [Theory]
    [InlineData(730_000L, false)]
    [InlineData(730_000L, true)]
    [InlineData(650_000L, false)]
    [InlineData(650_000L, true)]
    [InlineData(2_150_000L, false)]
    [InlineData(1_950_000L, true)]
    public void NoiseAboutAThreshold_ChangesASizeAtMostOnce(long about, bool fromOn)
    {
        var rig = new Rig();
        rig.Hold(fromOn ? 3_000_000 : 300_000, TimeSpan.FromSeconds(3));
        var random = new Random(9);
        int changes = 0;
        long[] before = rig.Allocate(fromOn ? 3_000_000 : 300_000);
        bool first = true;
        int count = before.Count(static rate => rate > 0);
        for (int i = 0; i < 400; i++)
        {
            rig.Clock.Advance(Step);
            int now = rig.Allocate((long)(about * (0.95 + (random.NextDouble() * 0.1)))).Count(static rate => rate > 0);

            // The step from the rate held before to the noise is no toggle.
            if (first)
            {
                first = false;
            }
            else if (now != count)
            {
                changes++;
            }

            count = now;
        }

        Assert.True(changes <= 1, $"the sizes changed {changes} times");
    }

    [Theory]
    [InlineData(730_000L, 2)]
    [InlineData(2_150_000L, 3)]
    public void ARateSittingOnAThreshold_TurnsTheSizeOnOnce(long target, int sizes)
    {
        var rig = new Rig();
        int count = 1;
        int changes = 0;
        for (int i = 0; i < 1200; i++)
        {
            rig.Clock.Advance(Step);
            int now = rig.Allocate(target).Count(static rate => rate > 0);
            changes += now != count ? 1 : 0;
            count = now;
        }

        Assert.Equal(sizes, count);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void ASizeItsOwnerTurnsOff_LeavesItsShareToTheOthers_AndIsBackAtOnce()
    {
        var rig = new Rig();
        Assert.Equal([250_000L, 700_000, 2_050_000], rig.Hold(3_000_000, TimeSpan.FromSeconds(3)));

        rig.SetActive(1, false);
        Assert.Equal([250_000L, 0, 2_500_000], rig.Allocate(3_000_000));

        // It was on when it was turned off, so the rate is not asked to prove itself again.
        rig.SetActive(1, true);
        Assert.Equal([250_000L, 700_000, 2_050_000], rig.Allocate(3_000_000));

        // The smallest off: the middle one is the first, and needs its minimum only.
        rig.SetActive(0, false);
        Assert.Equal([0L, 700_000, 2_300_000], rig.Allocate(3_000_000));
        Assert.Equal([0L, 500_000, 0], rig.Allocate(500_000));
    }

    // The target is limited by what is asked for, so it is low when the sizes come back and follows a moment later.
    [Theory]
    [InlineData(0.2, true)]
    [InlineData(1.9, true)]
    [InlineData(2.0, false)]
    public void SizesThatWereOn_AreBackAtOnce_WhenTheRateFollowsSoon(double seconds, bool atOnce)
    {
        var rig = new Rig();
        rig.Hold(3_000_000, TimeSpan.FromSeconds(3));
        rig.SetActive(1, false);
        rig.SetActive(2, false);
        rig.Allocate(300_000);
        rig.SetActive(1, true);
        rig.SetActive(2, true);

        Assert.Equal([300_000L, 0, 0], rig.Hold(300_000, TimeSpan.FromSeconds(seconds)));
        rig.Clock.Advance(Step);

        Assert.Equal(atOnce ? [250_000L, 700_000, 2_050_000] : [300_000L, 0, 0], rig.Allocate(3_000_000));
    }

    [Fact]
    public void ASizeThatWasNotOnWhenItsOwnerTurnedItOff_WaitsItsTwoSeconds()
    {
        var rig = new Rig();
        rig.Hold(300_000, TimeSpan.FromSeconds(1));
        rig.SetActive(1, false);
        rig.Allocate(1_000_000);
        rig.SetActive(1, true);

        Assert.Equal(0, rig.Allocate(1_000_000)[1]);
        Assert.NotEqual(0, rig.Hold(1_000_000, TimeSpan.FromSeconds(2))[1]);
    }

    [Theory]
    [InlineData(600_000L, 300_000L, 0L)]
    [InlineData(800_000L, 250_000L, 550_000L)]
    public void ATotalMaximum_BoundsWhatTurnsOn(long total, long small, long middle)
    {
        Assert.Equal([small, middle, 0], new Rig(total: total).Hold(5_000_000, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void PaddingAsksForWhatTurnsTheTopSizeOn()
    {
        // 250 + 700 kbit/s below the top, and 1.2 x 1,000 for it.
        var rig = new Rig();
        rig.Allocate(300_000);
        Assert.Equal(2_150_000, rig.Allocator.Limits.MaxPaddingBitrate);
        Assert.Equal(250_000 + 700_000 + 2_500_000, rig.Allocator.Limits.MaxAllocatableBitrate);

        rig.SetActive(2, false);
        rig.Allocate(300_000);
        Assert.Equal(730_000, rig.Allocator.Limits.MaxPaddingBitrate);
    }

    // What the allocator of before sizes (stage d72aea5c7) gave one encoding a sender, over the same series: the figure was
    // printed by this method run against that source.
    [Fact]
    public void OneEncodingASender_IsAllocatedAsBefore()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        ulong hash = Series(
            static (min, max) => new AllocationConfig
            {
                Kind = AllocationKind.Video,
                Elastic = true,
                PriorityBitrate = min,
                Encodings = new[] { Range(min, max) },
            },
            () => new BitrateAllocator(clock),
            () => clock.Advance(Step));

        Assert.Equal(11257041591121015760UL, hash);
    }

    private static EncodingRange Range(long min, long max) => new(min, max, max);

    private static ulong Series(Func<long, long, AllocationConfig> video, Func<BitrateAllocator> create, Action tick)
    {
        BitrateAllocator allocator = create();
        AllocationHandle audio = allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Audio,
            Priority = AllocationPriority.High,
            EnforceMinimum = true,
            PriorityBitrate = 32_000,
            Encodings = new[] { Range(6_000, 32_000) },
        });
        AllocationHandle camera = allocator.Register(video(150_000, 2_500_000));
        AllocationHandle screen = allocator.Register(video(100_000, 4_000_000) with { Priority = AllocationPriority.High, MaxTotalBitrate = 3_000_000 });
        var result = new EncodingAllocation[3];
        var random = new Random(20261230);
        ulong hash = 14695981039346656037;
        void Add(long value) => hash = unchecked((hash ^ (ulong)value) * 1099511628211);
        long target = 1_000_000;
        for (int i = 0; i < 20_000; i++)
        {
            // Wide jumps, small steps about where senders pause and resume, and new ranges now and then.
            target = random.Next(4) switch
            {
                0 => random.Next(0, 9_000_000),
                1 => random.Next(0, 500_000),
                2 => 0,
                _ => Math.Max(0, target + random.Next(-20_000, 20_001)),
            };
            if (random.Next(200) == 0)
            {
                allocator.Update(camera, video(random.Next(30_000, 400_000), random.Next(400_000, 6_000_000)));
            }

            tick();
            allocator.Allocate(target, result);
            foreach (EncodingAllocation entry in result)
            {
                Add(entry.Bitrate);
            }

            Add(allocator.Limits.MinAllocatableBitrate);
            Add(allocator.Limits.MaxAllocatableBitrate);
            Add(allocator.Limits.MaxPaddingBitrate);
        }

        _ = audio;
        _ = screen;
        return hash;
    }
}
