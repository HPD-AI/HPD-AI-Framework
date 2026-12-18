using System.Buffers;
using System.Runtime.CompilerServices;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Turns;
using HPD.Audio.Primitives;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>A clock the test moves: timers fire on <see cref="Advance"/>.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private long _ticks = TimeSpan.FromHours(1).Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
            return _ticks;
    }

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    /// <summary>Timers waiting to fire.</summary>
    public int PendingTimers
    {
        get
        {
            lock (_gate)
                return _timers.Count(static t => t.Due is not null);
        }
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _ticks += by.Ticks;
            due = [.. _timers.Where(t => t.Due is { } at && at <= _ticks)];
            foreach (var timer in due)
                timer.Due = null;
        }
        foreach (var timer in due)
            timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool fireNow;
            lock (owner._gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + Math.Max(0, dueTime.Ticks);
                fireNow = Due <= owner._ticks;
                if (fireNow)
                    Due = null;
            }
            if (fireNow)
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._gate)
                owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Counts rents and returns, to prove every pooled buffer goes back.</summary>
internal sealed class CountingPool : ArrayPool<byte>
{
    private int _rented;
    private int _returned;

    public int Rented => Volatile.Read(ref _rented);

    public int Returned => Volatile.Read(ref _returned);

    public override byte[] Rent(int minimumLength)
    {
        Interlocked.Increment(ref _rented);
        return new byte[minimumLength];
    }

    public override void Return(byte[] array, bool clearArray = false) => Interlocked.Increment(ref _returned);
}

/// <summary>Evidence and transcripts for reducer scenarios, at positions in seconds.</summary>
internal static class Evidence
{
    public static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    public static TurnEvidence Started(double at) => new TurnEvidence.SpeechStarted(S(at));

    public static TurnEvidence Stopped(double at) => new TurnEvidence.SpeechStopped(S(at));

    public static TurnEvidence Silent(double at, double since) => new TurnEvidence.Silence(S(at), S(at - since));

    public static TurnEvidence Score(double at, double probability) => new TurnEvidence.EndOfTurnScore(S(at), probability);

    public static TurnEvidence Interim(string text, string id = "m1", double at = 0) =>
        new TurnEvidence.Transcript(S(at), new CallerTranscript(id, text, IsFinal: false, S(at)));

    public static TurnEvidence Final(string text, string id = "m1", double at = 0, string? commit = null) =>
        new TurnEvidence.Transcript(S(at), new CallerTranscript(id, text, IsFinal: true, S(at), commit));

    public static TurnEvidence Requested(double at, string commit) => new TurnEvidence.CommitRequested(S(at), commit);
}

/// <summary>
/// A pipeline the test scripts: evidence and transcripts come from channels the test writes, the reducer is the real one
/// on the test's clock, wrapped to count what it was given.
/// </summary>
internal sealed class ScriptedTurnPipeline(TimeProvider time, VoiceTurnSettings turn, bool manualCommit = false) : IVoicePipeline
{
    private readonly List<(TimeSpan Position, string Id)> _commits = [];

    /// <summary>The commits the session asked the STT leg for (manual commit only): c1, c2, ….</summary>
    public IReadOnlyList<(TimeSpan Position, string Id)> CommitsRequested
    {
        get { lock (_commits) return [.. _commits]; }
    }

    public Pipe.Channel<TurnEvidence> Evidence { get; } = Pipe.Channel.CreateUnbounded<TurnEvidence>();

    public Pipe.Channel<CallerTranscript> Transcripts { get; } = Pipe.Channel.CreateUnbounded<CallerTranscript>();

    public CountingReducer Reducer { get; } = new(new EndOfTurnReducer(turn, time));

    public FakeOutboundSpeech Outbound { get; } = new();

    public ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IInboundAudioPump?>(new IdlePump());

    public ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ITurnEvidenceSource?>(new ScriptedEvidence(Evidence.Reader));

    public ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IEndOfTurnReducer?>(Reducer);

