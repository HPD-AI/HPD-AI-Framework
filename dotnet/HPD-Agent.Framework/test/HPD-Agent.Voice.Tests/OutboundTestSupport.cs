using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Outbound;
using HPD.Agent.Voice.Providers;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>Channel outputs as the call's speaker sees them.</summary>
internal static class Outputs
{
    private static readonly ThreadKey Thread = new("session", "conversation");

    private static readonly AgentEventDelivery Source =
        new(new TextDeltaEvent(string.Empty, "m"), new AgentEventRoute(Thread, [Thread], null));

    public static ChannelOutput Started(string id) => new ChannelOutput.TextStarted(Source, id, "agent") { IsLive = true };

    public static ChannelOutput Delta(string id, string text) => new ChannelOutput.TextDelta(Source, id, text) { IsLive = true };

    public static ChannelOutput Completed(string id, string text) => new ChannelOutput.TextCompleted(Source, id, text) { IsLive = true };

    public static ChannelOutput Replaced(string id, string text) => new ChannelOutput.TextReplaced(Source, id, text) { IsLive = true };

    public static ChannelOutput Request(string id) => new ChannelOutput.Request(Source, id, null) { IsLive = true };

    public static ChannelOutput TurnFinished() => new ChannelOutput.TurnFinished(Source, ThreadExecutionOutcome.Succeeded) { IsLive = true };

    // A conversation turn's outputs, tagged with its execution as the channel's are.
    private static AgentEventDelivery Of(string execution) =>
        new(new TextDeltaEvent(string.Empty, "m"), new AgentEventRoute(Thread, [Thread], execution));

    public static ChannelOutput Started(string id, string execution) =>
        new ChannelOutput.TextStarted(Of(execution), id, "agent") { IsLive = true };

    public static ChannelOutput Delta(string id, string text, string execution) =>
        new ChannelOutput.TextDelta(Of(execution), id, text) { IsLive = true };

    public static ChannelOutput Completed(string id, string text, string execution) =>
        new ChannelOutput.TextCompleted(Of(execution), id, text) { IsLive = true };

    public static ChannelOutput TurnCancelled(string execution) => new ChannelOutput.TurnFinished(
        new AgentEventDelivery(
            new ThreadExecutionFinishedEvent(execution, "agent", ThreadExecutionOutcome.Cancelled, DateTimeOffset.UtcNow),
            new AgentEventRoute(Thread, [Thread], execution)),
        ThreadExecutionOutcome.Cancelled) { IsLive = true };

    public static async Task SayInTurnAsync(IOutboundSpeech speech, string id, string execution, string text)
    {
        await speech.OnOutputAsync(Started(id, execution), default);
        await speech.OnOutputAsync(Delta(id, text, execution), default);
        await speech.OnOutputAsync(Completed(id, text, execution), default);
    }

    public static ChannelOutput Other(string id, string text) => new ChannelOutput.Other(new AgentEventDelivery(
        new TextDeltaEvent(text, id),
        new AgentEventRoute(new ThreadKey("session", "child"), [Thread, new ThreadKey("session", "child")], null))) { IsLive = true };

    public static async Task SayAsync(IOutboundSpeech speech, string id, params string[] deltas)
    {
        await speech.OnOutputAsync(Started(id), default);
        foreach (var delta in deltas)
            await speech.OnOutputAsync(Delta(id, delta), default);
        await speech.OnOutputAsync(Completed(id, string.Concat(deltas)), default);
    }
}

internal sealed class RecordingEvents : IVoiceEventSink
{
    public ConcurrentQueue<AgentEvent> Events { get; } = new();

    public List<AgentEvent> Of(string messageId) => [.. Events.Where(e => MessageIdOf(e) == messageId)];

    public List<string> Names(string messageId) => [.. Of(messageId).Select(e => e.GetType().Name.Replace("SpeechOutput", "").Replace("Event", ""))];

