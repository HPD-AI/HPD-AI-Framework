#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Diagnostics;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Outbound scheduling over loopback UDP, measured where the packets arrive: bursts spread to one
/// frame duration apart, backpressure, talkspurts, clearing, and Sender Report timestamps.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionSchedulingTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;

    [Fact]
    public async Task Burst_OfOneHundredFrames_ArrivesTwentyMillisecondsApart()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(new AudioSendScheduling(), path => recorder = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;
        int warmup = await WarmUpAsync(sink, recorder!);

        long written = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(sink.PreferredFormat!.Value, 440, i)));
        }

        await recorder!.WaitForRtpAsync(warmup + 100, Timeout);
        var packets = recorder.Rtp()[warmup..];
        double[] gaps = Enumerable.Range(1, 99).Select(i => (packets[i].Ticks - packets[i - 1].Ticks) / TicksPerMs).ToArray();
        double mean = gaps.Average();
        double median = gaps.Order().ElementAt(gaps.Length / 2);
        double within = gaps.Count(gap => Math.Abs(gap - 20) <= 6) / (double)gaps.Length;
        double span = (packets[99].Ticks - written) / TicksPerMs;

        // Scheduling means no frame leaves ahead of its slot (first frame + 20 ms each); a burst shows
        // as frames leaving early. Frames leaving late only show the machine was busy, and the
        // pacer then catches up without sending ahead of the schedule. The schedule starts when the first frame is
        // sent, which is after it was written, so no slot lies before write + 20 ms each. The first arrival is not
        // the origin: on a busy machine it is itself late, and every frame after it would look early.
        double earliest = Enumerable.Range(0, 100)
            .Min(i => (packets[i].Ticks - written) / TicksPerMs - (20.0 * i));
        output.WriteLine($"Mean gap {mean:F2} ms, median {median:F2} ms, {within:P0} within 20 +-6 ms, span {span:F0} ms, max gap {gaps.Max():F1} ms, earliest {earliest:F1} ms against its slot.");

        Assert.True(earliest >= -6, $"A frame left {-earliest:F1} ms before its slot.");

        // Where each datagram lands in time carries the lateness of the OS timer wake-up (about 1 ms on Linux, 10 ms or more
        // on a coalescing macOS VM), so the per-gap median and spread are properties of the machine's timers, not of the
        // scheduler. What the scheduler guarantees on every platform: the long-run rate is one frame per 20 ms (the mean over
        // 99 gaps), a late wake-up is made up by sending the next frame on its own slot, not by sending frames back to back
        // (almost no gap near zero), and no gap grows to a missed slot.
        Assert.InRange(mean, 19, 21);
        Assert.True(gaps.Count(gap => gap < 5) <= 2, $"{gaps.Count(gap => gap < 5)} frames left back to back.");
        Assert.True(gaps.Max() < 60, $"A gap of {gaps.Max():F1} ms.");
        // 99 gaps of 20 ms; a frame may leave up to 1 ms before its slot.
        Assert.True(span >= 1975, $"The burst took {span:F0} ms.");
        AssertContiguous(packets);
        Assert.True(packets[0].Marker);
        Assert.All(packets.Skip(1), packet => Assert.False(packet.Marker));
    }

    [Fact]
    public async Task FullQueue_RefusesTryWriteAndMakesWriteAsyncWait()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(
            new AudioSendScheduling { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) },
            path => recorder = new RecordingPath(path));
        IClearableAudioSink sink = pair.Offerer.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;

        int accepted = 0;
        while (accepted < 50 && sink.TryWrite(Tone.Frame(format, 440, accepted)))
        {
            accepted++;
        }

        // The first frame goes out at once; ten more fill 200 ms of queue.
        output.WriteLine($"Accepted {accepted} frames; queued {sink.QueuedDuration.TotalMilliseconds} ms.");
        Assert.InRange(accepted, 10, 12);
        Assert.InRange(sink.QueuedDuration, TimeSpan.FromMilliseconds(180), TimeSpan.FromMilliseconds(200));

        var clock = Stopwatch.StartNew();
        ValueTask write = sink.WriteAsync(Tone.Frame(format, 440, accepted));
        Assert.False(write.IsCompleted);
        await write.AsTask().WaitAsync(Timeout);
        output.WriteLine($"WriteAsync waited {clock.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100));

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(TimeSpan.Zero, sink.QueuedDuration);
        await recorder!.WaitForRtpAsync(accepted + 1, Timeout);
        AssertContiguous(recorder.Rtp());
    }

    [Fact]
    public async Task Pause_StartsANewTalkspurtWithMarkerAndTimestampJump()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(new AudioSendScheduling(), path => recorder = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;

        for (int i = 0; i < 10; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(format, 440, i)));
        }

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);
        await Task.Delay(300);
        for (int i = 10; i < 20; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(format, 440, i)));
        }

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);
        await recorder!.WaitForRtpAsync(20, Timeout);
        var packets = recorder.Rtp();
        AssertContiguous(packets);
        Assert.Equal([0, 10], packets.Select((packet, index) => (packet, index)).Where(p => p.packet.Marker).Select(p => p.index));
        for (int i = 1; i < 20; i++)
        {
            if (i != 10)
            {
                Assert.Equal(160u, packets[i].Timestamp - packets[i - 1].Timestamp);
            }
        }

        double jumpMs = (packets[10].Timestamp - packets[9].Timestamp) / 8.0;
        output.WriteLine($"Timestamp step across the pause: {jumpMs} ms.");
        Assert.InRange(jumpMs, 300 - 20, 300 + 20);
    }

    [Fact]
    public async Task ClearAsync_StopsSendingAndTheNextFrameStartsATalkspurt()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(new AudioSendScheduling(), path => recorder = new RecordingPath(path));
        IClearableAudioSink sink = pair.Offerer.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;

        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(format, 440, i)));
        }

        await Task.Delay(200);
        Assert.True(sink.QueuedDuration > TimeSpan.FromSeconds(1));
        await sink.ClearAsync();
        long cleared = Stopwatch.GetTimestamp();
        Assert.Equal(TimeSpan.Zero, sink.QueuedDuration);
        await Task.Delay(300);

        var packets = recorder!.Rtp();
        double lastAfterClear = (packets[^1].Ticks - cleared) / TicksPerMs;
        output.WriteLine($"{packets.Length} packets sent; the last arrived {lastAfterClear:F1} ms after the clear.");
        Assert.InRange(packets.Length, 5, 30);
        Assert.True(lastAfterClear < 30, $"A packet arrived {lastAfterClear:F1} ms after the clear.");

        Assert.True(sink.TryWrite(Tone.Frame(format, 440, 100)));
        await recorder.WaitForRtpAsync(packets.Length + 1, Timeout);
        var after = recorder.Rtp();
        AssertContiguous(after);
        Assert.True(after[^1].Marker);
        Assert.True(after[^1].Timestamp - after[^2].Timestamp > 160 * 10, "The timestamp did not move past the pause.");
    }

    [Fact]
    public async Task SenderReports_DuringABurst_KeepTheRtpClockRate()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(new AudioSendScheduling(), path => recorder = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;

        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(sink.PreferredFormat!.Value, 440, i)));
        }

        await recorder!.WaitForRtpAsync(100, Timeout);
        var packets = recorder.Rtp();
        var reports = recorder.SenderReports()
            .Where(report => report.Ticks > packets[0].Ticks && report.Ticks < packets[^1].Ticks)
            .ToArray();
        Assert.True(reports.Length >= 3, $"{reports.Length} Sender Reports during the burst.");
        double seconds = (reports[^1].Ntp - reports[0].Ntp) / 4_294_967_296.0;
        double slope = (reports[^1].RtpTimestamp - reports[0].RtpTimestamp) / seconds;
        output.WriteLine($"{reports.Length} reports over {seconds:F3} s; RTP/NTP slope {slope:F1} Hz.");

        // The report maps NTP time to the RTP timestamp of the schedule, so between two reports it advances at the clock rate. Across
        // a stall of 60 ms or more the scheduler moves its schedule up instead of bursting (the RTP timeline then stays contiguous
        // and the report follows the wall clock), which shows as one slow pair; the other pairs, and so their median, keep the rate.
        double[] pairSlopes = Enumerable.Range(1, reports.Length - 1)
            .Select(i => (reports[i].RtpTimestamp - reports[i - 1].RtpTimestamp) / ((reports[i].Ntp - reports[i - 1].Ntp) / 4_294_967_296.0))
            .Order()
            .ToArray();
        output.WriteLine($"Median slope between consecutive reports {pairSlopes[pairSlopes.Length / 2]:F1} Hz.");
        Assert.InRange(pairSlopes[pairSlopes.Length / 2], 8000 * 0.995, 8000 * 1.005);
        Assert.True(pairSlopes.Count(pair => Math.Abs(pair - 8000) > 8000 * 0.02) <= 1, "More than one report interval left the rate.");
    }

    [Fact]
    public async Task RealTimeProducer_IsSentWithoutAddedDelay()
    {
        RecordingPath? recorder = null;
        await using PlainRtpPair pair = await StartPacedAsync(new AudioSendScheduling(), path => recorder = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;
        int warmup = await WarmUpAsync(sink, recorder!);
        const int Frames = 100;
        long[] written = new long[Frames];
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
        {
            for (int i = 0; i < Frames; i++)
            {
                await timer.WaitForNextTickAsync();
                AudioFrame frame = Tone.Frame(sink.PreferredFormat!.Value, 440, i);
                written[i] = Stopwatch.GetTimestamp();
                Assert.True(sink.TryWrite(frame));
            }
        }

        await recorder!.WaitForRtpAsync(warmup + Frames, Timeout);
        var packets = recorder.Rtp()[warmup..];
        double[] latency = Enumerable.Range(0, Frames).Select(i => (packets[i].Ticks - written[i]) / TicksPerMs).Order().ToArray();
        double p50 = latency[Frames / 2];
        double p99 = latency[(Frames * 99 / 100) - 1];
        output.WriteLine($"Write to arrival: p50 {p50:F2} ms, p99 {p99:F2} ms, max {latency[^1]:F2} ms.");
        Assert.True(p50 < 1, $"p50 {p50:F2} ms.");
        Assert.True(p99 < 11, $"p99 {p99:F2} ms.");
    }

    /// <summary>Sends a few frames and waits out the talkspurt, so measurements see a warm process.</summary>
    private static async Task<int> WarmUpAsync(IAudioSink sink, RecordingPath recorder)
    {
        const int Frames = 5;
        for (int i = 0; i < Frames; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(sink.PreferredFormat!.Value, 440, i)));
        }

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);
        await recorder.WaitForRtpAsync(Frames, Timeout);
        await Task.Delay(100);
        return Frames;
    }

    private static Task<PlainRtpPair> StartPacedAsync(AudioSendScheduling scheduling, Func<HPD.Media.Transport.IDatagramPath, HPD.Media.Transport.IDatagramPath> recordAnswerer) =>
        PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            offerer: options => PlainRtpPair.With(options, scheduling: scheduling, rtcpInterval: TimeSpan.FromMilliseconds(150)),
            answerer: options => PlainRtpPair.With(options, inboundSink: new CountingFrameSink()),
            wrapAnswererPath: recordAnswerer);

    private static void AssertContiguous((long Ticks, ushort Sequence, uint Timestamp, bool Marker)[] packets)
    {
        for (int i = 1; i < packets.Length; i++)
        {
            Assert.Equal((ushort)(packets[i - 1].Sequence + 1), packets[i].Sequence);
        }
    }
}
