#nullable enable

using HPD.Media.Congestion;
using Xunit.Abstractions;

namespace HPD.Media.Congestion.Tests;

/// <summary>Runs only in Release builds, where the JIT does not extend lifetimes and allocations are as in production.</summary>
public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CongestionAllocationCollection
{
    public const string Name = "CongestionAllocation";
}

/// <summary>
/// The allocation gates of design section 10: the controller's per-packet and per-report paths and the allocator's re-allocation
/// allocate nothing per call, 16 KiB at most over 3,000 packets. Inputs are built before the measured region. The measurement waits out
/// the test host's result batch first (the P6 settle) and counts the measuring thread's allocations only.
/// </summary>
[Collection(CongestionAllocationCollection.Name)]
public sealed class AllocationTests(ITestOutputHelper output)
{
    // The send history grows in steps while it fills: 10 s at 250 packets per second is 2,500 entries, so 3,000 packets (12 s) of
    // warm-up bring it to its final size before the measured region.
    private const int Warmup = 3000;
    private const int Measured = 3000;
    private const int Gate = 16 * 1024;

    // The test host allocates results on its own threads for a while after a test starts.
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    [ReleaseOnlyFact]
    public async Task Controller_PacketsFeedbackAndProcess_AllocateNothingPerCall()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var controller = new CongestionController(new CongestionControllerOptions { TimeProvider = clock });
        controller.OnAllocationLimits(new AllocationLimits { MinAllocatableBitrate = 6_000, MaxAllocatableBitrate = 8_000_000, MaxPaddingBitrate = 100_000 });

        // 1,200-byte packets 4 ms apart, in feedback reports of 25 packets (100 ms) arriving 30 ms after their last packet; one packet
        // in 20 is lost, and every other one of those is reported received in the next report, taken back or too late for it. All
        // observation arrays exist before the measured region. From the 16th second, in the measured region, the path delivers at a
        // third of the rate for 2 s with a queue of 300 ms and more, which the controller drains.
        // The queue grows by 8 ms with each packet of the slow spell, up to 4 s, and is gone after it.
        static long QueueAt(long number) => number is > 4000 and <= 4500 ? 300_000 + (number - 4000) * 8_000 : 0;

        const int perReport = 25;
        int reports = (Warmup + Measured) / perReport;
        var batches = new PacketObservation[reports][];
        long sequence = 1;
        for (int r = 0; r < reports; r++)
        {
            long late = r == 0 ? 0 : Enumerable.Range((r - 1) * perReport + 1, perReport).FirstOrDefault(number => number % 40 == 0);
            batches[r] = new PacketObservation[late == 0 ? perReport : perReport + 1];
            for (int i = 0; i < perReport; i++, sequence++)
            {
                bool lost = sequence % 20 == 0;
                batches[r][i] = new PacketObservation
                {
                    TransportSequence = sequence,
                    Received = !lost,
                    ArrivalTicks = (1_000_000 + sequence * 4_000 + 25_000 + QueueAt(sequence)) * 10 + 900_000_000,
                };
            }

            if (late != 0)
            {
                batches[r][perReport] = new PacketObservation
                {
                    TransportSequence = late,
                    Received = true,
                    ArrivalTicks = (1_000_000 + late * 4_000 + 90_000 + QueueAt(late)) * 10 + 900_000_000,
                };
            }
        }

        long timestamp = clock.GetTimestamp();
        long step = 4_000 * 10;
        long next = 1;
        long lowest = long.MaxValue;

        void Run(int packets)
        {
            for (int i = 0; i < packets; i++, next++)
            {
                controller.OnPacketSent(new SentPacketInfo
                {
                    TransportSequence = next,
                    SendTicks = timestamp,
                    SizeBytes = 1200,
                    Class = CongestionPacketClass.Video,
                });
                timestamp += step;
                if (next % perReport == 0)
                {
                    long arrival = timestamp + 30_000 * 10;
                    controller.OnTransportFeedback(batches[(next - 1) / perReport], arrival);
                }

                if (next % 6 == 0)
                {
                    // The transport's 25 ms timer: about every sixth packet at this rate.
                    _ = controller.Process(timestamp);
                    CongestionState state = controller.State;
                    if (next > 4000 && next <= 4600)
                    {
                        lowest = Math.Min(lowest, state.TargetBitrate);
                    }
                }
            }
        }

        Run(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(Measured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"{allocated} bytes over {Measured} packets, {Measured / perReport} feedback reports and {Measured / 6} Process calls.");
        Assert.True(allocated <= Gate, $"{allocated} bytes were allocated over {Measured} packets.");
        Assert.Equal(0, controller.State.UnmatchedObservations);

        // At most 0.6 of the 800 kbit/s the slow spell delivers: the drain ran.
        Assert.True(lowest <= 480_000, $"the queue was not drained: {lowest}");
    }

    [ReleaseOnlyFact]
    public async Task Controller_RfcFeedbackMatchingBySsrcAndSequence_AllocatesNothingPerCall()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var controller = new CongestionController(new CongestionControllerOptions { TimeProvider = clock, Matching = CongestionPacketMatching.SsrcAndRtpSequence });
        const int perReport = 25;
        int reports = (Warmup + Measured) / perReport;
        var batches = new PacketObservation[reports][];
        long sequence = 1;
        for (int r = 0; r < reports; r++)
        {
            batches[r] = new PacketObservation[perReport];
            for (int i = 0; i < perReport; i++, sequence++)
            {
                batches[r][i] = new PacketObservation
                {
                    Ssrc = sequence % 3 == 0 ? 7u : 9u,
                    RtpSequence = (ushort)(sequence / 3 * 2 + (sequence % 3 == 0 ? 0 : 1 + sequence % 3 - 1)),
                    Received = true,
                    ArrivalTicks = (1_000_000 + sequence * 4_000 + 25_000) * 10 + 900_000_000,
                };
            }
        }