    public ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default)
    {
        Events.Enqueue(evt);
        return ValueTask.CompletedTask;
    }

    private static string? MessageIdOf(AgentEvent evt) => evt switch
    {
        SpeechOutputStartedEvent e => e.MessageId,
        SpeechOutputProgressEvent e => e.MessageId,
        SpeechOutputCompletedEvent e => e.MessageId,
        SpeechOutputInterruptedEvent e => e.MessageId,
        SpeechOutputFailedEvent e => e.MessageId,
        SpeechOutputPausedEvent e => e.MessageId,
        SpeechOutputResumedEvent e => e.MessageId,
        _ => null
    };
}

/// <summary>
/// Synthesizes each piece as 10 ms of 16 kHz audio a character, in 20 ms frames, optionally with evenly paced word
/// timings; can hold before a piece, and fail on a text.
/// </summary>
internal sealed class ScriptedSynthesizer : ISpeechSynthesizer
{
    public const int Rate = 16000;

    public ConcurrentQueue<(string MessageId, string Text)> Pieces { get; } = new();

    public bool WithWords { get; init; }

    public string? FailOn { get; init; }

    /// <summary>When set, a piece waits for it before its audio.</summary>
    public TaskCompletionSource? Hold { get; set; }

    public int SampleRate => Rate;

    public static TimeSpan DurationOf(string text) => TimeSpan.FromMilliseconds(10 * text.Length);

    public async IAsyncEnumerable<SpeechAudio> SynthesizeAsync(
        string messageId,
        IAsyncEnumerable<SpeechChunk> chunks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chunk in chunks.WithCancellation(cancellationToken))
        {
            Pieces.Enqueue((messageId, chunk.Text));
            if (Hold is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            if (chunk.Text == FailOn)
                throw new InvalidOperationException("provider down");

            IReadOnlyList<SpeechWordTiming>? words = null;
            if (WithWords)
            {
                var list = new List<SpeechWordTiming>();
                var i = 0;
                while (i < chunk.Text.Length)
                {
                    var start = i;
                    while (i < chunk.Text.Length && chunk.Text[i] != ' ')
                        i++;
                    list.Add(new SpeechWordTiming(start, i - start, TimeSpan.FromMilliseconds(10 * start), TimeSpan.FromMilliseconds(10 * i)));
                    i++;
                }
                words = list;
            }

            var samples = Rate / 100 * chunk.Text.Length;
            var first = true;
            while (samples > 0)
            {
                var count = Math.Min(samples, Rate / 50);
                samples -= count;
                yield return new SpeechAudio(Frame(count), chunk.Index, chunk.Index) { Words = first ? words : null };
                first = false;
            }
        }
    }

    public static AudioFrame Frame(int samples) => new()
    {
        Data = new byte[samples * 2],
        Format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = Rate, ChannelCount = 1 },
        SamplesPerChannel = samples
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Plays by reading every frame. With <see cref="HoldUntilCleared"/> it then waits for a clear and reports
/// <see cref="PlayedOnClear"/> played; otherwise it reports all of it played. <see cref="Position"/> is the call's
/// playback timeline, for the clock.
/// </summary>
internal sealed class FakePlayer : ISpeechPlayer
{
    private readonly object _gate = new();
    private TaskCompletionSource _cleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _playing;

    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HoldUntilCleared { get; set; }

    /// <summary>The call ends: a held playback ends with <see cref="AudioPlaybackOutcome.CallEnded"/>, <see cref="PlayedOnClear"/> played.</summary>
    public void EndCall() => _ended.TrySetResult();

    public TimeSpan PlayedOnClear { get; set; }

    public TimeSpan Position { get; set; }

    public int Clears;

    public int MaxConcurrent;

    public ConcurrentQueue<TimeSpan> Played { get; } = new();

    public bool Playing => Volatile.Read(ref _playing) > 0;

    public TimeSpan Received { get; private set; }

