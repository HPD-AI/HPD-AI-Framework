#nullable enable

using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VideoAllocationCollection
{
    public const string Name = "VideoAllocation";
}

/// <summary>
/// Encode, packetise, depacketise and decode with the native codecs and a pre-sized frame pool allocate no managed memory per
/// frame. The work is synchronous on the test thread, so that thread's counter measures it.
/// </summary>
[Collection(VideoAllocationCollection.Name)]
public sealed class AllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 120;
    private const int Measured = 300;

    [LibVpxFact]
    public Task Vp8_SteadyState_AllocatesNothing() => Gate(VideoPipeline.Vp8Format);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_SteadyState_AllocatesNothing(H264PacketizationMode mode) => Gate(VideoPipeline.H264Format(mode));

    private async Task Gate(EncodedVideoFormat format)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format);
        int index = 0;
        for (; index < Warmup; index++)
        {
            // A keyframe in the warmup sizes what only its many packets need.
            if (index == Warmup / 2)
            {
                pipeline.Encoder.RequestKeyFrame();
            }

            pipeline.Send(index);
        }

        int decoded = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (; index < Warmup + Measured; index++)
        {
            if (pipeline.Send(index).Decoded == VideoCodecStatus.Success)
            {
                decoded++;
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"{RoundTripScenarios.Name(format)}: {allocated} bytes over {Measured} frames, {decoded} decoded.");
        Assert.True(decoded > Measured / 2);
        Assert.Equal(0, allocated);
    }
}
