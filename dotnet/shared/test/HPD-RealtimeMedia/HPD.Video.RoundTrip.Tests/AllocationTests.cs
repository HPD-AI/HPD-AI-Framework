#nullable enable

using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// A frame goes through the sending pipeline (encoder, packetiser, sender, pacer, SRTP) and the receiving one (SRTP, assembler,
/// decoder, sink) with the native codecs, and no managed memory is allocated per frame or per packet (design section 7).
/// </summary>
/// <remarks>
/// <para>
/// The measured frames leave a few allocations that are not per frame: the codec's output buffer the first time a frame is
/// larger than any before (<c>ArrayPool</c>), and one RTCP report of each transport. The whole process is counted too,
/// because the transport sends from a loop on the thread pool; it includes what the test host does by itself, about 2 kB a
/// second.
/// </para>
/// <para>
/// So the bounds are not zero. An object of the smallest size (24 bytes) for every frame is 72 kB on the test thread, and one
/// for every packet is over 400 kB in the process; either fails.
/// </para>
/// </remarks>
[Collection(VideoMeasurementCollection.Name)]
public sealed class AllocationTests(ITestOutputHelper output)
{
    // The resend store's buffers grow to packet size as they are first used, so every slot has to have held a large packet.
    private const int Warmup = 1_500;
    private const int Measured = 3_000;
    private const long TestThreadBound = 48 * 1024;
    private const long ProcessBound = 256 * 1024;

    [ReleaseLibVpxFact]
    public Task Vp8_SteadyState_AllocatesNothingPerFrame() => Gate(Wire.Vp8);

    [ReleaseOpenH264Theory]
    [InlineData(Wire.H264Mode0)]
    [InlineData(Wire.H264Mode1)]
    public Task H264_SteadyState_AllocatesNothingPerFrame(Wire wire) => Gate(wire);

    private async Task Gate(Wire wire)
    {
        await using Call call = Call.Start(new Section { Wire = wire }, records: false);
        call.Encoding(maxBitrate: 1_500_000);
        int index = 0;
        for (; index < Warmup; index++)
        {
            // Keyframes in the warmup size what only their many packets need.
            if (index % 300 == 150)
            {
                call.Receiving.RequestKeyFrame();
                call.Pump();
            }

            call.Frame(index);
        }

        // The test host sends its batch of results on a timer, on other threads.
        await Task.Delay(TimeSpan.FromSeconds(2));
        GC.Collect();
        int delivered = call.DeliveredCount;
        int packets = call.PacketsSent;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        long threadBefore = GC.GetAllocatedBytesForCurrentThread();
        for (; index < Warmup + Measured; index++)
        {
            call.Frame(index);
        }

        long thread = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
        long process = GC.GetTotalAllocatedBytes(precise: true) - before;
        delivered = call.DeliveredCount - delivered;
        output.WriteLine(
            $"{RoundTripScenarios.Name(wire)}: {thread} bytes on the test thread and {process} in the process over {delivered} frames " +
            $"and {call.PacketsSent - packets} packets.");
        Assert.InRange(delivered, Measured * 9 / 10, Measured);
        Assert.InRange(thread, 0, TestThreadBound);
        Assert.InRange(process, 0, ProcessBound);
    }
}
