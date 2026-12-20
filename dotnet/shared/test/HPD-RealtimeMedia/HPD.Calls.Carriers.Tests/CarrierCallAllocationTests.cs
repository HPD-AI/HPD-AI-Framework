#nullable enable

using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Calls.Carriers.Tests;

/// <summary>
/// Steady-state allocation of a running carrier call over a stream-backed WebSocket pair, measured
/// process-wide (the fake carrier included), so it runs in the timing collection, alone. Meaningful
/// in Release builds only: Debug compiles async state machines as classes.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierCallAllocationTests(ITestOutputHelper output)
{
    private const int WarmupFrames = 100;
    private const int MeasuredFrames = 500;

    // The VSTest host batches the results of finished tests and serializes the batch on a timer 1.5 s after
    // the first of them. That is tens of kilobytes allocated in this process, at an arbitrary moment of the
    // next test, inside a process-wide measurement. Waiting past the interval first lets the batch of the
    // tests before this one go out before the measured window opens.
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    [ReleaseOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteadyStateMedia_BothWays_AllocatesUnder160BytesPerFrame(bool detectInBandDtmf)
    {
        await Task.Delay(HostResultBatchSettle);
        var inbound = new CountingSink();
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { Audio = new CallAudioOptions { InboundAudioSink = inbound, DetectInBandDtmf = detectInBandDtmf } });
        IAudioSink outbound = harness.Call.Audio.Outbound!;
        short[] tone = TestAudio.Tone(160);
        AudioFrame frame = TestAudio.Frame(tone);

        await StreamAsync(harness, outbound, tone, frame, 0, WarmupFrames);
        await TestAudio.WaitUntilAsync(() => inbound.Frames == WarmupFrames && harness.Peer.MediaCount == WarmupFrames);

        long before = GC.GetTotalAllocatedBytes(precise: true);
        await StreamAsync(harness, outbound, tone, frame, WarmupFrames, MeasuredFrames);
        await TestAudio.WaitUntilAsync(() => inbound.Frames == WarmupFrames + MeasuredFrames && harness.Peer.MediaCount == WarmupFrames + MeasuredFrames);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        double perFrame = allocated / (2.0 * MeasuredFrames);
        CarrierCallStatistics statistics = harness.Call.CarrierStatistics;
        output.WriteLine($"{allocated} bytes over {2 * MeasuredFrames} frames: {perFrame:F1} bytes per frame; {statistics.MarksSent} marks sent, {statistics.MarksAcknowledged} echoed.");

        // A frame copied per direction would cost far more: a 320-byte PCM copy and a message copy,
        // with array headers. What remains is background work spread over the window (timers, the
        // thread pool, the test host) and the once-a-second marks.
        Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
        Assert.Equal(0, statistics.DroppedMessages);
        Assert.True(statistics.MarksAcknowledged > 0);
    }

    [ReleaseOnlyFact]
    public async Task SendDtmf_UnderBackpressure_AllocatesUnder1KiBPerDigit()
    {
        await Task.Delay(HostResultBatchSettle);
        await using CallHarness harness = await CallHarness.StartAsync();
        const int Warmup = 5;
        const int Measured = 20;

        // Each call queues two digits (100 ms tone, 50 ms gap each): 15 whole frames. Twenty calls are
        // 6 s of audio, so the 2 s queue fills and the later digits wait for room.
        for (int i = 0; i < Warmup; i++)
        {
            await harness.Call.Dtmf.SendAsync("12");
        }

        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == Warmup * 15);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < Measured; i++)
        {
            await harness.Call.Dtmf.SendAsync("12");
        }

        // One wait for the queue to drain: polling would allocate inside the window.
        await Task.Delay(TimeSpan.FromMilliseconds(2600));
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == (Warmup + Measured) * 15);
        double perDigit = allocated / (2.0 * Measured);
        output.WriteLine($"{allocated} bytes over {2 * Measured} digits: {perDigit:F1} bytes per digit, the paced sending of their 7.5 frames each included.");

        // Each digit is rendered into one reused buffer and queued whole, and a digit waiting for room
        // waits on a reused signal. What remains is each call's digit array and async state, and the
        // process-wide background of the window (about 25 bytes per frame in the steady-state test).
        Assert.True(perDigit < 1024, $"{perDigit:F1} bytes per digit.");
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
