#nullable enable

using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Audio.Carriers.Tests;

/// <summary>
/// Steady-state allocation of a running carrier call over a stream-backed WebSocket pair, measured
/// process-wide (the fake carrier included), so it runs in the timing collection, alone. Meaningful
/// in Release builds only: Debug compiles async state machines as classes.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierAudioCallAllocationTests(ITestOutputHelper output)
{
    private const int WarmupFrames = 100;
    private const int MeasuredFrames = 500;

    [ReleaseOnlyFact]
    public async Task SteadyStateMedia_BothWays_AllocatesUnder160BytesPerFrame()
    {
        var inbound = new CountingSink();
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierAudioCallOptions { InboundAudioSink = inbound });
        IAudioSink outbound = harness.Call.OutboundAudio!;
        short[] tone = TestAudio.Tone(160);
        AudioFrame frame = TestAudio.Frame(tone);

        await StreamAsync(harness, outbound, tone, frame, 0, WarmupFrames);
        await TestAudio.WaitUntilAsync(() => inbound.Frames == WarmupFrames && harness.Peer.MediaCount == WarmupFrames);

        long before = GC.GetTotalAllocatedBytes(precise: true);
        await StreamAsync(harness, outbound, tone, frame, WarmupFrames, MeasuredFrames);
        await TestAudio.WaitUntilAsync(() => inbound.Frames == WarmupFrames + MeasuredFrames && harness.Peer.MediaCount == WarmupFrames + MeasuredFrames);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        double perFrame = allocated / (2.0 * MeasuredFrames);
        CarrierAudioCallStatistics statistics = harness.Call.CarrierStatistics;
        output.WriteLine($"{allocated} bytes over {2 * MeasuredFrames} frames: {perFrame:F1} bytes per frame; {statistics.MarksSent} marks sent, {statistics.MarksAcknowledged} echoed.");

        // A frame copied per direction would cost far more: a 320-byte PCM copy and a message copy,
        // with array headers. What remains is background work spread over the window (timers, the
        // thread pool, the test host) and the once-a-second marks.
        Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
        Assert.Equal(0, statistics.DroppedMessages);
        Assert.True(statistics.MarksAcknowledged > 0);
    }

    private static async Task StreamAsync(CallHarness harness, IAudioSink outbound, short[] tone, AudioFrame frame, int first, int frames)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = first; i < first + frames; i++)
        {
            await timer.WaitForNextTickAsync();
            harness.Peer.SendMedia(tone, i * 20L, i + 1);
            Assert.True(outbound.TryWrite(frame));
        }
    }

    private sealed class CountingSink : IAudioFrameViewSink
    {
        private long frames;

        public long Frames => Interlocked.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            if (frame.Data.IsEmpty)
            {
                return false;
            }

            Interlocked.Increment(ref frames);
            return true;
        }
    }
}
