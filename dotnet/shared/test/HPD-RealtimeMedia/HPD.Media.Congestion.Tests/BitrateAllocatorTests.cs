#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>The allocation rules of design section 4.7 (libwebrtc <c>call/bitrate_allocator.cc</c>), with figures worked from the rules.</summary>
public sealed class BitrateAllocatorTests
{
    private static AllocationConfig Audio(long min = 6_000, long max = 32_000, bool enforce = true) => new()
    {
        Kind = AllocationKind.Audio,
        Priority = AllocationPriority.High,
        EnforceMinimum = enforce,
        PriorityBitrate = max,
        Elastic = false,
        Encodings = new[] { new EncodingRange(min, max) },
    };

    private static AllocationConfig Video(long min = 150_000, long max = 8_000_000, AllocationPriority priority = AllocationPriority.Low, bool elastic = true, long priorityBitrate = 0) => new()
    {
        Kind = AllocationKind.Video,
        Priority = priority,
        EnforceMinimum = false,
        PriorityBitrate = priorityBitrate == 0 ? min : priorityBitrate,
        Elastic = elastic,
        Encodings = new[] { new EncodingRange(min, max) },
    };

    private static EncodingAllocation[] Allocate(BitrateAllocator allocator, long target)
    {
        var result = new EncodingAllocation[allocator.EncodingCount];
        allocator.Allocate(target, result);
        return result;
    }