        long timestamp = clock.GetTimestamp();
        long next = 1;
        ushort sevenSequence = 0;
        ushort nineSequence = 0;

        void Run(int packets)
        {
            for (int i = 0; i < packets; i++, next++)
            {
                bool seven = next % 3 == 0;
                controller.OnPacketSent(new SentPacketInfo
                {
                    TransportSequence = next,
                    Ssrc = seven ? 7u : 9u,
                    RtpSequence = seven ? sevenSequence++ : nineSequence++,
                    SendTicks = timestamp,
                    SizeBytes = 1000,
                });
                timestamp += 40_000;
                if (next % perReport == 0)
                {
                    controller.OnTransportFeedback(batches[(next - 1) / perReport], timestamp + 300_000);
                }

                if (next % 6 == 0)
                {
                    _ = controller.Process(timestamp);
                }
            }
        }

        // The observations name RTP sequences the sender numbers per SSRC; rebuild them from the same counters.
        ushort s7 = 0;
        ushort s9 = 0;
        sequence = 1;
        for (int r = 0; r < reports; r++)
        {
            for (int i = 0; i < perReport; i++, sequence++)
            {
                bool seven = sequence % 3 == 0;
                batches[r][i] = batches[r][i] with { Ssrc = seven ? 7u : 9u, RtpSequence = seven ? s7++ : s9++ };
            }
        }

        Run(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(Measured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"{allocated} bytes over {Measured} packets matched by SSRC and RTP sequence.");
        Assert.True(allocated <= Gate, $"{allocated} bytes were allocated over {Measured} packets.");
        Assert.Equal(0, controller.State.UnmatchedObservations);
    }

    [ReleaseOnlyFact]
    public async Task Allocator_ReAllocation_AllocatesNothingPerCall()
    {
        var allocator = new BitrateAllocator(TimeProvider.System);
        allocator.Register(new AllocationConfig { Kind = AllocationKind.Audio, Priority = AllocationPriority.High, EnforceMinimum = true, PriorityBitrate = 32_000, Encodings = new[] { new EncodingRange(6_000, 32_000, 32_000) } });
        allocator.Register(new AllocationConfig
        {
            Kind = AllocationKind.Video,
            Elastic = true,
            PriorityBitrate = 300_000,
            Encodings = new[] { new EncodingRange(100_000, 300_000, 300_000), new EncodingRange(400_000, 800_000, 800_000), new EncodingRange(1_000_000, 2_000_000, 2_000_000) },
        });
        allocator.Register(new AllocationConfig { Kind = AllocationKind.Video, Priority = AllocationPriority.High, Elastic = true, Encodings = new[] { new EncodingRange(150_000, 4_000_000, 4_000_000) } });
        var result = new EncodingAllocation[allocator.EncodingCount];
        var random = new Random(3);
        long[] targets = new long[Warmup + Measured];
        for (int i = 0; i < targets.Length; i++)
        {
            targets[i] = random.Next(0, 12_000_000);
        }

        void Run(int from, int count)
        {
            for (int i = from; i < from + count; i++)
            {
                allocator.Allocate(targets[i], result);
                _ = allocator.Limits;
            }
        }

        Run(0, Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(Warmup, Measured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"{allocated} bytes over {Measured} allocations of three senders and five encodings.");
        Assert.True(allocated <= Gate, $"{allocated} bytes were allocated over {Measured} allocations.");
    }

    [ReleaseOnlyFact]
    public async Task CircuitBreaker_PacketsReportsAndProcess_AllocateNothingPerCall()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var breaker = new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { TimeProvider = clock });
        long timestamp = clock.GetTimestamp();
        uint highest = 0;

        void Run(int packets)
        {
            for (int i = 0; i < packets; i++)
            {
                breaker.OnPacketSent(timestamp, 1, 160, startsFrame: true);
                timestamp += 200_000;
                highest++;
                if (i % 5 == 4)
                {
                    breaker.OnTransportFeedback(timestamp, 0.001, TimeSpan.FromMilliseconds(40));
                }

                if (i % 250 == 249)
                {
                    breaker.OnRtcpReceived(timestamp, 60);
                    _ = breaker.OnReportBlock(new ReportBlockObservation
                    {
                        ReceiveTicks = timestamp,
                        Ssrc = 1,
                        FractionLost = 128,
                        ExtendedHighestSequence = highest,
                        RoundTripTime = TimeSpan.FromSeconds(2),
                        BlocksInReport = 1,
                    });
                }

                if (i % 5 == 0)
                {
                    _ = breaker.Process(timestamp);
                }
            }
        }

        // Every report's loss would trip on its own: each trip waits, and the feedback drops it 2 s later.
        Run(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(Measured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"{allocated} bytes over {Measured} packets.");
        Assert.True(allocated <= Gate, $"{allocated} bytes were allocated over {Measured} packets.");
        Assert.Equal(CircuitBreakerState.Normal, breaker.State);
    }
}
