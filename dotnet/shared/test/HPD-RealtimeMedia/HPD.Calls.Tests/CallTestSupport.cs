#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using HPD.Calls;
using Xunit;
using HPD.Audio.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.Tests;

/// <summary>Reading, for tests of video: a video that nobody has read takes no frame.</summary>
internal static class Reading
{
    /// <summary>Makes one read of the video that ends without a frame: from then on it counts as read.</summary>
    public static async Task ReadOnceAsync(this CallVideo video)
    {
        using var cancel = new CancellationTokenSource();
        ValueTask<HPD.Video.Primitives.OwnedVideoFrame?> read = video.Inbound.ReadAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
    }
}

/// <summary>A call the test drives: it connects, fails, and hangs up on command, with a configurable identity and clock.</summary>
internal sealed class TestCall : Call
{
    private readonly CallAudioRoute voice;
    public static readonly AudioFormat Pcm8k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

    private readonly TimeProvider? clock;

    public TestCall(
        string id,
        CallIdentity? identity = null,
        AudioFormat? format = null,
        bool canReceive = true,
        bool canSend = true,
        IAudioFrameViewSink? inboundSink = null,
        TimeProvider? clock = null,
        CallDirection direction = CallDirection.Inbound,
        bool createEndpoints = true)
        : base(id, direction, identity ?? new CallIdentity("test"), new TestCallOptions { Audio = new CallAudioOptions { InboundAudioSink = inboundSink } })
    {
        voice = SupportAudio(Audio);
        voice.SetStatisticsSource(() => new() { DroppedPackets = Dropped });
        this.clock = clock;
        if (createEndpoints)
        {
            voice.CreateEndpoints(format ?? Pcm8k, canReceive, canSend);
        }
    }

    public bool ClosedMedia { get; private set; }

    /// <summary>Gets or sets how the far side ended the call before the call kind acted on it.</summary>
    public CallEnd? FarEnd { get; set; }

    protected override CallEnd? RemoteEnd => FarEnd;

    public long Dropped { get; set; }

    public override CallStatistics Statistics => default;

    protected override TimeProvider TimeProvider => clock ?? base.TimeProvider;

    public void Connect() => SetConnected();

    public void Degrade() => Transition(CallState.Disconnected);

    public void FailWith(CallFailure reason) => Fail(reason, "failed by test");

    public void CreateEndpoints(AudioFormat format, bool canReceive = true, bool canSend = true) => voice.CreateEndpoints(format, canReceive, canSend);

    public void SetDirections(bool canReceive, bool canSend) => voice.SetDirections(canReceive, canSend);

    public CallVideoRoute SupportCamera(int capacity = 3) => SupportVideo(Video, capacity);

    public CallVideoRoute SupportScreen() => SupportVideo(Screen);

    public CallVideoRoute Support(CallVideo video, int capacity = 3) => SupportVideo(video, capacity);

    /// <summary>Attaches the outbound target and opens the outbound path, as a call kind does on connect.</summary>
    public void AttachOutboundTarget(IAudioSink sink)
    {
        voice.AttachOutbound(sink);
        voice.OpenOutbound();
    }

    public bool WriteInbound(in AudioFrameView frame) => voice.InboundSink is { } sink && sink.TryWrite(frame);

    /// <summary>Pauses the playbacks as the call kind itself does (a SIP hold).</summary>
    public ValueTask<AudioPlaybackPause> PauseForCallKindAsync() => voice.PauseForCallKindAsync();

    /// <summary>Ends the call kind's own pause.</summary>
    public bool ResumeForCallKind() => voice.ResumeForCallKind();

    protected override ValueTask OnClosingAsync()
    {
        ClosedMedia = true;
        return ValueTask.CompletedTask;
    }

    private sealed record TestCallOptions : CallOptions;
}