    public ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISpeechToTextLeg?>(new ScriptedStt(Transcripts.Reader, manualCommit ? _commits : null));

    public ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IOutboundSpeech?>(Outbound);

    public ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IRealtimeCallLeg?>(null);

    private sealed class IdlePump : IInboundAudioPump
    {
        public Pipe.ChannelReader<InboundAudioFrame> Subscribe(string consumer, int capacity) =>
            Pipe.Channel.CreateBounded<InboundAudioFrame>(capacity).Reader;

        public async Task RunAsync(CancellationToken cancellationToken) =>
            await Task.Delay(Timeout.Infinite, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedEvidence(Pipe.ChannelReader<TurnEvidence> evidence) : ITurnEvidenceSource
    {
        public IAsyncEnumerable<TurnEvidence> ReadAsync(Pipe.ChannelReader<InboundAudioFrame> audio, CancellationToken cancellationToken) =>
            evidence.ReadAllAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedStt(Pipe.ChannelReader<CallerTranscript> transcripts, List<(TimeSpan, string)>? commits) : ISpeechToTextLeg
    {
        public ValueTask<string?> EndOfSpeechAsync(TimeSpan position, CancellationToken cancellationToken)
        {
            if (commits is null)
                return ValueTask.FromResult<string?>(null);
            lock (commits)
            {
                var id = "c" + (commits.Count + 1);
                commits.Add((position, id));
                return ValueTask.FromResult<string?>(id);
            }
        }

        public async IAsyncEnumerable<CallerTranscript> TranscribeAsync(
            Pipe.ChannelReader<InboundAudioFrame> audio,
            IVoiceEventSink events,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var transcript in transcripts.ReadAllAsync(cancellationToken))
                yield return transcript;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Passes everything to the real reducer and counts what it was given and answered.</summary>
internal sealed class CountingReducer(IEndOfTurnReducer inner) : IEndOfTurnReducer
{
    private int _reduced;
    private int _ticks;
    private int _commits;

    public int Reduced => Volatile.Read(ref _reduced);

    public int Ticks => Volatile.Read(ref _ticks);

    public int Commits => Volatile.Read(ref _commits);

    public TimeSpan? DueIn => inner.DueIn;

    public EndOfTurnDecision Reduce(TurnEvidence evidence) => Count(inner.Reduce(evidence), ref _reduced);

    public EndOfTurnDecision Tick() => Count(inner.Tick(), ref _ticks);

    public void Reset() => inner.Reset();

    private EndOfTurnDecision Count(EndOfTurnDecision decision, ref int counter)
    {
        if (decision == EndOfTurnDecision.Commit)
            Interlocked.Increment(ref _commits);
        Interlocked.Increment(ref counter);
        return decision;
    }
}

/// <summary>PCM16 test audio.</summary>
internal static class TestAudio
{
    public static AudioFormat Format(int rate, int channels) =>
        new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = rate, ChannelCount = channels };

    /// <summary>A sine of <paramref name="amplitude"/> (0 to 1) on every channel, from sample <paramref name="offset"/>.</summary>
    public static byte[] Sine(int rate, int channels, int samples, double frequency, double amplitude, long offset = 0)
    {
        var bytes = new byte[samples * channels * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)Math.Round(amplitude * short.MaxValue * Math.Sin(2 * Math.PI * frequency * (offset + i) / rate));
            for (var c = 0; c < channels; c++)
                BitConverter.TryWriteBytes(bytes.AsSpan((i * channels + c) * 2), value);
        }
        return bytes;
    }

    public static double Rms(ReadOnlySpan<byte> pcm16)
    {
        double sum = 0;
        var count = pcm16.Length / 2;
        for (var i = 0; i < count; i++)
        {
            double sample = BitConverter.ToInt16(pcm16.Slice(i * 2, 2)) / 32768.0;
            sum += sample * sample;
        }
        return count == 0 ? 0 : Math.Sqrt(sum / count);
    }
}
