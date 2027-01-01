using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Voice.Pipeline;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Buffers;
using HPD.Video.Primitives;
using Microsoft.Extensions.AI;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>A connected call the test hangs up.</summary>
internal sealed class FakeCall : Call
{
    private readonly CallAudioRoute voice;
    private int picturesSent;
    private static readonly AudioFormat Pcm16k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };

    public FakeCall(string from, string? id = null, CallDirection direction = CallDirection.Inbound, bool canReceive = true, bool canSend = true, bool camera = false)
        : base(
            id ?? "call-" + Guid.NewGuid().ToString("N"),
            direction,
            new CallIdentity(
                "test",
                direction == CallDirection.Inbound ? new CallParty { Number = from } : new CallParty { Number = "+10000000000" },
                direction == CallDirection.Inbound ? new CallParty { Number = "+10000000000" } : new CallParty { Number = from }),
            new FakeCallOptions())
    {
        voice = SupportAudio(Audio);
        voice.CreateEndpoints(Pcm16k, canReceive, canSend);
        if (camera)
        {
            // A camera that receives and sends, as a call with video has.
            Camera = SupportVideo(Video);
            Camera.SetDirections(true, true);
            Camera.AttachSender(new Counting(this), static () => { });
        }

        SetConnected();
    }

    /// <summary>The camera's route, for a call made with one.</summary>
    public CallVideoRoute? Camera { get; }

    /// <summary>The pictures sent to this call's camera.</summary>
    public int PicturesSent => Volatile.Read(ref picturesSent);

    /// <summary>A picture arrives on the camera.</summary>
    public void Show()
    {
        var picture = new Picture();
        var frame = new OwnedVideoFrame
        {
            Frame = VideoFrame.CreateContiguous(
                new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 64, Height = 48 }, picture.Memory),
            Lease = picture
        };
        if (!Camera!.InboundSink.TryWrite(frame))
        {
            frame.Dispose();
        }
    }

    private sealed class Picture : IByteBufferLease
    {
        public Memory<byte> Memory { get; } = new byte[64 * 48 * 3 / 2];

        public void Dispose()
        {
        }
    }

    /// <summary>The call's audio changes direction, as after a renegotiation.</summary>
    public void SetDirections(bool canReceive, bool canSend) => voice.SetDirections(canReceive, canSend);

    /// <summary>The call's audio is written to <paramref name="sink"/>.</summary>
    public void AttachOutbound(IAudioSink sink)
    {
        voice.AttachOutbound(sink);
        voice.OpenOutbound();
    }

    /// <summary>The caller speaks.</summary>
    public void Say() => voice.InboundSink!.TryWrite(new AudioFrameView(new byte[640], Pcm16k, 320));

    public override CallStatistics Statistics => default;

    /// <summary>The caller presses a key.</summary>
    public void Press(DtmfDigit digit) => PublishDtmf(new DtmfEvent(digit, DtmfSource.Rfc4733, DateTimeOffset.UtcNow, null));

    protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

    private sealed record FakeCallOptions : CallOptions;

    private sealed class Counting(FakeCall call) : IVideoSink
    {
        public bool TryWrite(in VideoFrame frame)
        {
            Interlocked.Increment(ref call.picturesSent);
            return true;
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            frame.Dispose();
            Interlocked.Increment(ref call.picturesSent);
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal static class VoiceTestRuntime
{
    public const string AgentId = "voice-agent";

    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public static async Task<AgentRuntime> BuildAsync(
        IChatClient? client = null,
        Action<VoiceOptions>? voice = null,
        IVoicePipeline? pipeline = null,
        Func<VoiceSettings, VoiceSettings>? agentVoice = null,
        params IAgentMiddleware[] middleware)
    {
        var agent = new AgentConfig { Name = AgentId }.WithChatClient(client ?? new ScriptedChatClient());
        if (agentVoice is not null)
            agent = agent.WithVoice(agentVoice);
        var builder = new AgentRuntimeBuilder()
            .AddAgent(AgentId, agent, isDefault: true)
            .AddVoice(voice);
        foreach (var item in middleware)
            builder.WithMiddleware(item);
        var runtime = await builder.BuildAsync();
        if (pipeline is not null)
            runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        return runtime;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(Wait);
        try
        {
            while (!condition())
                await Task.Delay(10, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Timed out waiting until {because}.");
        }
    }

    public static AgentChannel OpenChannel(AgentRuntime runtime, string caller) =>
        runtime.Channels.TryGet(new ChannelKey("call", caller), out var channel)
            ? channel
            : throw new InvalidOperationException($"No open channel for {caller}.");
}

/// <summary>Answers every request with <see cref="Reply"/>.</summary>
internal sealed class ScriptedChatClient : IChatClient
{
    public string Reply { get; init; } = "Hello";

    public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue([.. messages]);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Requests.Enqueue([.. messages]);
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, Reply);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "scripted") : null;

    public void Dispose() { }
}

/// <summary>Records call hooks, optionally throwing from the start hook, and the errors the runtime reports.</summary>
internal sealed class RecordingCallMiddleware(string name, bool throwOnStart = false) : IVoiceCallMiddleware
{
    private readonly object _gate = new();
    private readonly List<string> _log = [];

    public ConcurrentQueue<CallStartedContext> Started { get; } = new();

    public ConcurrentQueue<CallEndedContext> Ended { get; } = new();

    public ConcurrentQueue<ErrorContext> Errors { get; } = new();

    public IReadOnlyList<string> Log
    {
        get { lock (_gate) return [.. _log]; }
    }

    public string? Say { get; init; }

    public async Task OnCallStartedAsync(CallStartedContext context, CancellationToken cancellationToken)
    {
        lock (_gate) _log.Add($"{name}:started");
        Started.Enqueue(context);
        if (throwOnStart)
            throw new InvalidOperationException($"{name} failed");
        if (Say is not null)
            await context.SayAsync(Say, cancellationToken);
    }

    public Task OnCallEndedAsync(CallEndedContext context, CancellationToken cancellationToken)
    {
        lock (_gate) _log.Add($"{name}:ended");
        Ended.Enqueue(context);
        return Task.CompletedTask;
    }

    public Task OnErrorAsync(ErrorContext context, CancellationToken cancellationToken)
    {
        Errors.Enqueue(context);
        return Task.CompletedTask;
    }
}

/// <summary>
/// A pipeline of fakes: the pump hands each consumer a reader the test feeds through <see cref="Say"/>, STT turns each
/// line into a final transcript and publishes the core transcript events, the reducer commits on every final transcript,
/// and outbound speech records what it is given.
/// </summary>
internal sealed class FakePipeline : IVoicePipeline
{
    private readonly Pipe.Channel<string> _lines = Pipe.Channel.CreateUnbounded<string>();

    public FakeOutboundSpeech Outbound { get; } = new();

    /// <summary>What decides the end of the caller's turns; null commits on every final transcript.</summary>
    public IEndOfTurnReducer? Reducer { get; init; }

    public ConcurrentQueue<VoiceCallSetup> Setups { get; } = new();

    public void Say(string line) => _lines.Writer.TryWrite(line);

    /// <summary>The pumps created, one per call: they count pauses and resumes (a bridge).</summary>
    public ConcurrentQueue<FakePump> Pumps { get; } = new();

    public ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken)
    {
        Setups.Enqueue(call);
        var pump = new FakePump();
        Pumps.Enqueue(pump);
        return ValueTask.FromResult<IInboundAudioPump?>(pump);
    }

    public ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ITurnEvidenceSource?>(null);

    public ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IEndOfTurnReducer?>(Reducer ?? new CommitOnFinal());

    public ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISpeechToTextLeg?>(new LineStt(_lines.Reader));

    public ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IOutboundSpeech?>(Outbound);

    public ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IRealtimeCallLeg?>(null);

    internal sealed class FakePump : IInboundAudioPump
    {
        public int Pauses;

        public int Resumes;

        public Pipe.ChannelReader<InboundAudioFrame> Subscribe(string consumer, int capacity) =>
            Pipe.Channel.CreateBounded<InboundAudioFrame>(capacity).Reader;

        public ValueTask PauseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Pauses);
            return ValueTask.CompletedTask;
        }

        public void Resume() => Interlocked.Increment(ref Resumes);

        public async Task RunAsync(CancellationToken cancellationToken) =>
            await Task.Delay(Timeout.Infinite, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LineStt(Pipe.ChannelReader<string> lines) : ISpeechToTextLeg
    {
        public async IAsyncEnumerable<CallerTranscript> TranscribeAsync(
            Pipe.ChannelReader<InboundAudioFrame> audio,
            IVoiceEventSink events,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var position = TimeSpan.Zero;
            await foreach (var line in lines.ReadAllAsync(cancellationToken))
            {
                var messageId = "msg-" + Guid.NewGuid().ToString("N");
                position += TimeSpan.FromSeconds(1);
                await events.PublishAsync(new UserAudioTranscriptCompletedEvent(line, messageId), cancellationToken);
                yield return new CallerTranscript(messageId, line, IsFinal: true, position);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CommitOnFinal : IEndOfTurnReducer
    {
        public EndOfTurnDecision Reduce(TurnEvidence evidence) =>
            evidence is TurnEvidence.Transcript { Text.IsFinal: true } ? EndOfTurnDecision.Commit : EndOfTurnDecision.Wait;

        public void Reset() { }
    }
}

internal sealed class FakeOutboundSpeech : IOutboundSpeech, IPlaybackTracker
{
    public ConcurrentQueue<ChannelOutput> Outputs { get; } = new();

    public int Interrupts;

    public int Pauses;

    public int Resumes;

    /// <summary>Whether the session sees speech playing; an interrupt stops it.</summary>
    public bool Speaking { get; set; }

    /// <summary>Whether the speech is paused; an interrupt or a resume ends it.</summary>
    public bool Paused { get; set; }

    /// <summary>What an interrupt cuts while <see cref="Speaking"/>; null for nothing.</summary>
    public SpeechCut? Cut { get; set; }

    public IPlaybackTracker Tracker => this;

    public bool IsSpeaking => Speaking;

    public bool IsPaused => Paused;

    public ValueTask<bool> PauseAsync(CancellationToken cancellationToken)
    {
        if (!Speaking)
            return ValueTask.FromResult(false);
        Interlocked.Increment(ref Pauses);
        Paused = true;
        return ValueTask.FromResult(true);
    }

    public ValueTask<bool> ResumeAsync(CancellationToken cancellationToken)
    {
        if (!Paused)
            return ValueTask.FromResult(false);
        Interlocked.Increment(ref Resumes);
        Paused = false;
        return ValueTask.FromResult(true);
    }

    public string? PlayingMessageId => null;

    /// <summary>Whether the reader of the output stands still at the next output until the call ends.</summary>
    public bool Stuck { get; set; }

    public async ValueTask OnOutputAsync(ChannelOutput output, CancellationToken cancellationToken)
    {
        Outputs.Enqueue(output);
        if (Stuck)
            await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public ValueTask<SpeechCut?> InterruptAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Interrupts);
        var cut = Speaking ? Cut : null;
        Speaking = false;
        Paused = false;
        return ValueTask.FromResult(cut);
    }

    public bool TryGetHeard(string messageId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out HeardText? heard)
    {
        heard = null;
        return false;
    }

    public ConcurrentQueue<string> Announcements { get; } = new();

    public int AnnouncementsStopped;

    public Task AnnounceAsync(string text, CancellationToken cancellationToken)
    {
        Announcements.Enqueue(text);
        return Task.CompletedTask;
    }

    public ValueTask StopAnnouncementsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref AnnouncementsStopped);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