    public async Task<AudioPlaybackResult> PlayAsync(IAsyncEnumerable<AudioFrame> audio, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _playing);
        lock (_gate)
            MaxConcurrent = Math.Max(MaxConcurrent, now);
        try
        {
            Task cleared;
            lock (_gate)
                cleared = _cleared.Task;
            var duration = TimeSpan.Zero;
            await foreach (var frame in audio.WithCancellation(cancellationToken))
            {
                duration += frame.Duration;
                Received = duration;
            }

            if (HoldUntilCleared && duration > TimeSpan.Zero)
            {
                if (await Task.WhenAny(cleared, _ended.Task).WaitAsync(cancellationToken) == _ended.Task)
                {
                    Position += PlayedOnClear;
                    Played.Enqueue(PlayedOnClear);
                    return new AudioPlaybackResult(PlayedOnClear, AudioPlaybackOutcome.CallEnded);
                }
                Position += PlayedOnClear;
                Played.Enqueue(PlayedOnClear);
                return new AudioPlaybackResult(PlayedOnClear, AudioPlaybackOutcome.Cleared);
            }
            Position += duration;
            Played.Enqueue(duration);
            return new AudioPlaybackResult(duration, AudioPlaybackOutcome.Completed);
        }
        finally
        {
            Interlocked.Decrement(ref _playing);
        }
    }

    /// <summary>What a pause reports played of the running playback.</summary>
    public TimeSpan PlayedOnPause { get; set; }

    public int Pauses;

    public int Resumes;

    public bool Paused { get; private set; }

    public ValueTask<SpeechPlayerPause> PauseAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Pauses);
        Paused = true;
        return ValueTask.FromResult(new SpeechPlayerPause(PlayedOnPause, Playing));
    }

    public bool Resume()
    {
        if (!Paused)
            return false;
        Interlocked.Increment(ref Resumes);
        Paused = false;
        return true;
    }

    public ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Clears);
        Paused = false;
        lock (_gate)
        {
            _cleared.TrySetResult();
            _cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return ValueTask.FromResult(new AudioPlaybackClear(Position, TimeSpan.Zero));
    }
}

/// <summary>A text-to-speech client returning PCM16 at <see cref="SampleRate"/>, 10 ms a character.</summary>
internal sealed class FakeTextToSpeechClient : ITextToSpeechClient
{
    public string Provider { get; init; } = "fake";

    public TextToSpeechCapabilityProfile? Profile { get; init; }

    public IPushTextToSpeechStreamFactory? Push { get; init; }

    public int SampleRate { get; init; } = 24000;

    public string MediaType { get; init; } = "audio/pcm;rate=24000";

    public bool FailStreaming { get; init; }

    /// <summary>When set, synthesis (whole or streamed) throws it, as a provider refusing the request would.</summary>
    public Exception? StreamingFailure { get; init; }

    /// <summary>The provider error handler the client offers through <c>GetService</c>.</summary>
    public IProviderErrorHandler? ErrorHandler { get; init; }

    public ConcurrentQueue<string> Whole { get; } = new();

    public ConcurrentQueue<string> Streamed { get; } = new();

    public ConcurrentQueue<TextToSpeechOptions?> Options { get; } = new();

    /// <summary>A streamed piece whose text is a key here waits for it before its audio.</summary>
    public ConcurrentDictionary<string, TaskCompletionSource> Holds { get; } = new();

    /// <summary>Held pieces whose synthesis was cancelled.</summary>
    public int Cancelled;

    /// <summary>Offers <see cref="ISpeechConnectionWarmup"/>, counting warm-ups in <see cref="Warmups"/>.</summary>
    public bool Warmable { get; init; }

    public int Warmups;