    [Fact]
    public void ATotalMaximum_BoundsTheSumOfTheEncodings_ItsMinimum_AndTheElasticSurplus()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video() with
        {
            EnforceMinimum = true,
            MaxTotalBitrate = 300_000,
            Encodings = new[] { new EncodingRange(150_000, 500_000), new EncodingRange(150_000, 2_000_000), new EncodingRange(150_000, 8_000_000) },
        });

        EncodingAllocation[] result = Allocate(allocator, 20_000_000);

        Assert.Equal(300_000, result.Sum(static entry => entry.Bitrate));
        Assert.Equal(300_000, allocator.Limits.MaxAllocatableBitrate);
        Assert.Equal(150_000, allocator.Limits.MinAllocatableBitrate);       // the first size's minimum
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { MaxTotalBitrate = 0 }));
    }

    [Fact]
    public void ATargetOfZero_PausesEverything()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());
        EncodingAllocation[] result = Allocate(allocator, 0);
        Assert.All(result, entry =>
        {
            Assert.True(entry.Paused);
            Assert.Equal(0, entry.Bitrate);
        });
    }

    [Fact]
    public void Normal_EveryoneGetsTheMinimumThenThePriorityBitrateThenTheRest()
    {
        // Minimums 6 + 150 kbit/s; the audio priority bitrate raises it to 32 kbit/s; the rest, 1,000 - 156 - 26 = 818, goes to video.
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());
        EncodingAllocation[] result = Allocate(allocator, 1_000_000);
        Assert.Equal(32_000, result[0].Bitrate);
        Assert.Equal(968_000, result[1].Bitrate);
    }

    [Fact]
    public void Normal_TheRestIsSharedByPriorityWeight()
    {
        // Two video senders, weights Low 1 and High 4, minimums 100 kbit/s: 2,000 - 200 = 1,800 kbit/s splits 360 : 1,440.
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 8_000_000, AllocationPriority.Low));
        allocator.Register(Video(100_000, 8_000_000, AllocationPriority.High));
        EncodingAllocation[] result = Allocate(allocator, 2_000_000);
        Assert.Equal(460_000, result[0].Bitrate);
        Assert.Equal(1_540_000, result[1].Bitrate);
    }

    [Theory]
    [InlineData(AllocationPriority.VeryLow, AllocationPriority.Low, 100_000 + 600_000, 100_000 + 1_200_000)]
    [InlineData(AllocationPriority.Medium, AllocationPriority.Medium, 100_000 + 900_000, 100_000 + 900_000)]
    public void Normal_TheWeightsAreOneHalfOneTwoAndFour(AllocationPriority first, AllocationPriority second, long expectedFirst, long expectedSecond)
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 8_000_000, first));
        allocator.Register(Video(100_000, 8_000_000, second));
        EncodingAllocation[] result = Allocate(allocator, 2_000_000);
        Assert.Equal(expectedFirst, result[0].Bitrate);
        Assert.Equal(expectedSecond, result[1].Bitrate);
    }

    [Fact]
    public void Normal_SurplusOverASendersMaximumIsRedistributed()
    {
        // Sender A (max 300 kbit/s, weight 1) cannot use its share of 1,000: it gets its capacity and B gets the remainder.
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 300_000, AllocationPriority.Low));
        allocator.Register(Video(100_000, 8_000_000, AllocationPriority.Low));
        EncodingAllocation[] result = Allocate(allocator, 1_200_000);
        Assert.Equal(300_000, result[0].Bitrate);
        Assert.Equal(900_000, result[1].Bitrate);
    }

    [Fact]
    public void LowRate_EnforcedMinimumsFirst_ThenTheRemainderSplitEvenlyUpToTheMaximum()
    {
        // 100 kbit/s is below the 156 kbit/s of minimums. Audio keeps its enforced minimum; video, whose minimum 150 does not fit, is paused.
        // The remaining 94 kbit/s is shared among the senders that got something: audio, capped at its 32 kbit/s maximum.
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());
        EncodingAllocation[] result = Allocate(allocator, 100_000);
        Assert.Equal(32_000, result[0].Bitrate);
        Assert.True(result[1].Paused);
    }

    [Fact]
    public void LowRate_TheEnforcedMinimumIsAllocatedEvenWhenTheTargetIsBelowIt()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        EncodingAllocation[] result = Allocate(allocator, 4_000);
        Assert.Equal(6_000, result[0].Bitrate);
        Assert.False(result[0].Paused);
    }

    [Fact]
    public void LowRate_APreviouslyRunningSenderKeepsItsMinimumBeforeAPausedOne()
    {
        // Both video senders run at 500 kbit/s each (target 1 Mbit/s). When the target falls to 400 kbit/s, the first registered
        // sender is not favoured by registration order: the one that was running is kept, and each running sender fits only if its
        // minimum does. Minimums 150 + 150 = 300 fit in 400, so both run.
        var allocator = new BitrateAllocator();
        allocator.Register(Video());
        allocator.Register(Video());
        Allocate(allocator, 1_000_000);
        EncodingAllocation[] result = Allocate(allocator, 400_000);
        Assert.Equal(200_000, result[0].Bitrate);
        Assert.Equal(200_000, result[1].Bitrate);

        // At 250 kbit/s, only one minimum fits: the first sender is allocated its 150, the second cannot (100 left) and is paused.
        result = Allocate(allocator, 250_000);
        Assert.Equal(250_000, result[0].Bitrate);
        Assert.True(result[1].Paused);
    }

    [Fact]
    public void Hysteresis_AppliesOnlyToASenderLastAllocatedZero()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());

        // At 100 kbit/s the video is paused (allocated zero).
        Allocate(allocator, 100_000);

        // Its resume threshold is 150 + max(15, 20) = 170 kbit/s. At 160 kbit/s the target covers the minimums
        // (156) but the sum minus audio is below the threshold: still paused.
        EncodingAllocation[] result = Allocate(allocator, 160_000);
        Assert.True(result[1].Paused);

        // At 200 kbit/s each sender has min + extra: video 150 + 22 = 172 >= 170: it resumes.
        result = Allocate(allocator, 200_000);
        Assert.False(result[1].Paused);
        Assert.True(result[1].Bitrate >= 150_000);

        // A sender that is running keeps going at its plain minimum: 156 kbit/s needs no extra.
        result = Allocate(allocator, 156_000);
        Assert.False(result[1].Paused);
        Assert.Equal(150_000, result[1].Bitrate);
    }

    [Fact]
    public void Hysteresis_ThresholdIsMinimumPlusTheLargerOfTenPercentAndTwentyKilobits()
    {
        // Minimum 400 kbit/s: 10% = 40 kbit/s, above the 20 kbit/s floor: the threshold is 440.
        var allocator = new BitrateAllocator();
        allocator.Register(Video(400_000, 8_000_000));
        Allocate(allocator, 0);
        Assert.True(Allocate(allocator, 439_999)[0].Paused);
        Assert.False(Allocate(allocator, 440_000)[0].Paused);
    }

    [Fact]
    public void AboveTheSumOfTheMaximums_EveryoneGetsItsMaximum_AndOnlyElasticSendersTakeSurplusUpToTwiceIt()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video(100_000, 500_000));
        EncodingAllocation[] result = Allocate(allocator, 2_000_000);
        Assert.Equal(32_000, result[0].Bitrate);
        Assert.Equal(1_000_000, result[1].Bitrate);
    }

    [Fact]
    public void AboveTheSumOfTheMaximums_SurplusBelowTheElasticLimitIsSharedEvenly()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 500_000));
        allocator.Register(Video(100_000, 500_000));
        EncodingAllocation[] result = Allocate(allocator, 1_400_000);
        Assert.Equal(700_000, result[0].Bitrate);
        Assert.Equal(700_000, result[1].Bitrate);
    }

    [Fact]
    public void NonElasticSenders_NeverExceedTheirMaximum()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 500_000, elastic: false));
        EncodingAllocation[] result = Allocate(allocator, 5_000_000);
        Assert.Equal(500_000, result[0].Bitrate);
    }

    // Design V-S5 section 4.5: a camera that runs and a screen that starts later, with too little for both.
    [Fact]
    public void LowRate_APausedSenderOfAHigherPriorityComesBeforeARunningLowerOne()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, priority: AllocationPriority.Low));
        Assert.Equal(150_000, Allocate(allocator, 150_000)[0].Bitrate);

        allocator.Register(Video(120_000, priority: AllocationPriority.Medium));
        EncodingAllocation[] result = Allocate(allocator, 180_000);

        Assert.True(result[0].Paused);
        Assert.Equal(180_000, result[1].Bitrate);
    }

    [Fact]
    public void LowRate_WhatAHigherPriorityCannotResumeWith_GoesToALowerOne_AndItIsAskedFirstAgain()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, priority: AllocationPriority.Low));
        allocator.Register(Video(500_000, priority: AllocationPriority.High));

        EncodingAllocation[] result = Allocate(allocator, 200_000);
        Assert.Equal(200_000, result[0].Bitrate);
        Assert.True(result[1].Paused);

        result = Allocate(allocator, 580_000);
        Assert.True(result[0].Paused);
        Assert.Equal(580_000, result[1].Bitrate);
    }

    [Fact]
    public void LowRate_WithinOnePriority_TheRunningOneKeepsItsPlace()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000));
        Assert.Equal(150_000, Allocate(allocator, 150_000)[0].Bitrate);
        allocator.Register(Video(100_000));

        EncodingAllocation[] result = Allocate(allocator, 150_000);

        Assert.Equal(150_000, result[0].Bitrate);
        Assert.True(result[1].Paused);
    }

    [Fact]
    public void LowRate_AnEnforcedMinimumStands_WhateverThePriority()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, priority: AllocationPriority.High));
        allocator.Register(Audio(min: 6_000, max: 32_000) with { Priority = AllocationPriority.VeryLow });

        EncodingAllocation[] result = Allocate(allocator, 50_000);

        Assert.True(result[0].Paused);
        Assert.True(result[1].Bitrate >= 6_000);
    }

    private static BitrateAllocator ThreeLayers(bool elastic = false)
    {
        var allocator = new BitrateAllocator();
        allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Video,
            Elastic = elastic,
            Encodings = new[] { new EncodingRange(100_000, 300_000), new EncodingRange(400_000, 800_000), new EncodingRange(1_000_000, 2_000_000) },
        });
        return allocator;
    }

    [Theory]
    [InlineData(250_000L, 250_000L, 0L, 0L)]
    [InlineData(300_000L, 300_000L, 0L, 0L)]
    [InlineData(699_999L, 300_000L, 0L, 0L)]
    [InlineData(700_000L, 300_000L, 400_000L, 0L)]
    [InlineData(1_100_000L, 300_000L, 800_000L, 0L)]
    [InlineData(2_100_000L, 300_000L, 800_000L, 1_000_000L)]
    [InlineData(3_100_000L, 300_000L, 800_000L, 2_000_000L)]
    [InlineData(5_000_000L, 300_000L, 800_000L, 2_000_000L)]
    public void Layers_FillOneAtATimeAndEachNeedsItsMinimum(long target, long layer0, long layer1, long layer2)
    {
        // A layer takes up to its maximum before the next layer gets anything; the next layer needs its minimum. At 699,999
        // layer 0 takes its 300,000 and layer 1 would get 399,999, below its 400,000 minimum: off.
        EncodingAllocation[] result = Allocate(ThreeLayers(), target);
        Assert.Equal(layer0, result[0].Bitrate);
        Assert.Equal(layer1, result[1].Bitrate);
        Assert.Equal(layer2, result[2].Bitrate);
        Assert.Equal(result[2].Bitrate == 0, result[2].Paused);
    }

    [Fact]
    public void Layers_AboveTheSumOfTheMaximums_AnElasticSenderGivesTheSurplusToTheTopLayer()
    {
        EncodingAllocation[] result = Allocate(ThreeLayers(elastic: true), 5_000_000);
        Assert.Equal(300_000, result[0].Bitrate);
        Assert.Equal(800_000, result[1].Bitrate);
        Assert.Equal(3_900_000, result[2].Bitrate);
    }

    [Fact]
    public void Layers_ALayerThatWasOffNeedsTheHysteresisToTurnOnAgain()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Video,
            Elastic = false,
            Encodings = new[] { new EncodingRange(100_000, 300_000), new EncodingRange(400_000, 800_000), new EncodingRange(1_000_000, 2_000_000) },
        });

        // 1.2 Mbit/s: layers 0 and 1 are full (1,100 kbit/s) and layer 2 gets 100 kbit/s, below its minimum: off.
        EncodingAllocation[] result = Allocate(allocator, 1_200_000);
        Assert.True(result[2].Paused);

        // The remainder is 1,050 kbit/s at 2.15 Mbit/s: the layer's plain minimum 1,000 is covered, but it was off, so
        // its threshold is 1,000 + max(100, 20) = 1,100 kbit/s: still off.
        result = Allocate(allocator, 2_150_000);
        Assert.True(result[2].Paused);

        // 2.25 Mbit/s leaves 1,150 kbit/s: on.
        result = Allocate(allocator, 2_250_000);
        Assert.Equal(1_150_000, result[2].Bitrate);

        // Once on, it stays on at its plain minimum.
        result = Allocate(allocator, 2_100_000);
        Assert.Equal(1_000_000, result[2].Bitrate);
    }

    [Fact]
    public void InactiveEncodings_AreLeftOutOfTheMinimumAndTheMaximum()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Video,
            Elastic = false,
            Encodings = new[] { new EncodingRange(100_000, 300_000, active: false), new EncodingRange(400_000, 800_000), new EncodingRange(1_000_000, 2_000_000, active: false) },
        });
        Assert.Equal(800_000, allocator.Limits.MaxAllocatableBitrate);
        EncodingAllocation[] result = Allocate(allocator, 5_000_000);
        Assert.Equal([0L, 800_000, 0], result.Select(entry => entry.Bitrate));
    }

    [Fact]
    public void Limits_SumTheEnforcedMinimumsTheMaximumsAndTheVideoPadding()
    {
        var allocator = new BitrateAllocator();
        Assert.Equal(default, allocator.Limits);
        allocator.Register(Audio());
        allocator.Register(Video(150_000, 8_000_000, priorityBitrate: 300_000));
        AllocationLimits limits = allocator.Limits;
        Assert.Equal(6_000, limits.MinAllocatableBitrate);
        Assert.Equal(8_032_000, limits.MaxAllocatableBitrate);
        Assert.Equal(300_000, limits.MaxPaddingBitrate);
    }

    [Fact]
    public void Limits_AudioNeverAsksForPadding()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        Allocate(allocator, 0);
        Assert.Equal(0, allocator.Limits.MaxPaddingBitrate);
    }

    [Fact]
    public void Limits_APausedVideoSenderAsksForPaddingUpToItsResumeThreshold()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Video(150_000, 8_000_000, priorityBitrate: 100_000));
        Allocate(allocator, 0);
        Assert.Equal(170_000, allocator.Limits.MaxPaddingBitrate);
    }

    [Fact]
    public void RegisterUpdateUnregister_ChangeTheLimits()
    {
        var allocator = new BitrateAllocator();
        AllocationHandle audio = allocator.Register(Audio());
        AllocationHandle video = allocator.Register(Video());
        Assert.Equal(2, allocator.SenderCount);
        Assert.Equal(2, allocator.EncodingCount);
        allocator.Unregister(video);
        Assert.Equal(32_000, allocator.Limits.MaxAllocatableBitrate);
        allocator.Update(audio, Audio(8_000, 24_000));
        Assert.Equal(8_000, allocator.Limits.MinAllocatableBitrate);
        allocator.Unregister(video);
        allocator.Unregister(audio);
        Assert.Equal(0, allocator.SenderCount);
        Assert.Equal(default, allocator.Limits);
    }

    [Fact]
    public void Update_OfAnUnknownHandleThrows()
    {
        var allocator = new BitrateAllocator();
        Assert.Throws<ArgumentException>(() => allocator.Update(new AllocationHandle(5), Audio()));
    }

    [Fact]
    public void Allocate_NeedsAResultBufferLargeEnough()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());
        Assert.Throws<ArgumentException>(() => allocator.Allocate(1_000_000, new EncodingAllocation[1]));
        allocator.Allocate(1_000_000, new EncodingAllocation[5]);
    }

    [Fact]
    public void Allocate_WithNoSenders_DoesNothing()
    {
        new BitrateAllocator().Allocate(1_000_000, []);
    }

    [Fact]
    public void ResultsFollowRegistrationOrderAndNameTheirSender()
    {
        var allocator = new BitrateAllocator();
        AllocationHandle audio = allocator.Register(Audio());
        AllocationHandle video = allocator.Register(Video());
        EncodingAllocation[] result = Allocate(allocator, 1_000_000);
        Assert.Equal(audio, result[0].Handle);
        Assert.Equal(video, result[1].Handle);
        Assert.Equal(0, result[1].EncodingIndex);
    }

    [Fact]
    public void ProtectionOverhead_RaisesTheResumeThreshold()
    {
        // With 20% protection overhead a sender's minimum, once it has run, is inflated by 20% in the hysteresis check
        // (libwebrtc MinBitrateWithHysteresis): the normal path needs min + extra >= 1.2 x min.
        var allocator = new BitrateAllocator();
        allocator.Register(Video(100_000, 8_000_000) with { ProtectionOverhead = 0.2 });
        Allocate(allocator, 500_000);

        // A single sender: extra per sender is the target minus its minimum, so 100 + 20 = 120 kbit/s is needed.
        Assert.True(Allocate(allocator, 119_999)[0].Bitrate < 120_000);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.0)]
    [InlineData(double.NaN)]
    public void Register_RejectsAnInvalidProtectionOverhead(double overhead)
    {
        var allocator = new BitrateAllocator();
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { ProtectionOverhead = overhead }));
    }

    [Fact]
    public void Register_RejectsInvalidConfigurations()
    {
        var allocator = new BitrateAllocator();
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Encodings = default }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Encodings = new[] { new EncodingRange(500, 100) } }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Encodings = new[] { new EncodingRange(-1, 100) } }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { PriorityBitrate = -1 }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Kind = (AllocationKind)9 }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Priority = (AllocationPriority)9 }));
        Assert.Throws<ArgumentException>(() => allocator.Register(Video() with { Encodings = new EncodingRange[BitrateAllocator.MaxEncodingsPerSender + 1] }));
    }

    [Fact]
    public void Register_RefusesMoreThanTheMaximumNumberOfSenders()
    {
        var allocator = new BitrateAllocator();
        for (int i = 0; i < BitrateAllocator.MaxSenders; i++)
        {
            allocator.Register(Audio());
        }

        Assert.Throws<ArgumentException>(() => allocator.Register(Audio()));
    }

    [Fact]
    public void Allocation_IsDeterministic()
    {
        long Run()
        {
            var allocator = new BitrateAllocator();
            allocator.Register(Audio());
            allocator.Register(Video());
            allocator.Register(Video(100_000, 4_000_000, AllocationPriority.High));
            var random = new Random(11);
            long hash = 7;
            for (int i = 0; i < 500; i++)
            {
                foreach (EncodingAllocation entry in Allocate(allocator, random.Next(0, 6_000_000)))
                {
                    hash = hash * 31 + entry.Bitrate;
                }
            }

            return hash;
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void BelowTheSumOfTheMaximums_TheAllocationNeverExceedsTheTargetExceptForEnforcedMinimums()
    {
        var allocator = new BitrateAllocator();
        allocator.Register(Audio());
        allocator.Register(Video());
        allocator.Register(Video(100_000, 4_000_000, AllocationPriority.High));
        var random = new Random(5);
        for (int i = 0; i < 1000; i++)
        {
            long target = random.Next(0, 10_000_000);
            long sum = Allocate(allocator, target).Sum(entry => entry.Bitrate);

            // Below the sum of the maximums (12.032 Mbit/s) an allocation never exceeds the target, but an enforced minimum.
            Assert.True(sum <= Math.Max(target, 6_000), $"target {target}: allocated {sum}");
        }
    }
}
