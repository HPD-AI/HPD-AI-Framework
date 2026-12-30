using HPD.Agent.Channels;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Agent.Voice.Pipeline.Recording;
using HPD.Calls;
using Microsoft.Extensions.Logging;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice;

/// <summary>
/// One call, start to end: open the caller's channel → acquire the answering agent's clients → call-started hooks → pump
/// the caller's audio → turns sent through the channel → output spoken → hang-up → close the channel → release the
/// clients → call-ended hooks. Every part of the speech pipeline is a seam from <see cref="IVoicePipeline"/>; a part that
/// is missing is left out.
/// </summary>
/// <remarks>
/// <para>
/// The call's agent is chosen once, when the call starts: the channel's binding, or what its route picks with no input.
/// The route is pinned to that choice (<see cref="VoiceOptions.PinOnce"/>), so the same agent answers every turn of the
/// call, and the pipeline and the client set (decision D15) are that agent's, acquired at the start and released when
/// the call ends.
/// </para>
/// <para>
/// A chat call whose agent has no speech-to-text client stays connected but is not heard: the session logs it and
/// publishes <see cref="UserAudioTranscriptFailedEvent"/> (<c>stt.not_configured</c>) on the conversation thread. The
/// call can still speak (a greeting, <c>SayAsync</c>, an outbound announcement), as a call whose agent has no
/// text-to-speech client stays connected and silent.
/// </para>
/// <para>
/// A call that fails, such as one whose agent's text-to-speech client does not resolve, is hung up, logged, and reported
/// on the conversation thread with <see cref="CallFailedEvent"/>: the client setup diagnostic's code and message.
/// </para>
/// </remarks>
internal sealed partial class VoiceCallSession : ICallSessionControl
{
    private const int ConsumerFrames = 100;

    private readonly VoiceFeature _feature;
    private readonly Call _call;
    private readonly ChannelBinding? _binding;
    private readonly ILogger _logger;
    private readonly List<string> _agents = [];
    private readonly List<Task> _replacements = [];
    private string? _agentId;
    private int _callerTurns;
    private int _agentTurns;
    private int _interruptions;
    // Conversation turns started and not yet ended: a preemptive reply waits for a quiet conversation.
    private int _turnsRunning;
    private TurnLatency? _latency;

    // Set for a call that joins a thread an application owns (AnswerCallAsync with a thread): its channel is the call's.
    private readonly CallThread? _target;

    public VoiceCallSession(VoiceFeature feature, Call call, ChannelBinding? binding, CallThread? target = null)
    {
        _feature = feature;
        _call = call;
        _binding = binding;
        _target = target;
        _logger = feature.Logger;
        _turns = new CallTurns(feature.TurnGate, feature.TimeProvider);
    }

    // A chat call's end. The token is cancelled HangUpWait after the hang-up; the turn loop hands over what the caller said
    // last, oldest first; and the turns this call's caller asked for are cancelled, never another client's on the thread.
    // _workflowTurn: the last run of a binding other than an agent, whose turns are not in _turns.
    private CancellationToken _closing;
    private readonly TaskCompletionSource<IReadOnlyList<ChannelInput>> _lastWords = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set once the turn loop sends no more turns, which can be a while before the last words are there.
    private readonly TaskCompletionSource _turnsSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CallTurns _turns;
    private volatile string? _workflowTurn;
    private volatile bool _spokeAtHangUp;

