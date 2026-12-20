using System.Runtime.InteropServices;
using HPD.Agent.Channels;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Realtime;

/// <summary>
/// A call on a realtime model (tracker item 9). It owns the call's <see cref="RealtimeCallSession"/>: it adds the session
/// to the channel, so every realtime turn of the call runs on it, streams the caller's audio into it, and closes it when
/// the call ends. It plays the model's speech (<see cref="AssistantAudioDeltaEvent"/>) live on the call.
/// </summary>
/// <remarks>
/// <para>
/// The provider's turn detection is off (contract GAP-11): the leg owns turn-taking, and the model speaks only when a
/// turn asks it to. The caller's turn ends when the end-of-turn reducer commits, on evidence or, once the caller's audio
/// is quiet, on the reducer's own clock (<see cref="IEndOfTurnReducer.DueIn"/>): the leg commits the session's input
/// audio as a new user message and sends the turn to the channel with that message ID. The provider's transcript of the
/// audio becomes the message's text (the core <c>UserAudioTranscript*</c> events, the text so far as it streams).
/// </para>
/// <para>
/// While a permission request waits for the caller (<see cref="VoiceCallSetup.TurnsHeld"/>), a caller's turn is an answer,
/// not a turn: the leg commits it as an answer (<see cref="RealtimeCallSession.CommitAnswerAsync"/>), so the model does not
/// reply to it, waits up to the answer wait for the provider's transcript of it (published as the caller's transcript, as
/// on a chat call, with no stored message), and hands the text to <see cref="VoiceCallSetup.HearAnswer"/>; no transcript
/// in time is an unclear answer. Before the answer is given, the answer's item is removed from the model's conversation.
/// When the request closed elsewhere first, the committed speech is sent as an ordinary turn instead, and kept.
/// </para>
/// <para>
/// The agent's speech has the same live transcript as on a chat call (<see cref="SpeechOutputProgressEvent"/>), from
/// the model's transcript of its own audio.
/// </para>
/// <para>
/// Barge-in: caller speech over the agent's speech, for <see cref="VoiceBargeInSettings.MinSpeech"/>, pauses the agent's
/// speech at the point heard (<see cref="VoiceBargeInSettings.ResumeAfterFalseInterruption"/>). A turn the reducer then
/// commits is a real interruption: the speech is cut (the call's outbound audio cleared, the rest of that message's audio
/// dropped), the turn producing it cancelled (<c>AgentChannel.InterruptAsync</c>), and the message replaced with the text
/// the caller heard, before the caller's turn is sent. With no turn and <see cref="VoiceBargeInSettings.FalseInterruptionTimeout"/>
/// of quiet, the speech resumes from the pause point. With <see cref="VoiceBargeInSettings.ResumeAfterFalseInterruption"/>
/// off, the speech is cut at once. The caller's words are not known here (the audio is the turn), so
/// <see cref="VoiceBargeInSettings.MinWords"/> and backchannels do not apply. The
/// realtime client abstraction (Microsoft.Extensions.AI 11.1 <c>IRealtimeClientSession</c>) cannot:
/// </para>
/// <list type="bullet">
/// <item>cancel the running response (OpenAI <c>response.cancel</c>): it runs to its end, and the next turn waits for it
/// before asking for another;</item>
/// <item>truncate the model's item at the playback position (OpenAI <c>conversation.item.truncate</c>): the model's own
/// context keeps the whole reply, while the thread keeps what the caller heard;</item>
/// <item>clear the input buffer after a discarded turn (OpenAI <c>input_audio_buffer.clear</c>): a cough stays in the
/// buffer and goes with the next turn's audio.</item>
/// </list>
/// </remarks>
internal sealed class RealtimeCallLeg : IRealtimeCallLeg
{
    private const int EvidenceFrames = 100;

