#nullable enable

// REMOVABLE CI DIAGNOSTIC (Q10b). Delete this file once the macOS timing results are understood; nothing else refers to it. It asserts nothing about the library; it prints how this machine's timers,
// thread pool and the media scheduler actually behave. It does nothing unless HPD_TIMER_PROBE=1.
//
//   HPD_TIMER_PROBE=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.Dtls.BouncyCastle.Tests -c Release -f net10.0 \
//       --filter "FullyQualifiedName~TimerPlatformProbe" --logger "console;verbosity=detailed"

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>Runs a probe only when <c>HPD_TIMER_PROBE=1</c>.</summary>
public sealed class TimerProbeFactAttribute : FactAttribute
{
    public TimerProbeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("HPD_TIMER_PROBE") != "1")
        {
            Skip = "Timer probe: set HPD_TIMER_PROBE=1 to run.";
        }
    }
}

/// <summary>Measures timer, thread-pool and scheduler timing on the machine that runs it.</summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class TimerPlatformProbe(ITestOutputHelper output)
{
    private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;

    private readonly StringBuilder report = new();

    [TimerProbeFact]
    public async Task EnvironmentAndPrimitives()
    {
        Line($"OS {RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}; runtime {RuntimeInformation.FrameworkDescription}");
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        Line($"cores {Environment.ProcessorCount}; Stopwatch.Frequency {Stopwatch.Frequency}; IsHighResolution {Stopwatch.IsHighResolution}; min threads {minWorkers}/{minIo}; ServerGC {System.Runtime.GCSettings.IsServerGC}");

        // Each probe waits `target` and records how far past it the wait ended (negative: it ended early).
        Report("Thread.Sleep(1) overshoot", MeasureSync(200, 1, static ms => Thread.Sleep(ms)));
        Report("Thread.Sleep(10) overshoot", MeasureSync(100, 10, static ms => Thread.Sleep(ms)));
        Report("Thread.Sleep(20) overshoot", MeasureSync(100, 20, static ms => Thread.Sleep(ms)));
        Report("ManualResetEventSlim.Wait(1) overshoot", MeasureSync(200, 1, static ms => new ManualResetEventSlim().Wait(ms)));
        Report("ManualResetEventSlim.Wait(10) overshoot", MeasureSync(100, 10, static ms => new ManualResetEventSlim().Wait(ms)));
        Report("Task.Delay(1) overshoot", await MeasureAsync(200, 1, static ms => Task.Delay(ms)));
        Report("Task.Delay(10) overshoot", await MeasureAsync(100, 10, static ms => Task.Delay(ms)));
        Report("Task.Delay(20) overshoot", await MeasureAsync(100, 20, static ms => Task.Delay(ms)));
        Report("TimeProvider timer one-shot 20 ms (the carrier WakeSignal pattern) overshoot", await MeasureOneShotTimerAsync(100, TimeSpan.FromMilliseconds(20)));
        Report("TimeProvider timer one-shot 7.5 ms overshoot", await MeasureOneShotTimerAsync(100, TimeSpan.FromMilliseconds(7.5)));
        Report("PeriodicTimer(20 ms) tick interval minus 20", await MeasurePeriodicAsync(100, TimeSpan.FromMilliseconds(20)));
        Report("PeriodicTimer(10 ms) tick interval minus 10", await MeasurePeriodicAsync(200, TimeSpan.FromMilliseconds(10)));
        Report("thread-pool dispatch latency (Task.Run, idle pool)", await MeasureDispatchAsync(300));

        Flush();
    }

    /// <summary>
    /// The media pacer's pattern, with no library code: a 10 ms <see cref="PeriodicTimer"/> whose period is re-aimed after every
    /// tick at the next 20 ms slot of an absolute schedule. Lateness here is what the timer alone costs; the scheduler adds nothing.
    /// </summary>
    [TimerProbeFact]
    public async Task PacerPatternWithoutTheLibrary()
    {
        const int Slots = 150;
        long period = (long)(20 * TicksPerMs);
        long start = Stopwatch.GetTimestamp() + (long)(30 * TicksPerMs);
        double[] lateness = new double[Slots];
        double[] gaps = new double[Slots - 1];
        long[] sent = new long[Slots];
        int next = 0;
        TimeSpan current = TimeSpan.FromMilliseconds(10);
        using var timer = new PeriodicTimer(current);
        while (next < Slots && await timer.WaitForNextTickAsync())
        {
            long now = Stopwatch.GetTimestamp();
            while (next < Slots && now >= start + (next * period) - (long)TicksPerMs)
            {
                sent[next] = now;
                lateness[next] = (now - (start + (next * period))) / TicksPerMs;
                next++;
            }

            long due = start + (next * period);
            TimeSpan wanted = TimeSpan.FromTicks(Math.Clamp((long)((due - now) / TicksPerMs * TimeSpan.TicksPerMillisecond), TimeSpan.TicksPerMillisecond, 10 * TimeSpan.TicksPerMillisecond));
            if (wanted != current)
            {
                timer.Period = wanted;
                current = wanted;
            }
        }

        for (int i = 1; i < Slots; i++)
        {
            gaps[i - 1] = (sent[i] - sent[i - 1]) / TicksPerMs;
        }

        Report("pacer pattern: lateness against the slot (ms)", lateness);
        Report("pacer pattern: gap between sends (ms)", gaps);
        Line($"pacer pattern: {gaps.Count(gap => Math.Abs(gap - 20) <= 6) * 100.0 / gaps.Length:F1}% of gaps within 20 +-6 ms");
        Flush();
    }

    /// <summary>
    /// The real scheduler: 100 paced frames written at once, timed where the session hands each datagram to its UDP path (send side)
    /// and where the peer's path receives it (receive side), while a dedicated thread and the thread pool report their own stalls.
    /// </summary>
    [TimerProbeFact]
    public async Task SchedulerSendTimesAgainstReceiveTimes()
    {
        SendTimingPath? sender = null;
        RecordingPath? receiver = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            HPD.Calls.Rtp.RtpAudioCodec.Pcmu(),
            offerer: options => PlainRtpPair.With(options, scheduling: new AudioSendScheduling(), rtcpInterval: TimeSpan.FromMilliseconds(150)),
            answerer: options => PlainRtpPair.With(options, inboundSink: new CountingFrameSink()),
            wrapOffererPath: path => sender = new SendTimingPath(path),
            wrapAnswererPath: path => receiver = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;

        for (int i = 0; i < 5; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(format, 440, i)));
        }

        await sink.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await receiver!.WaitForRtpAsync(5, TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        using var stop = new CancellationTokenSource();
        double[] threadStalls = [];
        double[] poolStalls = [];
        var dedicated = new Thread(() => threadStalls = Stalls(stop.Token)) { IsBackground = true };
        dedicated.Start();
        Task<double[]> pool = Task.Run(async () => await PoolStallsAsync(stop.Token));

        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(Tone.Frame(format, 440, 5 + i)));
        }

        await receiver.WaitForRtpAsync(105, TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        dedicated.Join();
        poolStalls = await pool;

        long[] sends = sender!.RtpSendTicks().Skip(5).Take(100).ToArray();
        long[] arrivals = receiver.Rtp().Skip(5).Take(100).Select(packet => packet.Ticks).ToArray();
        Assert.Equal(100, sends.Length);
        Assert.Equal(100, arrivals.Length);
        Report("send side: lateness against slot 20 ms x i from the first send (ms)", Lateness(sends));
        Report("send side: gaps (ms)", Gaps(sends));
        Report("receive side: lateness against slot (ms)", Lateness(arrivals));
        Report("receive side: gaps (ms)", Gaps(arrivals));
        Report("send to arrival delay per packet (ms)", Enumerable.Range(0, 100).Select(i => (arrivals[i] - sends[i]) / TicksPerMs).ToArray());
        Report("dedicated thread Sleep(1) overshoot while the burst ran (ms)", threadStalls);
        Report("thread pool Task.Delay(1) overshoot while the burst ran (ms)", poolStalls);
        Line("send gaps in order: " + string.Join(' ', Gaps(sends).Select(gap => gap.ToString("F1", CultureInfo.InvariantCulture))));
        Flush();
    }

    /// <summary>One paced RFC 4733 digit, where the first slot gap came out at 100 ms: the send times of every packet.</summary>
    [TimerProbeFact]
    public async Task PacedDigitSendTimes()
    {
        SendTimingPath? sender = null;
        SendTimingPath? other = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            HPD.Calls.Rtp.RtpAudioCodec.Pcmu(),
            offerer: options => PlainRtpPair.With(options, scheduling: new AudioSendScheduling(), rtcpInterval: TimeSpan.FromMinutes(5)),
            answerer: options => PlainRtpPair.With(options, inboundSink: new CountingFrameSink()),
            wrapOffererPath: path => sender = new SendTimingPath(path),
            wrapAnswererPath: path => other = new SendTimingPath(path));
        _ = other;
        for (int run = 0; run < 3; run++)
        {
            int before = sender!.RtpSendTicks().Length;
            await pair.Offerer.SendDtmfAsync(new[] { DtmfDigit.Five }, TimeSpan.FromMilliseconds(100));
            await Task.Delay(100);
            long[] ticks = sender.RtpSendTicks().Skip(before).ToArray();
            Line($"digit {run}: {ticks.Length} packets; gaps (ms) " + string.Join(' ', Gaps(ticks).Select(gap => gap.ToString("F1", CultureInfo.InvariantCulture))));
        }

        Flush();
    }

    /// <summary>
    /// A real-time producer (a 20 ms timer writing one frame per tick) through the scheduler and over loopback into the default jitter
    /// buffer: how many packets the buffer calls late, how long the packets took from send to arrival, and the stalls of a dedicated thread
    /// and the thread pool meanwhile. The jitter-buffer tests that expect 0 late packets fail on macOS with 3 to 97.
    /// </summary>
    [TimerProbeFact]
    public async Task RealTimeProducerIntoTheJitterBuffer()
    {
        SendTimingPath? sender = null;
        RecordingPath? receiver = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            HPD.Calls.Rtp.RtpAudioCodec.Pcmu(),
            offerer: options => PlainRtpPair.With(options, scheduling: new AudioSendScheduling(), rtcpInterval: TimeSpan.FromMilliseconds(200)),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: new HPD.Media.Rtp.RtpJitterBufferOptions(), inboundSink: new CountingFrameSink()),
            wrapOffererPath: path => sender = new SendTimingPath(path),
            wrapAnswererPath: path => receiver = new RecordingPath(path));
        IAudioSink sink = pair.Offerer.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;

        using var stop = new CancellationTokenSource();
        double[] threadStalls = [];
        var dedicated = new Thread(() => threadStalls = Stalls(stop.Token)) { IsBackground = true };
        dedicated.Start();
        Task<double[]> pool = Task.Run(async () => await PoolStallsAsync(stop.Token));

        const int Frames = 500;
        double[] writeLateness = new double[Frames];
        long first = 0;
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
        {
            for (int i = 0; i < Frames; i++)
            {
                await timer.WaitForNextTickAsync();
                long now = Stopwatch.GetTimestamp();
                first = i == 0 ? now : first;
                writeLateness[i] = ((now - first) / TicksPerMs) - (20.0 * i);
                Assert.True(sink.TryWrite(Tone.Frame(format, 440, i)));
            }
        }

        await receiver!.WaitForRtpAsync(Frames, TimeSpan.FromSeconds(10));
        await Task.Delay(500);
        await stop.CancelAsync();
        dedicated.Join();
        double[] poolStalls = await pool;

        long[] sends = sender!.RtpSendTicks().Take(Frames).ToArray();
        long[] arrivals = receiver.Rtp().Take(Frames).Select(packet => packet.Ticks).ToArray();
        Report("producer timer: write lateness against 20 ms x i (ms)", writeLateness);
        Report("send side: lateness against the first send + 20 ms x i (ms)", Lateness(sends));
        Report("send to arrival delay (ms)", Enumerable.Range(0, Math.Min(sends.Length, arrivals.Length)).Select(i => (arrivals[i] - sends[i]) / TicksPerMs).ToArray());
        Report("dedicated thread Sleep(1) overshoot (ms)", threadStalls);
        Report("thread pool Task.Delay(1) overshoot (ms)", poolStalls);
        Line($"jitter buffer: {pair.Answerer.JitterBufferStatistics}; dropped RTP packets {pair.Answerer.DroppedRtpPackets}");
        Flush();
    }

    private static double[] Lateness(long[] ticks) =>
        [.. ticks.Select((tick, i) => (tick - ticks[0]) / TicksPerMs - (20.0 * i))];

    private static double[] Gaps(long[] ticks) =>
        [.. Enumerable.Range(1, ticks.Length - 1).Select(i => (ticks[i] - ticks[i - 1]) / TicksPerMs)];

    private static double[] Stalls(CancellationToken token)
    {
        var overshoot = new List<double>();
        while (!token.IsCancellationRequested)
        {
            long before = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            overshoot.Add(((Stopwatch.GetTimestamp() - before) / TicksPerMs) - 1);
        }

        return [.. overshoot];
    }

    private static async Task<double[]> PoolStallsAsync(CancellationToken token)
    {
        var overshoot = new List<double>();
        while (!token.IsCancellationRequested)
        {
            long before = Stopwatch.GetTimestamp();
            try
            {
                await Task.Delay(1, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            overshoot.Add(((Stopwatch.GetTimestamp() - before) / TicksPerMs) - 1);
        }

        return [.. overshoot];
    }

    private static double[] MeasureSync(int count, int target, Action<int> wait)
    {
        double[] result = new double[count];
        for (int i = 0; i < count; i++)
        {
            long before = Stopwatch.GetTimestamp();
            wait(target);
            result[i] = ((Stopwatch.GetTimestamp() - before) / TicksPerMs) - target;
        }

        return result;
    }

    private static async Task<double[]> MeasureAsync(int count, int target, Func<int, Task> wait)
    {
        double[] result = new double[count];
        for (int i = 0; i < count; i++)
        {
            long before = Stopwatch.GetTimestamp();
            await wait(target);
            result[i] = ((Stopwatch.GetTimestamp() - before) / TicksPerMs) - target;
        }

        return result;
    }

    private static async Task<double[]> MeasureOneShotTimerAsync(int count, TimeSpan target)
    {
        double[] result = new double[count];
        var done = new SemaphoreSlim(0);
        using ITimer timer = TimeProvider.System.CreateTimer(static state => ((SemaphoreSlim)state!).Release(), done, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        for (int i = 0; i < count; i++)
        {
            long before = Stopwatch.GetTimestamp();
            timer.Change(target, Timeout.InfiniteTimeSpan);
            await done.WaitAsync();
            result[i] = ((Stopwatch.GetTimestamp() - before) / TicksPerMs) - target.TotalMilliseconds;
        }

        return result;
    }

    private static async Task<double[]> MeasurePeriodicAsync(int count, TimeSpan period)
    {
        double[] result = new double[count];
        using var timer = new PeriodicTimer(period);
        long last = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            await timer.WaitForNextTickAsync();
            long now = Stopwatch.GetTimestamp();
            result[i] = ((now - last) / TicksPerMs) - period.TotalMilliseconds;
            last = now;
        }

        return result;
    }

    private static async Task<double[]> MeasureDispatchAsync(int count)
    {
        double[] result = new double[count];
        for (int i = 0; i < count; i++)
        {
            long before = Stopwatch.GetTimestamp();
            long ran = await Task.Run(static () => Stopwatch.GetTimestamp());
            result[i] = (ran - before) / TicksPerMs;
            await Task.Delay(2);
        }

        return result;
    }

    private void Report(string name, double[] values)
    {
        double[] sorted = [.. values.Order()];
        string Percentile(double fraction) => sorted[Math.Min(sorted.Length - 1, (int)(fraction * sorted.Length))].ToString("F2", CultureInfo.InvariantCulture);
        Line($"{name}: n={sorted.Length} min {Percentile(0)} p5 {Percentile(0.05)} p50 {Percentile(0.5)} p95 {Percentile(0.95)} p99 {Percentile(0.99)} max {sorted[^1].ToString("F2", CultureInfo.InvariantCulture)} mean {sorted.Average().ToString("F2", CultureInfo.InvariantCulture)}");
    }

    private void Line(string text)
    {
        report.AppendLine(text);
        output.WriteLine(text);
    }

    private void Flush()
    {
        string? path = Environment.GetEnvironmentVariable("HPD_TIMER_PROBE_OUT");
        if (!string.IsNullOrEmpty(path))
        {
            File.AppendAllText(path, report.ToString());
        }
    }
}

/// <summary>Stamps every datagram the session hands to its path, which is when the scheduler decided to send it.</summary>
internal sealed class SendTimingPath(IDatagramPath inner) : IDatagramPath
{
    private readonly object gate = new();
    private readonly List<long> rtp = [];

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public long[] RtpSendTicks()
    {
        lock (gate)
        {
            return [.. rtp];
        }
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        inner.ReadStateChangeAsync(cancellationToken);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        inner.ReceiveAsync(destination, cancellationToken);

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        long now = Stopwatch.GetTimestamp();
        if (payload.Length >= 12 && (payload.Span[1] & 0x7F) is not (>= 64 and <= 95))
        {
            lock (gate)
            {
                rtp.Add(now);
            }
        }

        return inner.SendAsync(payload, cancellationToken);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