/// <summary>
/// A thread-safe clock that moves only when told to; timers fire in due order as it moves. Timestamps are in
/// <see cref="TimeSpan"/> ticks.
/// </summary>
internal sealed class TestTimeProvider : TimeProvider
{
    private readonly object gate = new();
    private readonly List<TestTimer> timers = [];
    private long elapsedTicks;

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return DateTimeOffset.UnixEpoch.AddTicks(elapsedTicks);
        }
    }

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return elapsedTicks;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());

    public int ArmedTimers
    {
        get
        {
            lock (gate)
            {
                return timers.Count(timer => timer.Due is not null);
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new TestTimer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
        {
            target = elapsedTicks + by.Ticks;
        }

        while (true)
        {
            TestTimer? next = null;
            lock (gate)
            {
                foreach (TestTimer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    elapsedTicks = target;
                    return;
                }

                elapsedTicks = Math.Max(elapsedTicks, next.Due!.Value);
                next.Reschedule();
            }

            next.Fire();
        }
    }

    private sealed class TestTimer(TestTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Due = null;
                    this.period = 0;
                    return true;
                }

                Due = owner.elapsedTicks + dueTime.Ticks;
                this.period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                return true;
            }
        }

        // Called with the owner's lock held.
        public void Reschedule() => Due = period > 0 ? Due + period : null;

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate)
            {
                Due = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>An outbound target that copies each frame, stamps it with a clock, and can report a queue that drains only when told.</summary>
internal sealed class RecordingClearableSink(AudioFormat format, TimeProvider? clock = null) : IClearableAudioSink
{
    private readonly object gate = new();
    private readonly List<(byte[] Data, TimeSpan At)> frames = [];
    private readonly SemaphoreSlim written = new(0);
    private TimeSpan queued;

    public bool HoldQueue { get; set; }

    public int Clears { get; private set; }

    public int Flushes { get; private set; }

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => AudioSinkState.Open;

    public TimeSpan QueuedDuration
    {
        get
        {
            lock (gate)
            {
                return queued;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (gate)
            {
                return frames.Count;
            }
        }
    }

    public List<(byte[] Data, TimeSpan At)> Frames
    {
        get
        {
            lock (gate)
            {
                return [.. frames];
            }
        }
    }

    public short[] Samples()
    {
        List<(byte[] Data, TimeSpan At)> copy = Frames;
        var samples = new List<short>();
        foreach ((byte[] data, _) in copy)
        {
            for (int i = 0; i + 1 < data.Length; i += 2)
            {
                samples.Add(BitConverter.ToInt16(data, i));
            }
        }

        return [.. samples];
    }

    public bool TryWrite(in AudioFrame frame)
    {
        Record(frame);
        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Record(frame);
        return ValueTask.CompletedTask;
    }

    public async Task WaitForFramesAsync(int count, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        while (Count < count)
        {
            await written.WaitAsync(cancel.Token);
        }
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            queued = TimeSpan.Zero;
            Clears++;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        Flushes++;
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Record(in AudioFrame frame)
    {
        lock (gate)
        {
            frames.Add((frame.Data.ToArray(), clock is null ? TimeSpan.Zero : TimeSpan.FromTicks(clock.GetTimestamp())));
            if (HoldQueue)
            {
                queued += frame.Duration;
            }
        }

        written.Release();
    }
}

/// <summary>Collects every log entry with its event id and the scopes active when it was written.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<Entry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;

    public void Dispose()
    {
    }

    public sealed record Entry(string Category, LogLevel Level, EventId EventId, string Message, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> Scope);

    private sealed class CapturingLogger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner.scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new List<KeyValuePair<string, object?>>();
            owner.scopes.ForEachScope(
                static (value, list) =>
                {
                    if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        list.AddRange(pairs);
                    }
                },
                scope);
            owner.Entries.Enqueue(new Entry(category, logLevel, eventId, formatter(state, exception), exception, scope));
        }
    }
}

/// <summary>A meter factory whose meters belong to one test, so parallel tests do not see each other's measurements.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly ConcurrentDictionary<string, Meter> meters = new(StringComparer.Ordinal);

    public Meter Create(MeterOptions options)
    {
        options.Scope = this;
        return meters.GetOrAdd(options.Name, _ => new Meter(options));
    }

    public void Dispose()
    {
        foreach (Meter meter in meters.Values)
        {
            meter.Dispose();
        }
    }
}

/// <summary>Records the measurements of one test's meter factory.</summary>
internal sealed class MetricCollector : IDisposable
{
    private readonly MeterListener listener = new();

    public MetricCollector(IMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        listener.Start();
    }

    public ConcurrentQueue<Measurement> Measurements { get; } = new();

    public IReadOnlyList<Measurement> For(string name) => Measurements.Where(m => m.Name == name).ToList();

    public void Dispose() => listener.Dispose();

    private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            dictionary[tag.Key] = tag.Value;
        }

        Measurements.Enqueue(new Measurement(name, value, dictionary));
    }

    public sealed record Measurement(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);
}

internal static class Wait
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? Timeout);
        while (!condition())
        {
            await Task.Delay(5, cancel.Token);
        }
    }
}
