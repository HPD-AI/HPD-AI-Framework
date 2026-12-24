#nullable enable

using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Design section 7, with both directions running: nothing is allocated per packet or per frame.</summary>
[Collection(nameof(AllocationCollection))]
public sealed class DuplexAllocationTests(ITestOutputHelper output)
{
    // As for the send half alone: every slot of the retransmission store has to have held a packet of the largest size.
    private const int Warmup = 8_000;
    private const int Measured = 6_000;

    [ReleaseOnlyFact]
    public async Task TwoPipelinesThatSendAndReceive_AllocateNothing()
    {
        RecordingSink[] sinks = [new(TimeProvider.System) { Records = false }, new(TimeProvider.System) { Records = false }];

        // Packets of one large size and a smaller one in each frame, so that the slots are filled soon.
        await using var kit = new DuplexKit(
            _ => new DuplexCodecs(new SendAllocationTests.Encoder(3_000, 3_000), new FakeDecoder()),
            sinks);
        using var pool = new RecyclingVideoFramePool();
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 180 };
        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                for (int side = 0; side < 2; side++)
                {
                    OwnedVideoFrame frame = pool.Rent(format);
                    Assert.True(kit.Ends[side].Pipeline.OutboundVideo!.TryWrite(frame));
                }

                kit.Run(34, tick: 34.0 / 4);
            }
        }

        Frames(Warmup);
        await Task.Delay(TimeSpan.FromSeconds(2));      // the test host's batch of results, as in SendAllocationTests
        GC.Collect();
        int[] received = [sinks[0].Count, sinks[1].Count];
        long before = GC.GetTotalAllocatedBytes(precise: true);
        Frames(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"{allocated} bytes over {sinks[0].Count - received[0]} and {sinks[1].Count - received[1]} frames.");
        Assert.InRange(sinks[0].Count - received[0], Measured - 5, Measured + 5);
        Assert.InRange(sinks[1].Count - received[1], Measured - 5, Measured + 5);

        // One object of the smallest size per frame and direction would be 288 KB.
        Assert.True(allocated <= 64 * 1024, $"{allocated} bytes were allocated.");
    }
}