    /// <param name="callToken">The call host's token: cancelled when the call ends.</param>
    public async Task RunAsync(CancellationToken callToken)
    {
        var context = _feature.Context;
        var startedAt = _feature.TimeProvider.GetTimestamp();
        var caller = CallerOf(_call);
        // A caller's calls share their channel; a call on an application's thread has a channel of its own.
        var key = new ChannelKey("call", _target is null ? caller.Id : _call.Id);
        if (!_feature.TryBeginCall(key, _call))
        {
            _logger.LogWarning(
                "Call {CallId} hung up: caller {Caller} is already on call {Other}, and a caller has one live call.",
                _call.Id, caller.Id, key);
            await _call.HangUpAsync(CallEnd.HungUp, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        AgentChannel? channel = null;
        AgentClientSet? clients = null;
        IVoiceEventSink? events = null;
        CallRecorder? recorder = null;
        ReplyAudioRecorder? replies = null;
        var hooksStarted = false;
        var reason = CallEndReason.Failed;
        try
        {
            (channel, var isFirstCall) = _target is { } target
                ? (await _feature.AttachAsync(key, target, callToken).ConfigureAwait(false), true)
                : await _feature.OpenAsync(key, _binding, callToken).ConfigureAwait(false);
            await context.WaitForChannelOpenedAsync(channel, callToken).ConfigureAwait(false);

            var resolution = await channel.ResolveAsync(null, callToken).ConfigureAwait(false);
            events = new ThreadEventSink(context, resolution.Thread);
            _thread = resolution.Thread;
            var agentId = resolution.Binding is ChannelBinding.Agent agent ? agent.AgentId : null;
            _agentId = agentId;
            var agentConfig = agentId is null
                ? null
                : (await context.Runtime.Agents.GetAsync(agentId, callToken).ConfigureAwait(false))?.Config;
            var voice = agentConfig?.Voice ?? new VoiceSettings();
            if (!voice.Enabled)
            {
                _logger.LogWarning(
                    "Call {CallId} hung up: voice is turned off for agent {AgentId} (AgentConfig.Voice.Enabled).",
                    _call.Id, agentId);
                await _call.HangUpAsync(CallEnd.HungUp, CancellationToken.None).ConfigureAwait(false);
                reason = CallEndReason.HungUp;
                return;
            }

            // The call's lease on the agent's clients: speech to text, text to speech and the detectors resolve from it.
            clients = agentId is null
                ? null
                : await context.AcquireClientsAsync(agentId, null, callToken).ConfigureAwait(false);
            // Recording is decided once, by the call's agent: the whole call is recorded, or none of it.
            if (voice.Recording.CallAudio)
                recorder = new CallRecorder(_call.Id, _feature.TimeProvider, _logger);
            if (voice.Recording.ReplyAudio)
                replies = new ReplyAudioRecorder(
                    context.ContentStore, resolution.Thread.SessionId, resolution.Thread.ThreadId, _call.Id, events, _logger);
            _recorder = recorder;
            _player = new CallAudioPlayer(_call, recorder is null ? null : recorder.RecordAgent);
            var setup = new VoiceCallSetup(
                _call, channel, caller, agentId, agentConfig, voice,
                context.ResolveTransport(agentConfig), events, context.LoggerFactory, clients)
            {
                Player = _player,
                ReplyAudio = replies,
                StillClosing = StillClosing
            };
            reason = await RunCallAsync(setup, isFirstCall, startedAt, () => hooksStarted = true, callToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !callToken.IsCancellationRequested)
        {
            _logger.LogError(exception, "Call {CallId} from {Caller} failed.", _call.Id, caller.Id);
            reason = CallEndReason.Failed;
            if (events is not null)
                await ReportFailedAsync(events, exception).ConfigureAwait(false);
            await _call.HangUpAsync(CallEnd.HungUp, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The call ended while its channel was opening.
            reason = ReasonOf(_call);
        }
        finally
        {
            if (channel is not null)
                await CloseAsync(channel).ConfigureAwait(false);
            Task[] stillClosing;
            lock (_stillClosing)
                stillClosing = [.. _stillClosing];
            if (stillClosing.Length > 0)
                _feature.FinishLater(ReleaseAfterAsync(clients, stillClosing));
            else if (clients is not null)
                await ReleaseAsync(clients).ConfigureAwait(false);
            _feature.EndCall(key, _call);
            if (events is not null)
                await KeepCallOutcomeAsync(events, replies, recorder, channel).ConfigureAwait(false);
            if (recorder is not null)
                await recorder.DisposeAsync().ConfigureAwait(false);
            if (hooksStarted && channel is not null)
                await EndAsync(channel, caller, events!, reason, _feature.TimeProvider.GetElapsedTime(startedAt))
                    .ConfigureAwait(false);
        }
    }

    private async Task<CallEndReason> RunCallAsync(
        VoiceCallSetup setup,
        bool isFirstCall,
        long startedAt,
        Action hooksStarted,
        CancellationToken callToken)
    {
        var channel = setup.Channel;
        // The agent hears and speaks, so it needs audio both ways, which a call may not have (a video-only call). Known once
        // connected: a call this side offered reports both until the answer.
        try
        {
            await _call.WaitForConnectedAsync(callToken).ConfigureAwait(false);
        }
        catch (CallException)
        {
            return ReasonOf(_call);
        }

        var audio = _call.Audio.State;
        if (!audio.CanReceive || !audio.CanSend)
        {
            _logger.LogWarning(
                "Call {CallId} hung up: a voice agent needs audio both ways, and the call can receive: {CanReceive}, send: {CanSend}.",
                _call.Id, audio.CanReceive, audio.CanSend);
            await _call.HangUpAsync(CallEnd.HungUp, CancellationToken.None).ConfigureAwait(false);
            return CallEndReason.HungUp;
        }

        var pipeline = _feature.Pipeline;
        _channel = channel;
        using var control = channel.AddCapability<ICallControl>(new CallControl(_call, this));
        await using var outbound = setup.Transport == AgentModelTransportMode.Chat &&
            await pipeline.CreateOutboundSpeechAsync(setup, callToken).ConfigureAwait(false) is { } created
                ? new Owned<IOutboundSpeech>(created)
                : null;
        using var tracker = outbound is null ? null : channel.AddCapability(outbound.Value.Tracker);
        _outbound = outbound?.Value;
        var latency = _latency = new TurnLatency(_call.Id, setup.Caller.Id, setup.Events, _feature.TimeProvider);
        if (outbound is not null)
            outbound.Value.Milestones = latency.OnSpeech;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(callToken);
        using var closing = new CancellationTokenSource();
        _closing = closing.Token;
        // Permission requests answered by the caller; their prompts are spoken by the outbound speech, or on a realtime
        // call by the realtime leg once it has text to speech.
        await using var approvals = new CallApprovals(setup, _feature.TimeProvider, _logger);
        if (outbound is not null)
            approvals.UseAnnouncer(outbound.Value);
        // A realtime leg reads the output itself: the hooks wait for it to read, so it hears (and speaks) the greeting.
        var legReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup = setup with
        {
            TurnsHeld = () => approvals.IsWaiting,
            HearAnswer = approvals.HearAsync,
            AnnouncerReady = approvals.UseAnnouncer,
            ReadingOutput = () => legReading.TrySetResult(),
            CallerTurnSent = () => Interlocked.Increment(ref _callerTurns),
            Interrupted = () => Interlocked.Increment(ref _interruptions)
        };
        var keypad = approvals.RunAsync(stop.Token);

        // Read output from before anything is said, so the greeting and every reply reach the speaker.
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Live, stop.Token);
        var speaking = SpeakAsync(outputs, outbound?.Value, approvals, stop.Token);

        await setup.Events.PublishAsync(
            new CallStartedEvent(
                _call.Id, _call.Route, _call.Direction == CallDirection.Outbound ? "outbound" : "inbound",
                setup.Caller.Id, setup.Caller.DisplayName, isFirstCall),
            callToken).ConfigureAwait(false);

        hooksStarted();
        var hooksGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = StartHooksAfterAsync(hooksGo.Task, setup, isFirstCall, callToken);
        var hearing = HearAsync(setup, outbound?.Value, approvals, hooks, stop.Token);
        if (setup.Transport == AgentModelTransportMode.Realtime)
        {
            try
            {
                await Task.WhenAny(legReading.Task, hearing).WaitAsync(_feature.Options.CallStartedTimeout, callToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Call {CallId}: the realtime leg was not reading after {Timeout}; the call starts anyway.",
                    _call.Id, _feature.Options.CallStartedTimeout);
            }
            catch (OperationCanceledException) when (callToken.IsCancellationRequested)
            {
            }
        }
        hooksGo.TrySetResult();
        await hooks.ConfigureAwait(false);

        // The call runs until it ends, or until the channel closes under it (the runtime stops).
        var ended = _call.WaitForEndAsync(CancellationToken.None);
        CallEndReason reason;
        if (await Task.WhenAny(ended, channel.Completion).ConfigureAwait(false) == ended)
        {
            reason = ReasonOf(_call);
        }
        else
        {
            reason = CallEndReason.Shutdown;
            await _call.HangUpAsync(CallEnd.HostStopped, CancellationToken.None).ConfigureAwait(false);
        }

        _turns.HangUp(_thread);
        _spokeAtHangUp = outbound?.Value is { IsSpeaking: true } or { IsPaused: true };
        await stop.CancelAsync().ConfigureAwait(false);
        closing.CancelAfter(HangUpWait);
        // The speech stops first, so what was heard ends at the hang-up.
        var cut = outbound is null ? null : await CutQuietlyAsync(outbound.Value).ConfigureAwait(false);
        var bridge = EndBridgeAsync();
        if (setup.Transport == AgentModelTransportMode.Chat)
            await KeepConversationAsync(setup, hearing, cut).ConfigureAwait(false);
        else
            await WaitForRealtimeHeardAsync(hearing).ConfigureAwait(false);
        await bridge.ConfigureAwait(false);
        await CloseAsync(channel).ConfigureAwait(false);
        await QuietlyAsync(speaking, "speaking").ConfigureAwait(false);
        await QuietlyAsync(hearing, "hearing").ConfigureAwait(false);
        await QuietlyAsync(keypad, "keypad").ConfigureAwait(false);
        await latency.FlushAsync().ConfigureAwait(false);
        _turns.Close();
        Task[] replacements;
        lock (_replacements)
            replacements = [.. _replacements];
        try
        {
            // One still behind another client's turn is written after it; the call does not wait for that. A realtime call
            // has waited for its own already.
            await Task.WhenAll(replacements).WaitAsync(_closing).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        return reason;
    }

    private async Task StartHooksAfterAsync(Task go, VoiceCallSetup setup, bool isFirstCall, CancellationToken cancellationToken)
    {
        await go.ConfigureAwait(false);
        await StartHooksAsync(setup, isFirstCall, cancellationToken).ConfigureAwait(false);
    }

    // Started hooks, in the order the middleware were added. A failure is reported and the call goes on.
    private async Task StartHooksAsync(VoiceCallSetup setup, bool isFirstCall, CancellationToken cancellationToken)
    {
        var context = _feature.Context;
        // A call on an application's thread continues it when the thread holds messages; a call on the caller's own
        // channel when the caller has already said something on it (a thread holding only greetings is no conversation).
        var continues = _target is { } target
            ? await context.Runtime.SessionStore.GetThreadAsync(target.Thread, cancellationToken).ConfigureAwait(false) is
                { MessageCount: > 0 }
            : _thread is { } thread &&
              (await context.Runtime.SessionStore.ProjectThreadAsync(
                      thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
                  .ConfigureAwait(false))?.Messages.Any(static message => message.Role == Microsoft.Extensions.AI.ChatRole.User) == true;
        var started = new CallStartedContext((text, token) => setup.Channel.SayAsync(text, token))
        {
            ContinuesConversation = continues,
            CallId = _call.Id,
            AgentId = setup.AgentId,
            Voice = setup.Voice,
            Channel = setup.Channel.Context,
            Caller = setup.Caller,
            Services = context.Services,
            IsFirstCall = isFirstCall,
            SinceLastCall = isFirstCall ? null : _feature.SinceLastCall(setup.Channel.Key)
        };
        foreach (var middleware in context.SharedMiddleware.OfType<IVoiceCallMiddleware>())
        {
            try
            {
                await middleware.OnCallStartedAsync(started, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                await context.ReportErrorAsync(exception, ErrorSource.Channel, nameof(IVoiceCallMiddleware.OnCallStartedAsync))
                    .ConfigureAwait(false);
            }
        }
    }

    // CallEnded on the thread, then ended hooks in reverse order. The call is gone; nothing here delays the hang-up.
    private async Task EndAsync(
        AgentChannel channel,
        ChannelParticipant caller,
        IVoiceEventSink events,
        CallEndReason reason,
        TimeSpan duration)
    {
        var context = _feature.Context;
        string[] agents;
        lock (_agents)
            agents = [.. _agents];
        try
        {
            await events.PublishAsync(
                new CallEndedEvent(
                    _call.Id, reason, duration, Volatile.Read(ref _callerTurns), Volatile.Read(ref _agentTurns),
                    Volatile.Read(ref _interruptions), agents),
                _feature.Stopping).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Recording the end of call {CallId} failed.", _call.Id);
        }

        var ended = new CallEndedContext
        {
            CallId = _call.Id,
            AgentId = _agentId,
            Channel = channel.Context,
            Caller = caller,
            Services = context.Services,
            Reason = reason,
            Duration = duration
        };
        foreach (var middleware in context.SharedMiddleware.OfType<IVoiceCallMiddleware>().Reverse())
        {
            try
            {
                await middleware.OnCallEndedAsync(ended, _feature.Stopping).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await context.ReportErrorAsync(exception, ErrorSource.Channel, nameof(IVoiceCallMiddleware.OnCallEndedAsync))
                    .ConfigureAwait(false);
            }
        }
    }

    // Counts the conversation's turns and gives every output to the speaker, in order.
    private async Task SpeakAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        IOutboundSpeech? outbound,
        CallApprovals approvals,
        CancellationToken cancellationToken)
    {
        await foreach (var output in outputs.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            _latency?.OnOutput(output);
            if (output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed)
            {
                Interlocked.Decrement(ref _turnsRunning);
                _turns.Finished(
                    output.Source.Event.ThreadExecutionId,
                    cancelled: output is ChannelOutput.TurnFinished { Outcome: ThreadExecutionOutcome.Cancelled });
            }
            if (output is ChannelOutput.TurnStarted turn)
            {
                Interlocked.Increment(ref _turnsRunning);
                Interlocked.Increment(ref _agentTurns);
                lock (_agents)
                {
                    if (!_agents.Contains(turn.AgentId, StringComparer.Ordinal))
                        _agents.Add(turn.AgentId);
                }
            }

            // A turn cancelled before its speech was all heard (a newer caller turn superseded it, or it was interrupted):
            // what it has not said yet is not said, and history keeps what the caller heard of the message playing.
            if (outbound is not null &&
                output is ChannelOutput.TurnFinished { Outcome: ThreadExecutionOutcome.Cancelled, Source.Event: ThreadExecutionFinishedEvent cancelled } &&
                await outbound.CutTurnAsync(cancelled.ThreadExecutionId, cancellationToken).ConfigureAwait(false) is { } cut &&
                _channel is { } channel)
            {
                lock (_replacements)
                    _replacements.Add(ReplaceWithHeardAsync(channel, cut));
            }

            if (outbound is not null)
                await outbound.OnOutputAsync(output, cancellationToken).ConfigureAwait(false);
            await approvals.OnOutputAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    // Hears the caller: the realtime leg on a realtime agent, otherwise evidence and STT into the end-of-turn reducer,
    // whose commits are sent to the channel.
    private async Task HearAsync(
        VoiceCallSetup setup,
        IOutboundSpeech? outbound,
        CallApprovals approvals,
        Task hooks,
        CancellationToken cancellationToken)
    {
        var pipeline = _feature.Pipeline;
        await using var pump = await pipeline.CreatePumpAsync(setup, cancellationToken).ConfigureAwait(false) is { } createdPump
            ? new Owned<IInboundAudioPump>(createdPump)
            : null;
        if (pump is null)
            return;
        _pump = pump.Value;
        // The caller's side of the call recording reads the pump like any consumer.
        var recording = _recorder is { } recorder
            ? recorder.RecordCallerAsync(pump.Value.Subscribe("recorder", ConsumerFrames), cancellationToken)
            : Task.CompletedTask;
        try
        {
            await HearWithAsync(setup, pump.Value, outbound, approvals, hooks, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await QuietlyAsync(recording, "recording").ConfigureAwait(false);
        }
    }

    private async Task HearWithAsync(
        VoiceCallSetup setup,
        IInboundAudioPump pumpValue,
        IOutboundSpeech? outbound,
        CallApprovals approvals,
        Task hooks,
        CancellationToken cancellationToken)
    {
        var pipeline = _feature.Pipeline;
        var pump = new Borrowed<IInboundAudioPump>(pumpValue);
        if (setup.Transport == AgentModelTransportMode.Realtime)
        {
            await using var realtime = await pipeline.CreateRealtimeAsync(setup, cancellationToken).ConfigureAwait(false) is { } leg
                ? new Owned<IRealtimeCallLeg>(leg)
                : null;
            if (realtime is null)
            {
                _logger.LogWarning(
                    "Call {CallId}: agent {AgentId} runs on the realtime transport, and voice has no realtime leg for it.",
                    _call.Id, setup.AgentId);
                return;
            }
            var audio = pump.Value.Subscribe("realtime", ConsumerFrames);
            await Task.WhenAll(
                pump.Value.RunAsync(cancellationToken),
                realtime.Value.RunAsync(setup, audio, cancellationToken)).ConfigureAwait(false);
            return;
        }

        await using var stt = await pipeline.CreateSpeechToTextAsync(setup, cancellationToken).ConfigureAwait(false) is { } createdStt
            ? new Owned<ISpeechToTextLeg>(createdStt)
            : null;
        if (stt is null)
        {
            await ReportNotHeardAsync(setup, cancellationToken).ConfigureAwait(false);
            return;
        }
        var reducer = await pipeline.CreateReducerAsync(setup, cancellationToken).ConfigureAwait(false);
        if (reducer is null)
            return;
        await using var evidence = await pipeline.CreateTurnEvidenceAsync(setup, cancellationToken).ConfigureAwait(false) is { } source
            ? new Owned<ITurnEvidenceSource>(source)
            : null;

        var merged = Pipe.Channel.CreateUnbounded<TurnEvidence>(new Pipe.UnboundedChannelOptions { SingleReader = true });
        // The audio often ends just before the hang-up is known. Speech to text learns of its end only from the hand-over, which
        // first says whether the caller was speaking.
        var audioEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sttAudio = new HeldEnd<InboundAudioFrame>(pump.Value.Subscribe("stt", ConsumerFrames), audioEnd.Task);
        var turnAudio = evidence is null ? null : pump.Value.Subscribe("turn", ConsumerFrames);
        var pumping = pump.Value.RunAsync(cancellationToken);
        // The leg's transcript events are held back: the turn loop publishes them under the turn's message id (one caller
        // turn may span several utterances), so a reader matches them to the user message the turn becomes.
        // It outlives a hang-up: speech to text may still owe the caller's last words (HandOverLastWordsAsync).
        using var feed = new CancellationTokenSource();
        var feeding = FeedAsync(
            merged.Writer, stt.Value, sttAudio, evidence?.Value, turnAudio, new TranscriptEventsHeld(setup.Events), cancellationToken,
            feed.Token);

        try
        {
            await ReduceAsync(
                setup, merged.Reader, reducer, stt.Value, audioEnd, outbound, approvals, hooks, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A hang-up ends the turn loop this way: the speech-to-text session is closed before the call has ended.
            await feed.CancelAsync().ConfigureAwait(false);
            await QuietlyAsync(feeding, "evidence").ConfigureAwait(false);
            throw;
        }
        await QuietlyAsync(pumping, "pump").ConfigureAwait(false);
        await QuietlyAsync(feeding, "evidence").ConfigureAwait(false);
    }

    private static async Task FeedAsync(
        Pipe.ChannelWriter<TurnEvidence> writer,
        ISpeechToTextLeg stt,
        Pipe.ChannelReader<InboundAudioFrame> sttAudio,
        ITurnEvidenceSource? evidence,
        Pipe.ChannelReader<InboundAudioFrame>? turnAudio,
        IVoiceEventSink events,
        CancellationToken hungUp,
        CancellationToken cancellationToken)
    {
        async Task TranscriptsAsync()
        {
            await foreach (var transcript in stt.TranscribeAsync(sttAudio, events, cancellationToken).ConfigureAwait(false))
                await writer.WriteAsync(new TurnEvidence.Transcript(transcript.Position, transcript), cancellationToken).ConfigureAwait(false);
        }

        async Task EvidenceAsync()
        {
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(hungUp, cancellationToken);
            try
            {
                await foreach (var item in evidence!.ReadAsync(turnAudio!, listening.Token).ConfigureAwait(false))
                    await writer.WriteAsync(item, listening.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (hungUp.IsCancellationRequested)
            {
                // The words speech to text still owes are waited for without it.
            }
        }

        try
        {
            List<Task> feeds = [TranscriptsAsync()];
            if (evidence is not null)
                feeds.Add(EvidenceAsync());
            await Task.WhenAll(feeds).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception exception)
        {
            writer.TryComplete(exception is OperationCanceledException ? null : exception);
            throw;
        }
    }

    /// <summary>Reads <paramref name="inner"/>, and says that it has ended only once <paramref name="end"/> has completed.</summary>
    private sealed class HeldEnd<T>(Pipe.ChannelReader<T> inner, Task end) : Pipe.ChannelReader<T>
    {
        public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T item) => inner.TryRead(out item);

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            if (await inner.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                return true;
            await end.WaitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    // The turn loop: each piece of evidence, and each timed check the reducer asks for, goes to the reducer; a commit sends
    // the turn's text (its finals, then the latest interim when the wait for the final ran out). Each end of speech asks the
    // STT leg to commit (D16), and the reducer waits for that commit's final. After a commit the text starts over, and a
    // transcript of speech already sent (a final that arrives after its turn went with interim text) is dropped.
    // Transcript events, one line per caller turn: the turn's text so far under the turn's message id (the id of the user
    // message it becomes), then, when the turn is sent or let go, its whole text as the completed transcript. A
    // transcript of speech already sent is not published: what the model got is what the thread says was said.
    private sealed class TurnTranscript(IVoiceEventSink events)
    {
        private string? _published;

        public async ValueTask UpdatedAsync(HPD.Agent.Voice.Pipeline.Turns.CallerTurnText turn, CancellationToken cancellationToken)
        {
            if (turn.MessageId is not { } id || turn.IsEmpty)
                return;
            var text = turn.Text;
            if (string.Equals(text, _published, StringComparison.Ordinal))
                return;
            _published = text;
            await events.PublishAsync(new UserAudioTranscriptDeltaEvent(text, id), cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask CompletedAsync(HPD.Agent.Voice.Pipeline.Turns.CallerTurnText turn, CancellationToken cancellationToken)
        {
            _published = null;
            if (turn.MessageId is not { } id || turn.IsEmpty)
                return;
            await events.PublishAsync(new UserAudioTranscriptCompletedEvent(turn.Text, id), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Passes the STT leg's events on, except its transcript updates, which the turn loop publishes.</summary>
    private sealed class TranscriptEventsHeld(IVoiceEventSink inner) : IVoiceEventSink
    {
        public ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default) =>
            evt is UserAudioTranscriptDeltaEvent or UserAudioTranscriptCompletedEvent
                ? ValueTask.CompletedTask
                : inner.PublishAsync(evt, cancellationToken);
    }

    private async Task ReduceAsync(
        VoiceCallSetup setup,
        Pipe.ChannelReader<TurnEvidence> evidence,
        IEndOfTurnReducer reducer,
        ISpeechToTextLeg stt,
        TaskCompletionSource audioEnd,
        IOutboundSpeech? outbound,
        CallApprovals approvals,
        Task hooks,
        CancellationToken cancellationToken)
    {
        var pending = new PendingTurn(setup.Voice.Turn.Commits == VoiceTranscriptCommits.Provider);
        try
        {
            await ReduceTurnsAsync(setup, pending, evidence, reducer, stt, outbound, approvals, hooks, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            // Asked first: the request ends with its turn, which the hang-up cancels from here on.
            var answering = approvals.IsWaiting;
            _turnsSent.TrySetResult();
            await HandOverLastWordsAsync(
                setup, pending, evidence, stt, audioEnd, answering, cancellationToken.IsCancellationRequested).ConfigureAwait(false);
        }
    }

    // The caller's turn being heard. Over: said over the agent's speech. BargedIn: its latest stretch of speech paused or cut
    // that speech; Cut: the turn did. Decided: the end of turn is decided, and the turn is on its way to the channel.
    private sealed class PendingTurn(bool providerCommits)
    {
        private bool _unheard;

        public HPD.Agent.Voice.Pipeline.Turns.CallerTurnText Text { get; } = new();

        public bool Over { get; set; }

        public bool BargedIn { get; set; }

        public bool Cut { get; set; }

        public ChannelInput? Decided { get; set; }

        public bool Transcribed { get; set; }

        /// <summary>Whether the caller is speaking.</summary>
        public bool Speaking { get; private set; }

        /// <summary>The commits whose final has not come.</summary>
        public HashSet<string> Owed { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether the caller spoke and a provider that commits on its own may owe the final of it. After the hang-up no final
        /// settles that: it may be of an earlier sentence, and the provider does not say which.
        /// </summary>
        public bool Unheard => providerCommits && _unheard;

        /// <summary>Whether speech to text has not said all of what the caller did: they hung up in mid-sentence.</summary>
        public bool OwesWords => Speaking || Unheard || Owed.Count > 0 || Text.EndsWithInterim;

        public void SpeechStarted()
        {
            Speaking = true;
            _unheard = true;
        }

        public void SpeechStopped() => Speaking = false;

        public void Heard(CallerTranscript transcript, bool hungUp)
        {
            if (transcript.CommitId is { } answered)
                Owed.Remove(answered);
            if (transcript.IsFinal && !Speaking && !hungUp)
                _unheard = false;
        }

        /// <summary>
        /// The turn was sent or let go, with what was said before the caller speaks again. With a provider that commits on its
        /// own, a second sentence already spoken whose final is still to come is not known here: a hang-up before it loses it.
        /// </summary>
        public void NothingOwed()
        {
            Owed.Clear();
            _unheard = Speaking;
        }
    }

    // The turn loop ended, at a hang-up or because speech to text did: what the caller said that may not be saved yet, for
    // KeepConversationAsync, next to the turns it sent: a turn whose send was broken off, and words whose end of turn was not
    // decided, unless they would not have been a turn. A caller who hung up in mid-sentence is waited for, up to
    // LastWordsWait: speech to text is told that the speech has ended, and gives the final it owes. Without it the interim
    // text is kept, as in a turn whose wait for the final ran out.
    private async Task HandOverLastWordsAsync(
        VoiceCallSetup setup,
        PendingTurn pending,
        Pipe.ChannelReader<TurnEvidence> evidence,
        ISpeechToTextLeg stt,
        TaskCompletionSource audioEnd,
        bool answering,
        bool hungUp)
    {
        var turn = pending.Text;
        List<ChannelInput> last = [];
        List<ChannelInput> untranscribed = [];
        if (pending.Decided is { } decided)
        {
            last.Add(decided);
            if (!pending.Transcribed)
                untranscribed.Add(decided);
            turn.Sent();
            pending.NothingOwed();
            Interlocked.Increment(ref _callerTurns);
        }
        while (evidence.TryRead(out var item))
            await TakeAsync(item).ConfigureAwait(false);
        if (hungUp && pending.OwesWords && !answering)
        {
            if (pending.Speaking || pending.Unheard)
                await EndSpeechAsync(TimeSpan.MaxValue).ConfigureAwait(false);
            audioEnd.TrySetResult();
            using var wait = new CancellationTokenSource(LastWordsWait);
            try
            {
                while (pending.OwesWords && await evidence.WaitToReadAsync(wait.Token).ConfigureAwait(false))
                {
                    while (evidence.TryRead(out var item))
                        await TakeAsync(item).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug(
                    "Call {CallId}: speech to text did not finish what the caller said last within {Wait} of the hang-up.",
                    _call.Id, LastWordsWait);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Call {CallId}: speech to text failed after the hang-up.", _call.Id);
            }
        }
        // Words said while a permission request waits answer it and are not a turn.
        if (!turn.IsEmpty && !answering && !IsOnlyHesitation(setup.Voice, turn.Text) &&
            IsTurn(setup.Voice, turn.Text, pending.Over || pending.BargedIn, pending.Cut))
        {
            var words = new ChannelInput { Sender = setup.Caller, Text = turn.Text, MessageId = turn.MessageId };
            last.Add(words);
            untranscribed.Add(words);
            turn.Sent();
            Interlocked.Increment(ref _callerTurns);
        }
        _lastWords.TrySetResult(last);
        if (untranscribed.Count == 0)
            return;
        // A slow look at the thread leaves time to publish.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        reading.CancelAfter(LastWordsWait);
        if (await ThreadWasDeletedAsync(reading.Token).ConfigureAwait(false))
            return;
        foreach (var words in untranscribed)
            await QuietlyAsync(
                    setup.Events.PublishAsync(new UserAudioTranscriptCompletedEvent(words.Text!, words.MessageId!), _closing).AsTask(),
                    "last transcript")
                .ConfigureAwait(false);

        async ValueTask TakeAsync(TurnEvidence item)
        {
            switch (item)
            {
                case TurnEvidence.Transcript heard:
                    pending.Heard(heard.Text, hungUp);
                    turn.Add(heard.Text);
                    break;
                case TurnEvidence.SpeechStarted:
                    pending.SpeechStarted();
                    pending.Over |= _spokeAtHangUp;
                    if (audioEnd.Task.IsCompleted)
                        await EndSpeechAsync(TimeSpan.MaxValue).ConfigureAwait(false);
                    break;
                case TurnEvidence.SpeechStopped stopped:
                    await EndSpeechAsync(stopped.Position).ConfigureAwait(false);
                    break;
            }
        }

        async ValueTask EndSpeechAsync(TimeSpan position)
        {
            pending.SpeechStopped();
            if (hungUp && await stt.EndOfSpeechAsync(position, CancellationToken.None).ConfigureAwait(false) is { } commit)
            {
                turn.CommitRequested(commit);
                pending.Owed.Add(commit);
            }
        }
    }

    private async Task ReduceTurnsAsync(
        VoiceCallSetup setup,
        PendingTurn pending,
        Pipe.ChannelReader<TurnEvidence> evidence,
        IEndOfTurnReducer reducer,
        ISpeechToTextLeg stt,
        IOutboundSpeech? outbound,
        CallApprovals approvals,
        Task hooks,
        CancellationToken cancellationToken)
    {
        var turn = pending.Text;
        var transcript = new TurnTranscript(setup.Events);
        var latency = _latency ?? new TurnLatency(_call.Id, setup.Caller.Id, setup.Events, _feature.TimeProvider);
        await using var preemptive = new PreemptiveReplies(
            setup.Channel, setup.Caller, setup.Voice.Turn.Preemptive, _logger, _call.Id, _feature.TimeProvider);
        // The pending turn's speech, from its first start to its latest stop: a long turn gets no preemptive reply.
        TimeSpan? turnSpeechFrom = null;
        var turnSpeechTo = TimeSpan.Zero;

        // A preemptive reply starts only while the conversation is quiet: nothing spoken or paused, no turn running, no
        // approval waiting, the start hooks done and the heard text stored, so the history it reads is the turn's.
        bool CanPrepare() =>
            outbound is not { IsSpeaking: true } && outbound is not { IsPaused: true } && !approvals.IsWaiting &&
            Volatile.Read(ref _turnsRunning) <= 0 && hooks.IsCompleted && !ReplacementsPending();

        void LetGo()
        {
            preemptive.Reset();
            latency.Dropped();
            turnSpeechFrom = null;
        }
        var bargeIn = setup.Voice.BargeIn;
        var time = _feature.TimeProvider;
        TimeSpan? speechStarted = null;
        // Barge-in (D14 (b)): the caller's speech over the agent's, long enough and with enough words, pauses it (or with
        // ResumeAfterFalseInterruption off cuts it) once per stretch of speech. Paused speech is cut when the caller's turn
        // is a real interruption, and resumes after FalseInterruptionTimeout of quiet with no turn.
        var speechEnd = TimeSpan.Zero;
        string? heardSinceStart = null;
        long? quietSince = null;

        // The time left until paused speech resumes; null while it is not to resume (not paused, the caller speaking, or a
        // turn pending).
        TimeSpan? ResumeDue() =>
            quietSince is { } since && outbound is { IsPaused: true } && speechStarted is null && turn.IsEmpty
                ? bargeIn.FalseInterruptionTimeout - time.GetElapsedTime(since)
                : null;

        async Task BargeInOrPauseAsync()
        {
            pending.BargedIn = true;
            if (bargeIn.ResumeAfterFalseInterruption)
            {
                if (await outbound!.PauseAsync(cancellationToken).ConfigureAwait(false))
                    quietSince = null;
            }
            else
            {
                pending.Cut |= await BargeInAsync(setup, outbound!, !approvals.IsWaiting, cancellationToken).ConfigureAwait(false);
            }
        }

        while (true)
        {
            if (ResumeDue() is { } resumeDue && resumeDue <= TimeSpan.Zero)
            {
                // A false interruption: the caller went quiet and no turn came of it.
                quietSince = null;
                await outbound!.ResumeAsync(cancellationToken).ConfigureAwait(false);
            }

            EndOfTurnDecision decision;
            if (evidence.TryRead(out var item))
            {
                switch (item)
                {
                    case TurnEvidence.SpeechStarted started:
                        speechStarted = started.Position;
                        pending.SpeechStarted();
                        turnSpeechFrom ??= started.Position;
                        // A reply may follow: the text-to-speech connection is opened again if it sat idle (D20 (c)).
                        outbound?.KeepWarm();
                        speechEnd = started.Position;
                        heardSinceStart = null;
                        pending.BargedIn = false;
                        quietSince = null;
                        pending.Over |= outbound is { IsSpeaking: true };
                        await setup.Events.PublishAsync(new CallerSpeechStartedEvent(_call.Id, started.Position), cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case TurnEvidence.Speaking speaking:
                        speechEnd = speaking.Position;
                        break;
                    case TurnEvidence.SpeechStopped stopped:
                        speechEnd = stopped.Position;
                        turnSpeechTo = stopped.Position;
                        latency.SpeechEnded();
                        if (!pending.BargedIn && speechStarted is { } start &&
                            BargesIn(bargeIn, outbound, stopped.Position - start, heardSinceStart))
                            await BargeInOrPauseAsync().ConfigureAwait(false);
                        if (outbound is { IsPaused: true })
                            quietSince = time.GetTimestamp();
                        await setup.Events.PublishAsync(
                            new CallerSpeechEndedEvent(_call.Id, stopped.Position, stopped.Position - (speechStarted ?? stopped.Position)),
                            cancellationToken).ConfigureAwait(false);
                        speechStarted = null;
                        pending.SpeechStopped();
                        // Commit on end of speech, not end of turn; the reducer then waits for that commit's final.
                        if (await stt.EndOfSpeechAsync(stopped.Position, cancellationToken).ConfigureAwait(false) is { } commitId)
                        {
                            turn.CommitRequested(commitId);
                            pending.Owed.Add(commitId);
                            reducer.Reduce(new TurnEvidence.CommitRequested(stopped.Position, commitId));
                        }
                        break;
                    case TurnEvidence.Transcript heard:
                        pending.Heard(heard.Text, hungUp: false);
                        if (!turn.Add(heard.Text))
                            continue; // speech already sent: dropped
                        await transcript.UpdatedAsync(turn, cancellationToken).ConfigureAwait(false);
                        if (speechStarted is not null && heard.Text.Text.Length > 0)
                            heardSinceStart = heard.Text.Text;
                        if (heard.Text.IsFinal)
                            latency.Committed();
                        // A commit's final while the caller is quiet starts a preemptive reply (D20 (b)); other words
                        // withdraw one prepared for different words.
                        preemptive.OnTurnText(
                            turn.MessageId,
                            turn.Text,
                            committed: heard.Text.IsFinal && speechStarted is null,
                            canStart: CanPrepare(),
                            spoken: turnSpeechFrom is { } from0 ? turnSpeechTo - from0 : TimeSpan.Zero);
                        break;
                }

                if (!pending.BargedIn && speechStarted is { } from && item is not TurnEvidence.SpeechStopped &&
                    BargesIn(bargeIn, outbound, speechEnd - from, heardSinceStart))
                    await BargeInOrPauseAsync().ConfigureAwait(false);
                decision = reducer.Reduce(item);
            }
            else if (reducer.DueIn is { } || ResumeDue() is { })
            {
                var reducerDue = reducer.DueIn;
                var resumeDue2 = ResumeDue();
                var resumesFirst = resumeDue2 is { } r && (reducerDue is not { } d || r < d);
                var dueIn = resumesFirst ? resumeDue2!.Value : reducerDue!.Value;
                var woke = await WaitForEvidenceAsync(evidence, dueIn, cancellationToken).ConfigureAwait(false);
                if (woke == Wake.Ended)
                    return;
                if (woke == Wake.Evidence || resumesFirst)
                    continue; // the resume is checked at the top
                decision = reducer.Tick();
            }
            else
            {
                if (!await evidence.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return;
                continue;
            }

            var overAgent = pending.Over || outbound is { IsPaused: true };
            if (decision == EndOfTurnDecision.Commit && !turn.IsEmpty && approvals.IsWaiting)
            {
                // A permission request waits for the caller: their words answer it and are not a turn, which would
                // interrupt the turn that waits. Speech they talked over stops, and that turn goes on.
                if (outbound is { IsPaused: true } || (overAgent && outbound is { IsSpeaking: true }))
                    await BargeInAsync(setup, outbound!, interruptTurn: false, cancellationToken).ConfigureAwait(false);
                if (await approvals.HearAsync(turn.Text, cancellationToken).ConfigureAwait(false))
                {
                    quietSince = null;
                    await transcript.CompletedAsync(turn, _closing).ConfigureAwait(false);
                    turn.Sent();
                    pending.NothingOwed();
                    LetGo();
                    pending.Over = false;
                    pending.Cut = false;
                    reducer.Reset();
                    continue;
                }
            }
            switch (decision)
            {
                case EndOfTurnDecision.Commit when !turn.IsEmpty && IsTurn(setup.Voice, turn.Text, overAgent, pending.Cut) &&
                                                   !IsOnlyHesitation(setup.Voice, turn.Text):
                    // From here on a hang-up breaks the send off, and the words are saved without a reply.
                    pending.Transcribed = false;
                    pending.Decided = new ChannelInput { Sender = setup.Caller, Text = turn.Text, MessageId = turn.MessageId };
                    // A real interruption: paused speech (or, pausing, speech still playing over the caller) is cut, and
                    // the heard text is stored before the turn goes.
                    if (outbound is { IsPaused: true } ||
                        (overAgent && bargeIn is { Enabled: true, ResumeAfterFalseInterruption: true } && outbound is { IsSpeaking: true }))
                        await BargeInAsync(setup, outbound!, interruptTurn: true, cancellationToken).ConfigureAwait(false);
                    quietSince = null;
                    await WaitForHooksAsync(hooks, cancellationToken).ConfigureAwait(false);
                    await WaitForReplacementsAsync(cancellationToken).ConfigureAwait(false);
                    await transcript.CompletedAsync(turn, _closing).ConfigureAwait(false);
                    pending.Transcribed = true;
                    // A preemptive reply to these words is kept for the turn to adopt; otherwise it is withdrawn.
                    var prepared = await preemptive.TakeForSendAsync(turn.Text, cancellationToken).ConfigureAwait(false);
                    var messageId = turn.MessageId;
                    // Noted before the send: the reply's turn can start before the send returns.
                    if (messageId is not null)
                        latency.Sent(messageId, prepared, preemptive.Attempts);
                    try
                    {
                        await SendTurnAsync(setup, pending.Decided, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        latency.Withdrawn();
                        throw;
                    }
                    pending.Decided = null;
                    turn.Sent();
                    pending.NothingOwed();
                    preemptive.Reset();
                    turnSpeechFrom = null;
                    pending.Over = false;
                    pending.Cut = false;
                    reducer.Reset();
                    break;
                case EndOfTurnDecision.Commit:
                case EndOfTurnDecision.Discard:
                    // Nothing to send, a backchannel or too few words said over the agent, only hesitation ("um"), or not
                    // a turn (noise, nothing transcribed). Paused speech resumes once the caller has been quiet long enough.
                    await transcript.CompletedAsync(turn, _closing).ConfigureAwait(false);
                    turn.Clear();
                    pending.NothingOwed();
                    LetGo();
                    pending.Over = false;
                    pending.Cut = false;
                    reducer.Reset();
                    break;
            }
        }
    }

    // Whether the caller's speech so far interrupts the agent's: speech while the agent speaks, at least MinSpeech long,
    // and with MinWords > 0 at least that many words in the latest transcript of it.
    private static bool BargesIn(VoiceBargeInSettings bargeIn, IOutboundSpeech? outbound, TimeSpan spoken, string? heard) =>
        bargeIn.Enabled &&
        outbound is { IsSpeaking: true } &&
        spoken >= bargeIn.MinSpeech &&
        (bargeIn.MinWords <= 0 || CountWords(heard) >= bargeIn.MinWords);

    // Whether the caller's committed text is a turn. Said over the agent's speech, a backchannel is not (with
    // IgnoreBackchannels), nor, with barge-in on and MinWords set, fewer words than MinWords unless the speech was already
    // cut for it.
    private static bool IsTurn(VoiceSettings voice, string text, bool overAgent, bool cut)
    {
        if (!overAgent)
            return true;
        if (voice.Turn.IgnoreBackchannels && HPD.Agent.Voice.Pipeline.Turns.Backchannels.IsBackchannel(text))
            return false;
        return cut || !voice.BargeIn.Enabled || voice.BargeIn.MinWords <= 0 || CountWords(text) >= voice.BargeIn.MinWords;
    }

    // Words that say something: hesitations ("um", "uh") do not count toward MinWords.
    private static int CountWords(string? text) => HPD.Agent.Voice.Pipeline.Turns.Fillers.CountContentWords(text);

    // A turn of nothing but hesitation ("Um,") is not sent, said over the agent or not: there is nothing to answer, and the
    // caller is still thinking. Off with IgnoreBackchannels.
    private static bool IsOnlyHesitation(VoiceSettings voice, string text) =>
        voice.Turn.IgnoreBackchannels && HPD.Agent.Voice.Pipeline.Turns.Fillers.IsOnlyFillers(text);

    // Cuts the agent's speech (paused or playing), cancels the turn producing it (unless an approval waits in it), and
    // has history keep what the caller heard: up to the pause point when paused. The replacement waits behind the turn, so
    // it runs on its own; the caller's next turn waits for it, and the session waits for it at the end of the call. False
    // when nothing was cut (an announcement, such as an approval prompt, is cut but is no message).
    private async Task<bool> BargeInAsync(
        VoiceCallSetup setup,
        IOutboundSpeech outbound,
        bool interruptTurn,
        CancellationToken cancellationToken)
    {
        var cut = await outbound.InterruptAsync(cancellationToken).ConfigureAwait(false);
        if (cut is null)
            return false;
        Interlocked.Increment(ref _interruptions);
        try
        {
            if (interruptTurn)
                await setup.Channel.InterruptAsync(
                    "barge-in-" + Guid.NewGuid().ToString("N"), threadExecutionId: null, reason: "barge-in", cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Call {CallId}: interrupting the agent's turn on barge-in failed.", _call.Id);
        }
        finally
        {
            // Also when the call ends here: the speech is cut already.
            lock (_replacements)
                _replacements.Add(ReplaceWithHeardAsync(setup.Channel, cut));
        }
        return true;
    }

    // A chat call ended, its speech cut. In this order, all within HangUpWait of the hang-up: the turns its caller asked for are
    // cancelled, history keeps what the caller heard of the replies, and then what the caller said last, without a reply. What
    // another client's turn on the thread holds up past the wait is still written after it: only the call stops waiting.
    private async Task KeepConversationAsync(VoiceCallSetup setup, Task hearing, SpeechCut? cut)
    {
        try
        {
            // From here on no turn is sent; a call that could not be heard sent none.
            await Task.WhenAny(_turnsSent.Task, hearing).WaitAsync(_closing).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Said below.
        }

        var sent = _turns.Unsettled();
        var cancelled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in sent.Where(static turn => turn is { Ended: false, Shared: false })
                     .Select(static turn => turn.ExecutionId).Append(_workflowTurn).OfType<string>().Distinct().ToList())
        {
            try
            {
                var result = await setup.Channel.InterruptAsync(
                    "hang-up-" + Guid.NewGuid().ToString("N"), turn, "call ended", _closing).ConfigureAwait(false);
                if (result.Disposition == AgentInputDisposition.Accepted)
                    cancelled.Add(turn);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Call {CallId}: interrupting the agent's turn on hang-up failed.", _call.Id);
            }
        }
        if (cut is not null)
        {
            lock (_replacements)
                _replacements.Add(ReplaceWithHeardAsync(setup.Channel, cut));
        }
        try
        {
            await WaitForReplacementsAsync(_closing).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Call {CallId}: the heard text was not stored within {Wait} of the hang-up; it is stored once the thread is free.",
                _call.Id, HangUpWait);
        }

        // Waited for last, so the agent stops at the hang-up, not when speech to text is done.
        IReadOnlyList<ChannelInput> last = [];
        try
        {
            if (await Task.WhenAny(_lastWords.Task, hearing).WaitAsync(_closing).ConfigureAwait(false) == _lastWords.Task ||
                _lastWords.Task.IsCompleted)
                last = await _lastWords.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Call {CallId}: hearing the caller did not stop within {Wait} of the hang-up; what they said last is not saved.",
                _call.Id, HangUpWait);
        }

        if (sent.Count == 0 && last.Count == 0)
            return;
        try
        {
            await SaveAllAsync(setup, sent, cancelled, last).WaitAsync(_closing).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Call {CallId}: what the caller said last was not saved within {Wait} of the hang-up; it is saved " +
                "later.", _call.Id, HangUpWait);
        }
    }

    // What the turns sent lost, then the last words, one after another, so they stay in order however long the thread is busy
    // or the store is slow; it goes on when the call stops waiting.
    private async Task SaveAllAsync(
        VoiceCallSetup setup, IReadOnlyList<SentTurn> sent, HashSet<string> cancelled, IReadOnlyList<ChannelInput> last)
    {
        var lost = await LostAsync(sent, cancelled).ConfigureAwait(false);
        // Not _closing, as in LostAsync.
        using var reading = new CancellationTokenSource(HangUpWait);
        if (await ThreadWasDeletedAsync(reading.Token).ConfigureAwait(false))
            return;
        foreach (var words in (ChannelInput[])[.. lost, .. last])
            await SaveAsync(setup, words).ConfigureAwait(false);
    }

    // Whether the application deleted the conversation during the call and nobody has gone on with it: saving words would bring
    // it back. The call recorded its start on the thread, so a thread without that is another than the call began on. What the
    // call and a turn that was still ending record after the deletion makes no conversation.
    private async Task<bool> ThreadWasDeletedAsync(CancellationToken cancellationToken)
    {
        if (_thread is not { } thread)
            return false;
        try
        {
            var events = await _feature.Context.Runtime.SessionStore.CollectThreadEventsAsync(thread, cancellationToken)
                .ConfigureAwait(false) ?? [];
            return !events.Any(evt =>
                evt is ThreadCreatedEvent or ThreadExecutionStartedEvent or UserMessageEvent ||
                evt is CallStartedEvent started && started.CallId == _call.Id);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "Call {CallId}: could not tell whether its thread was deleted; what the caller said last is saved.", _call.Id);
            return false;
        }
    }

    // Of the turns sent, those whose message was lost because the hang-up came first. The thread's events say so: a message
    // written once and removed since stays away, and one whose turn ended by itself without writing it was refused by a hook.
    private async Task<IReadOnlyList<ChannelInput>> LostAsync(IReadOnlyList<SentTurn> sent, HashSet<string> cancelled)
    {
        if (sent.Count == 0 || _thread is not { } thread)
            return [];
        var context = _feature.Context.Runtime;
        // Not _closing: another client's turn may have used that up, and what was sent still follows it.
        using var reading = new CancellationTokenSource(HangUpWait);
        try
        {
            // A cancelled turn can still refuse its message while it ends.
            while ((await context.Executions.GetActiveAsync(thread, reading.Token).ConfigureAwait(false)).ThreadExecutionId is { } running &&
                   cancelled.Contains(running))
            {
                if (_closing.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Call {CallId}: the turn cancelled at the hang-up did not end within {Wait}; if it had not saved what the caller " +
                        "said, that is not saved.", _call.Id, HangUpWait);
                    break;
                }
                await Task.Delay(TurnEndPoll, reading.Token).ConfigureAwait(false);
            }

            var history = await context.SessionStore.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, reading.Token).ConfigureAwait(false);
            // Every turn sent had its thread, so the application has deleted it since: what was said on it does not come back.
            if (history is null)
                return [];
            var saved = history.Messages.Select(static message => message.MessageId).ToHashSet(StringComparer.Ordinal);
            if (sent.All(turn => saved.Contains(turn.Input.MessageId)))
                return [];

            var events = await context.SessionStore.CollectThreadEventsAsync(thread, reading.Token).ConfigureAwait(false) ?? [];
            saved.UnionWith(events.OfType<UserMessageEvent>().Select(static written => written.MessageId));
            // A hook may have written the turn's message under another ID.
            var wrote = events.OfType<UserMessageEvent>().Select(static written => written.ThreadExecutionId)
                .ToHashSet(StringComparer.Ordinal);
            // Written before any input hook runs, as the call sent it: a turn that is not here never started.
            var ranAs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var started in events.OfType<ThreadExecutionStartedEvent>())
            {
                foreach (var answered in started.Inputs)
                {
                    if (answered.ClientInputId is { } sentAs)
                        ranAs[sentAs] = started.ThreadExecutionId;
                }
            }
            var outcomes = new Dictionary<string, ThreadExecutionOutcome>(StringComparer.Ordinal);
            foreach (var finished in events.OfType<ThreadExecutionFinishedEvent>())
                outcomes[finished.ThreadExecutionId] = finished.Outcome;
            return [.. sent.Where((turn, index) => !saved.Contains(turn.Input.MessageId) && IsLost(turn, index)).Select(static turn => turn.Input)];

            bool IsLost(SentTurn turn, int index)
            {
                if (turn.HeldBack ||
                    (turn.ExecutionId ?? ranAs.GetValueOrDefault(turn.ToSend.ClientInputId ?? "")) is not { } execution)
                    return true;
                if (wrote.Contains(execution))
                    return false;
                // Without an outcome it never started, and does not any more; one cancelled but still ending may yet refuse it.
                if (!outcomes.TryGetValue(execution, out var outcome))
                    return !cancelled.Contains(execution);
                // A turn cancelled earlier in the call, because the caller went on talking, stays as that left it.
                return outcome == ThreadExecutionOutcome.Cancelled && (cancelled.Contains(execution) || index == sent.Count - 1);
            }
        }
        catch (Exception exception)
        {
            // Without the events nothing tells a lost message from one a hook refused, so none is written.
            _logger.LogWarning(exception,
                "Call {CallId}: could not tell within {Wait} whether the turns sent last were saved; they are left as they are.",
                _call.Id, HangUpWait);
            return [];
        }
    }

    // Saves what the caller said as a message nobody answers, unless the thread has it: its turn wrote it.
    private async Task SaveAsync(VoiceCallSetup setup, ChannelInput words)
    {
        try
        {
            try
            {
                // Not as the turn was sent (SentTurn.ToSend): with that client input ID it would be refused as a repeat of the turn.
                await setup.Channel.AppendUserMessageAsync(words, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (_thread is not null)
            {
                // The call stopped waiting and closed its channel before the thread was free for these words.
                await _feature.Context.Runtime.AppendUserMessageAsync(
                    _thread.Value, words.ToUserMessage(), agentId: setup.AgentId, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: saving what the caller said last failed.", _call.Id);
        }
    }

    // Sends the caller's turn. A token cancelled before the turn is admitted withdraws it.
    private async Task SendTurnAsync(VoiceCallSetup setup, ChannelInput turn, CancellationToken cancellationToken)
    {
        if (setup.AgentId is null)
        {
            // Another binding, such as a workflow, keeps what it was sent in its own way.
            _workflowTurn = await setup.Channel.SendAsync(turn, cancellationToken).ConfigureAwait(false) switch
            {
                AgentAdmission.Started run => run.ThreadExecutionId,
                AgentAdmission.Interrupted run => run.ThreadExecutionId,
                _ => _workflowTurn
            };
        }
        else
        {
            var sent = _turns.Sending(turn);
            try
            {
                _turns.Admitted(sent, await setup.Channel.SendAsync(sent.ToSend, cancellationToken).ConfigureAwait(false));
            }
            catch
            {
                _turns.Withdrawn(sent);
                throw;
            }
        }
        Interlocked.Increment(ref _callerTurns);
    }

    // A realtime call keeps the heard text itself as its leg ends; the channel stays open for that, up to the wait.
    private async Task WaitForRealtimeHeardAsync(Task hearing)
    {
        try
        {
            await WaitBoundedAsync(hearing).ConfigureAwait(false);
        }
        catch
        {
            // Awaited again, and reported, after the channel closes.
        }
    }

    private async Task WaitBoundedAsync(Task task)
    {
        try
        {
            await task.WaitAsync(ReplacementWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Call {CallId}: the heard text was not stored within {Timeout} of the hang-up.", _call.Id, ReplacementWait);
        }
    }

    // The caller's turn waits for the heard text to be in history: the model should read what was heard, and a turn sent
    // first would cancel the replacement waiting for the thread (the channel's turns interrupt).
    private async Task WaitForReplacementsAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_replacements)
            pending = [.. _replacements.Where(static task => !task.IsCompleted)];
        if (pending.Length == 0)
            return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(ReplacementWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Call {CallId}: the heard text was not stored within {Timeout}; the caller's turn is sent anyway.",
                _call.Id, ReplacementWait);
        }
    }

    private static readonly TimeSpan ReplacementWait = TimeSpan.FromSeconds(5);

    // How long a hang-up waits for the conversation to be saved.
    private static readonly TimeSpan HangUpWait = TimeSpan.FromSeconds(5);

    // How much of HangUpWait speech to text gets to finish a sentence the hang-up cut.
    private static readonly TimeSpan LastWordsWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan TurnEndPoll = TimeSpan.FromMilliseconds(25);

    private bool ReplacementsPending()
    {
        lock (_replacements)
            return _replacements.Any(static task => !task.IsCompleted);
    }

    private async Task ReplaceWithHeardAsync(AgentChannel channel, SpeechCut cut)
    {
        try
        {
            await channel.ReplaceMessageAsync(cut.MessageId, cut.Heard, "heard").ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: replacing message {MessageId} with the heard text failed.",
                _call.Id, cut.MessageId);
        }
    }

    // A chat call with no speech-to-text leg is not heard: said once in the log and on the thread, and the call goes on.
    private async Task ReportNotHeardAsync(VoiceCallSetup setup, CancellationToken cancellationToken)
    {
        const string message =
            "The call is not heard: the answering agent has no speech-to-text client. Set Clients.SpeechToText (for " +
            "example WithOpenAISpeechToText or WithElevenLabsSpeechToText), or run the agent on the realtime transport.";
        _logger.LogWarning("Call {CallId}: agent {AgentId}: {Message}", _call.Id, setup.AgentId, message);
        try
        {
            await setup.Events.PublishAsync(
                new UserAudioTranscriptFailedEvent(
                    "msg-" + Guid.NewGuid().ToString("N"),
                    message,
                    Error: new ProviderErrorInfo { Code = "stt.not_configured", Message = message }),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(exception, "Call {CallId}: recording that the call is not heard failed.", _call.Id);
        }
    }

    // A call that fails says why on the thread, not only in the log: a client that did not resolve gives its diagnostic.
    private async Task ReportFailedAsync(IVoiceEventSink events, Exception exception)
    {
        var failed = exception switch
        {
            global::HPD.Agent.Providers.ClientSetupException setup => new CallFailedEvent(
                _call.Id,
                SpeechFailures.Framework(
                    setup.Diagnostic.Code,
                    setup.Diagnostic.Guidance is { Length: > 0 } guidance
                        ? $"{setup.Diagnostic.Message} {guidance}"
                        : setup.Diagnostic.Message),
                setup.Diagnostic.Family),
            AgentRunConfigurationException configuration => new CallFailedEvent(
                _call.Id, SpeechFailures.Framework(configuration.Code, configuration.Message)),
            global::HPD.Agent.Voice.Pipeline.Outbound.SpeechAudioFormatException format => new CallFailedEvent(
                _call.Id,
                SpeechFailures.Describe(format, handler: null, SpeechFailures.FormatUnplayable),
                global::HPD.Agent.Providers.ProviderClientFamily.TextToSpeech),
            // A provider refused while the call was set up (a realtime session that would not open, for example):
            // the generic HTTP classification keeps its status, category and message.
            _ => new CallFailedEvent(_call.Id, ProviderErrorInfo.FromException(exception, "call.failed"))
        };
        try
        {
            await events.PublishAsync(failed, _feature.Stopping).ConfigureAwait(false);
        }
        catch (Exception publishing)
        {
            _logger.LogDebug(publishing, "Call {CallId}: recording that the call failed failed.", _call.Id);
        }
    }

    // Provider sessions the call ends without: a client must not be released while one of them still uses it.
    private readonly List<Task> _stillClosing = [];

    private void StillClosing(string provider, Task closing)
    {
        _logger.LogWarning(
            "Call {CallId}: the session of provider {Provider} did not close in time; the call ends without it, and it closes in the " +
            "background.", _call.Id, provider);
        lock (_stillClosing)
            _stillClosing.Add(closing);
    }

    private async Task ReleaseAfterAsync(AgentClientSet? clients, Task[] closing)
    {
        await Task.WhenAll(closing).ConfigureAwait(false);
        if (clients is not null)
            await ReleaseAsync(clients).ConfigureAwait(false);
    }

    private async Task ReleaseAsync(AgentClientSet clients)
    {
        try
        {
            await clients.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Releasing the clients of call {CallId} failed.", _call.Id);
        }
    }

    private enum Wake
    {
        Evidence,
        Due,
        Ended
    }

    // Waits for evidence or for the reducer's next timed check, on the feature's clock.
    private async Task<Wake> WaitForEvidenceAsync(
        Pipe.ChannelReader<TurnEvidence> evidence,
        TimeSpan dueIn,
        CancellationToken cancellationToken)
    {
        if (dueIn <= TimeSpan.Zero)
            return Wake.Due;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var read = evidence.WaitToReadAsync(wait.Token).AsTask();
        var delay = Task.Delay(dueIn, _feature.TimeProvider, wait.Token);
        var first = await Task.WhenAny(read, delay).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (first != read)
            return Wake.Due;
        return await read.ConfigureAwait(false) ? Wake.Evidence : Wake.Ended;
    }

    // A turn that ends while the start hooks run waits for them, up to the time limit.
    private async Task WaitForHooksAsync(Task hooks, CancellationToken cancellationToken)
    {
        try
        {
            await hooks.WaitAsync(_feature.Options.CallStartedTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Call {CallId}: the call-started hooks took longer than {Timeout}; the caller's turn is sent anyway.",
                _call.Id, _feature.Options.CallStartedTimeout);
        }
    }

    private async Task CloseAsync(AgentChannel channel)
    {
        try
        {
            // Nobody hears the rest of a turn once the call is gone.
            await channel.CloseAsync("call ended", TimeSpan.Zero).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Closing the channel of call {CallId} failed.", _call.Id);
        }
    }

    private async Task<SpeechCut?> CutQuietlyAsync(IOutboundSpeech outbound)
    {
        try
        {
            return await outbound.InterruptAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Stopping the speech of call {CallId} failed.", _call.Id);
            return null;
        }
    }

    private async Task QuietlyAsync(Task task, string part)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
            // The channel closed under a reader or a send.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The {Part} of call {CallId} failed.", part, _call.Id);
        }
    }

    /// <summary>The other party: who called in, or who was called. A party with no identity gets a channel per call.</summary>
    internal static ChannelParticipant CallerOf(Call call)
    {
        var party = call.Direction == CallDirection.Outbound ? call.To : call.From;
        var id = party?.Number ?? party?.Uri ?? party?.UserId;
        return new ChannelParticipant(id ?? "anonymous:" + call.Id, party?.DisplayName);
    }

    internal static CallEndReason ReasonOf(Call call) => call.End switch
    {
        CallEnd.Transferred => CallEndReason.Transferred,
        CallEnd.HostStopped => CallEndReason.Shutdown,
        CallEnd.Failed or CallEnd.HandlerFaulted => CallEndReason.Failed,
        _ => CallEndReason.HungUp
    };

    /// <summary>Publishes on the call's conversation thread through the feature context.</summary>
    private sealed class ThreadEventSink(AgentRuntimeFeatureContext context, ThreadKey thread) : IVoiceEventSink
    {
        public async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default) =>
            await context.PublishAsync(thread, evt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A part the session owns elsewhere, read as <c>.Value</c> like <see cref="Owned{T}"/>.</summary>
    private readonly struct Borrowed<T>(T value)
    {
        public T Value { get; } = value;
    }

    /// <summary>Disposes a pipeline part with the session's <c>await using</c>, logging nothing.</summary>
    private sealed class Owned<T>(T value) : IAsyncDisposable where T : IAsyncDisposable
    {
        public T Value { get; } = value;

        public ValueTask DisposeAsync() => Value.DisposeAsync();
    }
}