    private readonly ITurnEvidenceSource? _evidence;
    private readonly IEndOfTurnReducer? _reducer;
    private readonly ISpeechPlayer? _player;
    private readonly ISpeechSynthesizer? _textSpeech;
    private readonly int _sampleRate;
    private readonly bool _ownsEvidence;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan>? _playbackClock;

    /// <summary>How long a caller's turn waits for the heard text of the speech it cut to be stored.</summary>
    internal static readonly TimeSpan ReplacementWait = TimeSpan.FromSeconds(5);

    /// <summary>How long a caller's answer to a permission request waits for its transcript before it is unclear.</summary>
    internal static readonly TimeSpan DefaultAnswerWait = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _answerWait;

    /// <param name="evidence">Voice activity and end-of-turn evidence from the caller's audio; without it no turn is sent.</param>
    /// <param name="reducer">Decides when the caller's turn ended; without it no turn is sent.</param>
    /// <param name="player">Plays the model's speech; null plays it on the call through <c>Call.Audio.PlayAsync</c>.</param>
    /// <param name="logger">Logs.</param>
    /// <param name="sampleRate">The rate of the realtime session's audio in and out.</param>
    /// <param name="ownsEvidence">Whether disposing the leg disposes <paramref name="evidence"/>.</param>
    /// <param name="timeProvider">The clock of the false-interruption timeout; the system's by default.</param>
    /// <param name="textSpeech">
    /// The agent's text to speech, for text the model does not speak (<c>SayAsync</c>: a greeting) and for announcements;
    /// null leaves such text unspoken. Owned: disposed with the call's speech.
    /// </param>
    /// <param name="playbackClock">
    /// How much audio the call has played in all, for the live transcript of the agent's speech; the call's
    /// (<c>Call.Audio.Playback.Played</c>) by default.
    /// </param>
    /// <param name="answerWait">
    /// How long a caller's answer to a permission request waits for its transcript; <see cref="DefaultAnswerWait"/> by
    /// default. Timed on <paramref name="timeProvider"/>.
    /// </param>
    public RealtimeCallLeg(
        ITurnEvidenceSource? evidence,
        IEndOfTurnReducer? reducer,
        ISpeechPlayer? player = null,
        ILogger? logger = null,
        int sampleRate = RealtimeCallSession.DefaultSampleRate,
        bool ownsEvidence = false,
        TimeProvider? timeProvider = null,
        ISpeechSynthesizer? textSpeech = null,
        Func<TimeSpan>? playbackClock = null,
        TimeSpan? answerWait = null)
    {
        _answerWait = answerWait ?? DefaultAnswerWait;
        _playbackClock = playbackClock;
        _textSpeech = textSpeech;
        _time = timeProvider ?? TimeProvider.System;
        _ownsEvidence = ownsEvidence;
        _evidence = evidence;
        _reducer = reducer;
        _player = player;
        _sampleRate = sampleRate;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>What the caller heard; added to the channel while the leg runs.</summary>
    internal RealtimePlaybackTracker Tracker { get; } = new();

    /// <summary>Turns the leg sent to the channel.</summary>
    internal int CallerTurns => Volatile.Read(ref _callerTurns);

    /// <summary>Times the caller cut the agent's speech short.</summary>
    internal int Interruptions => Volatile.Read(ref _interruptions);

    private int _callerTurns;
    private int _interruptions;

    public async Task RunAsync(
        VoiceCallSetup call,
        Pipe.ChannelReader<InboundAudioFrame> audio,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(audio);
        // D6: only a resolved realtime transport puts a call on the realtime model, never a configured realtime client.
        if (call.Transport != AgentModelTransportMode.Realtime)
            throw new InvalidOperationException(
                $"Call {call.Call.Id}: the realtime leg runs only when the answering agent's transport resolves to " +
                $"Realtime; it resolved to {call.Transport}.");
        if (_evidence is null || _reducer is null)
            _logger.LogWarning(
                "Call {CallId}: the realtime leg has no end-of-turn detection, so the caller's turns are never sent.",
                call.Call.Id);

        // The leg publishes the caller's transcripts as they arrive, also while a turn waits on a permission request.
        await using var session = new RealtimeCallSession(_sampleRate) { PublishesCallerTranscripts = true };
        using var sessionCapability = call.Channel.AddCapability(session);
        // A call on a realtime model has no outbound speech of its own, so this tracker is the call's.
        using var trackerCapability = call.Channel.Context.GetCapability<IPlaybackTracker>() is null
            ? call.Channel.AddCapability<IPlaybackTracker>(Tracker)
            : null;
        if (trackerCapability is null)
            _logger.LogWarning(
                "Call {CallId}: the channel already has a playback tracker; the realtime leg's is not added. A realtime " +
                "call should have no outbound speech.", call.Call.Id);
        await using var output = new RealtimeSpeechOutput(
            call, _player ?? call.Player ?? new CallAudioPlayer(call.Call), Tracker, _logger,
            () =>
            {
                Interlocked.Increment(ref _interruptions);
                call.Interrupted?.Invoke();
            },
            _textSpeech,
            _playbackClock ?? (() => call.Call.Audio.Playback.Played));
        if (output.SpeaksText)
            call.AnnouncerReady?.Invoke(output);

        // Read the channel's output before any turn runs, so no reply's audio is missed.
        var outputs = call.Channel.ReadOutputAsync(ThreadSetReadStart.Live, cancellationToken);
        call.ReadingOutput?.Invoke();
        var evidenceAudio = _evidence is null || _reducer is null
            ? null
            : Pipe.Channel.CreateBounded<InboundAudioFrame>(new Pipe.BoundedChannelOptions(EvidenceFrames)
            {
                FullMode = Pipe.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });

        // The caller's answers to permission requests, heard one at a time in the order they were said.
        var answers = Pipe.Channel.CreateUnbounded<RealtimeCallAnswer>(new Pipe.UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        List<Task> parts =
        [
            StreamAsync(call, session, audio, evidenceAudio?.Writer, cancellationToken),
            output.RunAsync(outputs, cancellationToken),
            CallerTranscriptsAsync(call, session, cancellationToken)
        ];
        if (evidenceAudio is not null)
        {
            parts.Add(TurnsAsync(call, session, output, evidenceAudio.Reader, answers.Writer, cancellationToken));
            parts.Add(AnswersAsync(call, output, answers.Reader, cancellationToken));
        }

        try
        {
            await Task.WhenAll(parts).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The call ended.
        }
    }

    public ValueTask DisposeAsync() =>
        _ownsEvidence && _evidence is not null ? _evidence.DisposeAsync() : ValueTask.CompletedTask;

    // Streams the caller's audio into the session in order, as mono PCM16 at the session's rate, and hands each frame to
    // the turn evidence.
    private async Task StreamAsync(
        VoiceCallSetup call,
        RealtimeCallSession session,
        Pipe.ChannelReader<InboundAudioFrame> audio,
        Pipe.ChannelWriter<InboundAudioFrame>? evidence,
        CancellationToken cancellationToken)
    {
        var converter = new MonoPcmConverter(_sampleRate);
        try
        {
            await foreach (var frame in audio.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var pcm = converter.Convert(frame);
                if (pcm.Length > 0)
                    await session.AppendAudioAsync(pcm, cancellationToken).ConfigureAwait(false);
                // The pump's buffer is valid only until the next read, and the evidence reads later: it gets a copy.
                evidence?.TryWrite(frame with { Pcm = frame.Pcm.ToArray() });
            }
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            // The session closed with the call.
        }
        finally
        {
            evidence?.TryComplete();
        }

        _logger.LogDebug("Call {CallId}: the caller's audio ended.", call.Call.Id);
    }

    // The caller's speech activity, barge-in, and the turns the reducer commits.
    private async Task TurnsAsync(
        VoiceCallSetup call,
        RealtimeCallSession session,
        RealtimeSpeechOutput output,
        Pipe.ChannelReader<InboundAudioFrame> audio,
        Pipe.ChannelWriter<RealtimeCallAnswer> answers,
        CancellationToken cancellationToken)
    {
        var reducer = _reducer!;
        var bargeIn = call.Voice.BargeIn;
        TimeSpan? speechStarted = null;
        var interrupted = false;
        long? quietSince = null;
        var evidence = _evidence!.ReadAsync(audio, cancellationToken).GetAsyncEnumerator(cancellationToken);
        // The next item is read while waiting for the false-interruption timeout, so the read stays pending across turns.
        var next = evidence.MoveNextAsync().AsTask();
        try
        {
            await TurnLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            answers.TryComplete();
            // An enumerator is disposed only once its pending read ends, which the call's end makes it do.
            if (next.IsCompleted || cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await next.ConfigureAwait(false);
                }
                catch
                {
                    // Ending with the call.
                }
                await evidence.DisposeAsync().ConfigureAwait(false);
            }
        }

        async Task TurnLoopAsync()
        {
            while (true)
            {
                // Paused speech resumes after the timeout of quiet with no turn: a false interruption.
                TimeSpan? resumeDue = quietSince is { } since && output.IsPaused && speechStarted is null
                    ? bargeIn.FalseInterruptionTimeout - _time.GetElapsedTime(since)
                    : null;
                if (resumeDue <= TimeSpan.Zero)
                {
                    quietSince = null;
                    await output.ResumeAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // The reducer decides on time as well as on evidence: a turn ends after a silence, and the evidence stops
                // once the caller's audio goes quiet. While nothing arrives, the reducer is asked again when it is due.
                var reducerDue = reducer.DueIn;
                if (!next.IsCompleted && (resumeDue is not null || reducerDue is not null))
                {
                    var resumesFirst = resumeDue is { } r && (reducerDue is not { } d || r < d);
                    var due = resumesFirst ? resumeDue!.Value : reducerDue!.Value;
                    if (due > TimeSpan.Zero)
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var delay = Task.Delay(due, _time, wait.Token);
                        var first = await Task.WhenAny(next, delay).ConfigureAwait(false);
                        await wait.CancelAsync().ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (first == next)
                            continue; // the evidence goes first
                    }
                    if (resumesFirst)
                        continue; // the resume is checked at the top
                    await DecideAsync(reducer.Tick()).ConfigureAwait(false);
                    continue;
                }

                if (!await next.ConfigureAwait(false))
                    break;
                var item = evidence.Current;
                next = evidence.MoveNextAsync().AsTask();
                switch (item)
                {
                    case TurnEvidence.SpeechStarted started:
                        speechStarted = started.Position;
                        interrupted = false;
                        quietSince = null;
                        await call.Events.PublishAsync(new CallerSpeechStartedEvent(call.Call.Id, started.Position), cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case TurnEvidence.SpeechStopped stopped:
                        await call.Events.PublishAsync(
                            new CallerSpeechEndedEvent(call.Call.Id, stopped.Position, stopped.Position - (speechStarted ?? stopped.Position)),
                            cancellationToken).ConfigureAwait(false);
                        break;
                }

                // Speech long enough over the agent's speech pauses it, or cuts it; not while the caller's turns are held
                // (an approval waits for its answer), which would cancel the turn that waits.
                if (bargeIn.Enabled && !interrupted && !call.TurnsHeld() && speechStarted is { } start &&
                    item.Position - start >= bargeIn.MinSpeech && output.IsSpeaking)
                {
                    interrupted = true;
                    if (bargeIn.ResumeAfterFalseInterruption)
                        await output.PauseAsync(cancellationToken).ConfigureAwait(false);
                    else
                        await CutAsync(output, cancellationToken).ConfigureAwait(false);
                }

                if (item is TurnEvidence.SpeechStopped)
                {
                    speechStarted = null;
                    if (output.IsPaused)
                        quietSince = _time.GetTimestamp();
                }

                await DecideAsync(reducer.Reduce(item)).ConfigureAwait(false);
            }
        }

        async Task DecideAsync(EndOfTurnDecision decision)
        {
            switch (decision)
            {
                case EndOfTurnDecision.Commit when call.TurnsHeld() && call.HearAnswer is null:
                    // An approval waits and nothing hears answers: the caller's speech is not a turn (it would cancel
                    // the turn that waits). It stays in the provider's input buffer, as after a discarded turn.
                    reducer.Reset();
                    break;
                case EndOfTurnDecision.Commit when call.TurnsHeld():
                    // An approval waits for its answer: the caller's speech answers it and is not a turn (it would cancel
                    // the turn that waits). It is committed as an answer, so the model does not reply, and the prompt
                    // the caller spoke over stops.
                    quietSince = null;
                    if (output.SpeaksText)
                        await output.StopAnnouncementsAsync(cancellationToken).ConfigureAwait(false);
                    var answer = await session.CommitAnswerAsync("msg-" + Guid.NewGuid().ToString("N"), cancellationToken)
                        .ConfigureAwait(false);
                    answers.TryWrite(answer);
                    reducer.Reset();
                    break;
                case EndOfTurnDecision.Commit:
                    // A turn while paused is a real interruption: the speech is cut and the heard text stored first.
                    quietSince = null;
                    if (output.IsPaused)
                        await CutAsync(output, cancellationToken).ConfigureAwait(false);
                    await output.WaitForReplacementsAsync(ReplacementWait, cancellationToken).ConfigureAwait(false);
                    var messageId = "msg-" + Guid.NewGuid().ToString("N");
                    await session.CommitTurnAsync(messageId, cancellationToken).ConfigureAwait(false);
                    // The audio is the turn: the message has no text until the provider's transcript of it arrives,
                    // during the turn that answers it (the core UserAudioTranscript* events).
                    await call.Channel.SendAsync(
                        new ChannelInput { Sender = call.Caller, Text = string.Empty, MessageId = messageId },
                        cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _callerTurns);
                    call.CallerTurnSent?.Invoke();
                    reducer.Reset();
                    break;
                case EndOfTurnDecision.Discard:
                    // The audio stays in the provider's input buffer: the realtime abstraction cannot clear it. Paused
                    // speech resumes once the caller has been quiet long enough.
                    reducer.Reset();
                    break;
            }
        }
    }

    // Publishes the caller's transcripts of the call's turns as the session hears them, under each turn's user message: the
    // text so far, then the whole text, as on a chat call. The turn makes the final text its message's text.
    private static async Task CallerTranscriptsAsync(
        VoiceCallSetup call,
        RealtimeCallSession session,
        CancellationToken cancellationToken)
    {
        await foreach (var heard in session.ReadCallerTranscriptsAsync(cancellationToken).ConfigureAwait(false))
        {
            AgentEvent evt = heard.IsFinal
                ? new UserAudioTranscriptCompletedEvent(heard.Text, heard.MessageId, heard.ItemId, heard.ContentIndex)
                : new UserAudioTranscriptDeltaEvent(heard.Text, heard.MessageId, heard.ItemId, heard.ContentIndex);
            await call.Events.PublishAsync(evt, cancellationToken).ConfigureAwait(false);
        }
    }

    // Hears the caller's answers to permission requests, in order, until the call ends.
    private async Task AnswersAsync(
        VoiceCallSetup call,
        RealtimeSpeechOutput output,
        Pipe.ChannelReader<RealtimeCallAnswer> answers,
        CancellationToken cancellationToken)
    {
        await foreach (var answer in answers.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await HearAnswerAsync(call, output, answer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (exception is ObjectDisposedException && cancellationToken.IsCancellationRequested)
                    return;
                _logger.LogWarning(exception, "Call {CallId}: hearing the caller's answer to a permission request failed.", call.Call.Id);
            }
        }
    }

    // One answer: its transcript (published as the caller's, with no stored message), then the request that waits hears
    // it, its item leaving the model's conversation first; or, the request closed elsewhere, it goes as an ordinary turn.
    private async Task HearAnswerAsync(
        VoiceCallSetup call,
        RealtimeSpeechOutput output,
        RealtimeCallAnswer answer,
        CancellationToken cancellationToken)
    {
        string? final = null;
        string? published = null;
        using (var timeout = new CancellationTokenSource(_answerWait, _time))
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            try
            {
                await foreach (var heard in answer.ReadTranscriptAsync(wait.Token).ConfigureAwait(false))
                {
                    if (heard.IsFinal)
                    {
                        final = heard.Text;
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(heard.Text) || string.Equals(heard.Text, published, StringComparison.Ordinal))
                        continue;
                    published = heard.Text;
                    await call.Events.PublishAsync(new UserAudioTranscriptDeltaEvent(heard.Text, answer.MessageId), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(
                    "Call {CallId}: no transcript of the caller's answer within {Wait}; it is unclear.", call.Call.Id, _answerWait);
            }
        }

        // Nothing heard (no transcript in time, or transcription failed) is an unclear answer.
        var text = final?.Trim() ?? string.Empty;
        var answered = await call.HearAnswer!(
                text,
                async () => await answer.DeleteAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken)
            .ConfigureAwait(false);
        if (answered)
        {
            if (text.Length > 0)
                await call.Events.PublishAsync(new UserAudioTranscriptCompletedEvent(text, answer.MessageId), cancellationToken)
                    .ConfigureAwait(false);
            return;
        }

        // The request closed elsewhere first (an operator answered): the speech is already committed, so it is a turn,
        // and the model replies to it. Its transcript becomes the message's text, as for any turn.
        answer.ContinueAsTurn();
        await output.WaitForReplacementsAsync(ReplacementWait, cancellationToken).ConfigureAwait(false);
        await call.Channel.SendAsync(
            new ChannelInput { Sender = call.Caller, Text = string.Empty, MessageId = answer.MessageId },
            cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _callerTurns);
        call.CallerTurnSent?.Invoke();
    }

    // Cuts the speech: the output clears it, cancels the turn producing it, and has history keep what was heard.
    private static async Task CutAsync(RealtimeSpeechOutput output, CancellationToken cancellationToken) =>
        await output.BargeInAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Turns inbound frames into mono PCM16 at one rate.</summary>
    private sealed class MonoPcmConverter(int sampleRate)
    {
        private AudioResampler? _resampler;
        private short[] _mono = [];
        private short[] _resampled = [];

        public ReadOnlyMemory<byte> Convert(InboundAudioFrame frame)
        {
            var samples = MemoryMarshal.Cast<byte, short>(frame.Pcm.Span);
            var channels = Math.Max(frame.Format.ChannelCount, 1);
            var count = samples.Length / channels;
            if (_mono.Length < count)
                _mono = new short[count];
            for (var i = 0; i < count; i++)
            {
                if (channels == 1)
                {
                    _mono[i] = samples[i];
                    continue;
                }
                var sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += samples[i * channels + c];
                _mono[i] = (short)(sum / channels);
            }

            var input = _mono.AsSpan(0, count);
            if (frame.Format.SampleRate == sampleRate)
                return MemoryMarshal.AsBytes(input).ToArray();

            if (_resampler is null || _resampler.InputSampleRate != frame.Format.SampleRate)
                _resampler = new AudioResampler(frame.Format.SampleRate, sampleRate, 1);
            var max = _resampler.GetMaxOutputLength(count);
            if (_resampled.Length < max)
                _resampled = new short[max];
            var written = _resampler.Process(input, _resampled);
            return MemoryMarshal.AsBytes(_resampled.AsSpan(0, written)).ToArray();
        }
    }
}