    public static byte[] Pcm(int rate, TimeSpan duration, short value = 1000)
    {
        var samples = (int)(rate * duration.TotalSeconds);
        var bytes = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            bytes[i * 2] = (byte)value;
            bytes[i * 2 + 1] = (byte)(value >> 8);
        }
        return bytes;
    }

    public byte[] AudioFor(string text) => Pcm(SampleRate, TimeSpan.FromMilliseconds(10 * text.Length));

    public Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (StreamingFailure is { } failure)
            return Task.FromException<TextToSpeechResponse>(failure);
        Whole.Enqueue(text);
        Options.Enqueue(options);
        return Task.FromResult(new TextToSpeechResponse([new DataContent(AudioFor(text), MediaType)]));
    }

    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
        string text,
        TextToSpeechOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Streamed.Enqueue(text);
        Options.Enqueue(options);
        await Task.Yield();
        if (Holds.TryGetValue(text, out var hold))
        {
            try
            {
                await hold.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref Cancelled);
                throw;
            }
        }
        if (StreamingFailure is { } failure)
            throw failure;
        if (FailStreaming)
            throw new InvalidOperationException("streaming down");
        var audio = AudioFor(text);
        // Split at an odd byte, as a network read may.
        var half = audio.Length / 2 + 1;
        yield return new TextToSpeechResponseUpdate([new DataContent(audio[..half], MediaType)]);
        yield return new TextToSpeechResponseUpdate([new DataContent(audio[half..], MediaType)]);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(TextToSpeechCapabilityProfile))
            return Profile;
        if (serviceType == typeof(IPushTextToSpeechStreamFactory))
            return Push;
        if (serviceType == typeof(TextToSpeechClientMetadata))
            return new TextToSpeechClientMetadata(Provider, null, "fake-model");
        if (serviceType == typeof(IProviderErrorHandler))
            return ErrorHandler;
        if (serviceType == typeof(ISpeechConnectionWarmup) && Warmable)
            return new Warmup(this);
        return null;
    }

    public void Dispose() { }

    private sealed class Warmup(FakeTextToSpeechClient owner) : ISpeechConnectionWarmup
    {
        public ValueTask WarmUpAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner.Warmups);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A push-text factory whose streams give 10 ms of 16 kHz audio a pushed character once input completes.</summary>
internal sealed class FakePushFactory : IPushTextToSpeechStreamFactory
{
    public bool FailOpen { get; init; }

    public bool EndWithoutAudio { get; init; }

    public bool FailAfterAudio { get; init; }

    public ConcurrentQueue<PushTextToSpeechStreamRequest> Requests { get; } = new();

    public ConcurrentQueue<PushTextToSpeechInput> Inputs { get; } = new();

    public int Cancels;

    public ValueTask<IPushTextToSpeechStream> OpenStreamAsync(PushTextToSpeechStreamRequest request, CancellationToken cancellationToken = default)
    {
        if (FailOpen)
            throw new InvalidOperationException("socket refused");
        Requests.Enqueue(request);
        return ValueTask.FromResult<IPushTextToSpeechStream>(new Stream(this));
    }

    private sealed class Stream(FakePushFactory owner) : IPushTextToSpeechStream
    {
        private readonly Pipe.Channel<PushTextToSpeechAudioUpdate> _audio = Pipe.Channel.CreateUnbounded<PushTextToSpeechAudioUpdate>();
        private int _characters;

        public ValueTask PushTextAsync(PushTextToSpeechInput input, CancellationToken cancellationToken = default)
        {
            owner.Inputs.Enqueue(input);
            _characters += input.Text.Length;
            // Audio for each piece as it is pushed, so audio starts before the input completes.
            if (!owner.EndWithoutAudio && input.Text.Length > 0)
                _audio.Writer.TryWrite(new PushTextToSpeechAudioUpdate
                {
                    AudioData = FakeTextToSpeechClient.Pcm(16000, TimeSpan.FromMilliseconds(10 * input.Text.Length)),
                    MediaType = "audio/pcm;rate=16000"
                });
            if (owner.FailAfterAudio && input.Text.Length > 0)
                _audio.Writer.TryComplete(new InvalidOperationException("socket closed"));
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            _audio.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public IAsyncEnumerable<PushTextToSpeechAudioUpdate> ReadAudioAsync(CancellationToken cancellationToken = default) =>
            _audio.Reader.ReadAllAsync(cancellationToken);

        public ValueTask CancelAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner.Cancels);
            _audio.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal static class AsyncChunks
{
    public static async IAsyncEnumerable<SpeechChunk> Of(IEnumerable<SpeechChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            yield return chunk;
        }
    }

    public static IReadOnlyList<SpeechChunk> Cut(string text, VoiceOutputSettings? config = null)
    {
        var chunker = new SpeechChunker(config ?? new VoiceOutputSettings());
        return [.. chunker.Append(text), .. chunker.Complete()];
    }
}
