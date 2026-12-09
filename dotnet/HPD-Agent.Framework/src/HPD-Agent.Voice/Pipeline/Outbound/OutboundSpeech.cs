#pragma warning disable MEAI001 // Microsoft.Extensions.AI text-to-speech contracts are experimental.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using HPD.Agent.Channels;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>
/// Speaks the conversation on the call (tracker item 5): each assistant message of the channel's conversation turns is
/// cut into pieces, synthesized and played, one message at a time in the order the messages started, with what the
/// caller heard kept per message (decision D14 (c)).
/// </summary>
/// <remarks>
/// <para>
/// Spoken: the text cases of <see cref="ChannelOutput"/> (<see cref="ChannelOutput.TextStarted"/>,
/// <see cref="ChannelOutput.TextDelta"/>, <see cref="ChannelOutput.TextCompleted"/>), which come only from conversation
/// turns: the answering agent's replies and the core <c>SayAsync</c>. A subagent's or a workflow node's text arrives as
/// <see cref="ChannelOutput.Other"/> and is not spoken; nor is output read back from history. A message whose text
/// arrives only whole (<see cref="ChannelOutput.TextCompleted"/> with no deltas) is spoken whole.
/// </para>
/// <para>
/// <see cref="ChannelOutput.TextReplaced"/> changes the text of a message not yet all spoken: the pieces not yet handed
/// to synthesis are cut again from the new text when it keeps the text already spoken, and dropped when it does not.
/// A replacement of a message already spoken, or never seen, is ignored.
/// </para>
/// <para>
/// Events: <see cref="SpeechOutputStartedEvent"/> at a message's first audio; <see cref="SpeechOutputProgressEvent"/>
/// with the text heard so far each time it grows while the message plays (checked every
/// <see cref="OutboundSpeechOptions.ProgressInterval"/>; only with a playback clock), and once more with the whole text
/// when it plays to the end (decision D20 (a): the call's live transcript follows the audio), with
/// <see cref="SpeechOutputPausedEvent"/> and <see cref="SpeechOutputResumedEvent"/> around a pause; then one of
/// <see cref="SpeechOutputCompletedEvent"/>, <see cref="SpeechOutputInterruptedEvent"/> or
/// <see cref="SpeechOutputFailedEvent"/>. A message that never played has no Started and no Interrupted; it may still
/// have Failed. With a reply-audio recorder (<see cref="VoiceRecordingConfig.ReplyAudio"/>) each message's played audio is
/// kept and announced with <see cref="SpeechOutputArtifactCapturedEvent"/>.
/// </para>
/// <para>
/// Barge-in policy (minimum speech or words, when to pause and resume, replacing the message with the heard text) is not
/// decided here: <see cref="PauseAsync"/> holds the speech at the point heard, <see cref="ResumeAsync"/> goes on from it,
/// and <see cref="InterruptAsync"/> cuts the speech and says what was heard. While paused, synthesis goes on and its audio
/// is kept, no progress is published, and what was heard stays at the pause point;
/// <see cref="SpeechOutputPausedEvent"/> and <see cref="SpeechOutputResumedEvent"/> mark it.
/// </para>
/// </remarks>
internal sealed class OutboundSpeech : IOutboundSpeech
{
    private readonly string? _callId;
    private readonly IVoiceEventSink _events;
    private readonly VoiceOutputConfig _output;
    private readonly ISpeechSynthesizer _synthesizer;
    private readonly ISpeechPlayer _player;
    private readonly Func<TimeSpan>? _clock;
    private readonly OutboundSpeechOptions _options;
    private readonly ILogger _logger;
    private readonly OutboundPlaybackTracker _tracker;
    private readonly Recording.ReplyAudioRecorder? _replyAudio;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _publish = new(1, 1);
    private readonly Pipe.Channel<Utterance> _queue =
        Pipe.Channel.CreateUnbounded<Utterance>(new Pipe.UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<string, Utterance> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Task _progress;
    private readonly List<Utterance> _queuedList = [];
    private Utterance? _playing;
    // The last message whose playback ended: an interrupt with nothing playing takes its cut when nobody has.
    private Utterance? _finished;
    private Utterance? _paused;
    private bool _isPaused;
    private int _disposed;

    /// <param name="callId">The call, for the events; null outside a call.</param>
    /// <param name="events">Where the events go.</param>
    /// <param name="output">How reply text is cut.</param>
    /// <param name="synthesizer">The call's text-to-speech; owned and disposed with this.</param>
    /// <param name="player">Plays on the call.</param>
    /// <param name="clock">
    /// How much audio the call has played in all (<c>AudioCall.Playback.Played</c>): gives progress events and live heard
    /// text while a message plays. Without it both are known only when a message's playback ends.
    /// </param>
    /// <param name="options">Timing.</param>
    /// <param name="logger">Logs failures.</param>
    /// <param name="replyAudio">Keeps each message's played audio; null keeps none.</param>
    public OutboundSpeech(
        string? callId,
        IVoiceEventSink events,
        VoiceOutputConfig output,
        ISpeechSynthesizer synthesizer,
        ISpeechPlayer player,
        Func<TimeSpan>? clock = null,
        OutboundSpeechOptions? options = null,
        ILogger? logger = null,
        Recording.ReplyAudioRecorder? replyAudio = null)
    {
        _replyAudio = replyAudio;
        _callId = callId;
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _synthesizer = synthesizer ?? throw new ArgumentNullException(nameof(synthesizer));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _clock = clock;
        _options = options ?? new OutboundSpeechOptions();
        _logger = logger ?? NullLogger.Instance;
        _tracker = new OutboundPlaybackTracker(this);
        // The call's text-to-speech connection opens now, while the caller speaks, not at the first reply (D20 (c)).
        WarmUp();
        _loop = Task.Run(() => PlayLoopAsync(_stop.Token));
        _progress = clock is null ? Task.CompletedTask : Task.Run(() => ProgressLoopAsync(_stop.Token));
    }

    /// <summary>
    /// The call's outbound speech, or null when the call has none: a realtime agent speaks through its realtime leg, and
    /// an agent with no text-to-speech client is not spoken. Fails when the client's output format cannot be played.
    /// </summary>
    /// <remarks>
    /// The client comes from the call's client set (<see cref="VoiceCallSetup.Clients"/>, decision D15): the agent's
    /// <c>Clients.TextToSpeech.Override</c>, or the client its provider builds, with the family's middleware as the agent's
    /// runs get it. The set owns the client and releases it when the call ends. Model, voice and format come from the
    /// configuration the client was selected from.
    /// </remarks>
    /// <param name="setup">The call.</param>
    /// <param name="timeProvider">The progress clock; the system's by default.</param>
    /// <param name="cancellationToken">Cancels resolving the client.</param>
    /// <exception cref="SpeechAudioFormatException">The agent's text-to-speech output format cannot be played on a call.</exception>
    public static async ValueTask<OutboundSpeech?> CreateAsync(
        VoiceCallSetup setup,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var logger = setup.LoggerFactory?.CreateLogger("HPD.Agent.Voice") ?? NullLogger.Instance;
        if (setup.Transport == AgentModelTransportMode.Realtime)
            return null;
        var client = setup.Clients is { } clients
            ? await clients.GetTextToSpeechAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if (client is null)
        {
            logger.LogWarning(
                "Call {CallId}: agent {AgentId} has no text-to-speech client (Clients.TextToSpeech), so nothing is spoken.",
                setup.Call.Id, setup.AgentId);
            return null;
        }
        var config = setup.Clients!.GetResolvedConfig(ProviderClientFamily.TextToSpeech) as TextToSpeechClientConfig
            ?? setup.Agent?.Clients.TextToSpeech;
        var synthesizer = TextToSpeechSynthesizer.Create(client, config, setup.Voice.Output, setup.Call.Id, logger);
        var call = setup.Call;
        return new OutboundSpeech(
            call.Id, setup.Events, setup.Voice.Output, synthesizer, setup.Player ?? new CallAudioPlayer(call), () => call.Playback.Played,
            new OutboundSpeechOptions { TimeProvider = timeProvider ?? TimeProvider.System }, logger, setup.ReplyAudio);
    }

    /// <summary>
    /// The text to speech a realtime call uses for text its model does not speak (a greeting, <c>SayAsync</c>) and for
    /// announcements: the agent's text-to-speech client when it has one, else null (logged). Never throws for a missing
    /// or unplayable client: the call goes on without it.
    /// </summary>
    internal static async ValueTask<ISpeechSynthesizer?> CreateTextSpeechAsync(
        VoiceCallSetup setup,
        CancellationToken cancellationToken)
    {
        var logger = setup.LoggerFactory?.CreateLogger("HPD.Agent.Voice") ?? NullLogger.Instance;
        var client = setup.Clients is { } clients
            ? await clients.GetTextToSpeechAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if (client is null)
        {
            logger.LogInformation(
                "Call {CallId}: realtime agent {AgentId} has no text-to-speech client (Clients.TextToSpeech): text its " +
                "model does not speak, such as the greeting, is written to the conversation but not spoken.",
                setup.Call.Id, setup.AgentId);
            return null;
        }
        var config = setup.Clients!.GetResolvedConfig(ProviderClientFamily.TextToSpeech) as TextToSpeechClientConfig
            ?? setup.Agent?.Clients.TextToSpeech;
        try
        {
            return TextToSpeechSynthesizer.Create(client, config, setup.Voice.Output, setup.Call.Id, logger);
        }
        catch (SpeechAudioFormatException exception)
        {
            logger.LogWarning(exception, "Call {CallId}: the realtime agent's text to speech cannot play on a call.", setup.Call.Id);
            return null;
        }
    }

    public IPlaybackTracker Tracker => _tracker;

    public Action<SpeechMilestone>? Milestones { get; set; }

    /// <summary>
    /// How long the text-to-speech connection may sit unused before the caller's next speech opens it again: under the
    /// minute an idle pooled HTTP connection is kept by default.
    /// </summary>
    internal static readonly TimeSpan KeepWarmAfter = TimeSpan.FromSeconds(45);

    private long _lastUse;

    public void KeepWarm()
    {
        if (_options.TimeProvider.GetElapsedTime(Interlocked.Read(ref _lastUse)) >= KeepWarmAfter)
            WarmUp();
    }

    private void WarmUp()
    {
        Interlocked.Exchange(ref _lastUse, _options.TimeProvider.GetTimestamp());
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _synthesizer.WarmUpAsync(_stop.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ending with the call.
            }
        });
    }

    private void Mark(Utterance utterance, SpeechMilestoneKind kind)
    {
        if (utterance.IsAnnouncement || Milestones is not { } milestones)
            return;
        try
        {
            milestones(new SpeechMilestone(utterance.MessageId, utterance.ExecutionId, kind, _options.TimeProvider.GetTimestamp()));
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: a speech milestone observer failed.", _callId);
        }
    }

    // The message's pieces, noting when the first goes to synthesis.
    private async IAsyncEnumerable<SpeechChunk> PiecesAsync(
        Utterance utterance,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var first = true;
        await foreach (var chunk in utterance.ChunksAsync(cancellationToken).ConfigureAwait(false))
        {
            if (first)
            {
                first = false;
                Mark(utterance, SpeechMilestoneKind.FirstPiece);
            }
            Interlocked.Exchange(ref _lastUse, _options.TimeProvider.GetTimestamp());
            yield return chunk;
        }
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_gate)
                return _playing is not null || _queuedList.Count > 0;
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
                return _isPaused;
        }
    }

    public async ValueTask<bool> PauseAsync(CancellationToken cancellationToken)
    {
        Utterance? playing;
        lock (_gate)
        {
            if (_isPaused)
                return true;
            if (_playing is null && _queuedList.Count == 0)
                return false;
            _isPaused = true;
            playing = _playing;
            _paused = null;
        }

        SpeechPlayerPause pause;
        try
        {
            pause = await _player.PauseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Call {CallId}: pausing the call's outbound audio failed.", _callId);
            lock (_gate)
                _isPaused = false;
            _player.Resume();
            return false;
        }

        if (playing is null || playing.IsAnnouncement || !playing.Started || !pause.Playing)
            return true;
        lock (_gate)
        {
            if (!_isPaused)
                return true; // interrupted meanwhile
            _paused = playing;
            playing.PausedAt = pause.Played;
        }
        var heard = playing.Heard(pause.Played, whole: false, _output, _options.Speed);
        await PublishAsync(
            playing,
            new SpeechOutputPausedEvent(playing.MessageId, _callId, pause.Played, heard.Text.Length),
            final: false,
            onlyWhilePlaying: true).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> ResumeAsync(CancellationToken cancellationToken)
    {
        Utterance? paused;
        lock (_gate)
        {
            if (!_isPaused)
                return false;
            _isPaused = false;
            paused = _paused;
            _paused = null;
        }
        _player.Resume();
        if (paused is { PausedAt: { } at })
        {
            paused.PausedAt = null;
            await PublishAsync(paused, new SpeechOutputResumedEvent(paused.MessageId, _callId, at), final: false, onlyWhilePlaying: true)
                .ConfigureAwait(false);
        }
        return true;
    }

    public Task AnnounceAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        Utterance announcement;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.CompletedTask;
            announcement = new Utterance("announcement-" + Guid.NewGuid().ToString("N"), new SpeechChunker(_output), isAnnouncement: true);
            _queuedList.Add(announcement);
            _queue.Writer.TryWrite(announcement);
        }
        announcement.Settle(text);
        return announcement.Reported;
    }

    public async ValueTask StopAnnouncementsAsync(CancellationToken cancellationToken)
    {
        Utterance? playing = null;
        var resume = false;
        lock (_gate)
        {
            for (var i = _queuedList.Count - 1; i >= 0; i--)
            {
                var queued = _queuedList[i];
                if (!queued.IsAnnouncement)
                    continue;
                queued.MarkCut();
                queued.Report(null);
                _queuedList.RemoveAt(i);
            }
            if (_playing is { IsAnnouncement: true } announcement)
            {
                playing = announcement;
                announcement.MarkCut();
                if (_isPaused)
                {
                    _isPaused = false;
                    _paused = null;
                    resume = true;
                }
            }
        }
        if (playing is null)
            return;
        playing.StopSynthesis();
        try
        {
            await _player.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Call {CallId}: clearing an announcement failed.", _callId);
        }
        if (resume)
            _player.Resume();
    }

    public async ValueTask OnOutputAsync(ChannelOutput output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.IsLive || Volatile.Read(ref _disposed) != 0)
            return;
        // With TranscriptTiming Generated, the live transcript gets the text as the model writes it.
        Utterance? written = null;
        lock (_gate)
        {
            switch (output)
            {
                case ChannelOutput.TextStarted started:
                    OpenLocked(started.MessageId, ExecutionOf(started));
                    break;
                case ChannelOutput.TextDelta delta:
                    if (OpenLocked(delta.MessageId, ExecutionOf(delta)) is { } open)
                    {
                        open.Add(open.Chunker.Append(delta.Text));
                        written = open;
                    }
                    break;
                case ChannelOutput.TextCompleted completed:
                    if (OpenLocked(completed.MessageId, ExecutionOf(completed)) is { } whole)
                    {
                        whole.Settle(completed.Text);
                        _open.Remove(completed.MessageId);
                        written = whole;
                    }
                    break;
                case ChannelOutput.TextReplaced replaced:
                    if (_open.TryGetValue(replaced.MessageId, out var replacing) || TryQueuedLocked(replaced.MessageId, out replacing))
                        replacing.Replace(replaced.Text);
                    break;
                case ChannelOutput.TurnFinished or ChannelOutput.TurnFailed:
                    // A turn's messages end with it, whole or not.
                    foreach (var unfinished in _open.Values)
                        unfinished.Settle(null);
                    _open.Clear();
                    break;
            }
        }
        if (written is not null && _output.TranscriptTiming == VoiceTranscriptTiming.Generated &&
            written.Chunker.Text.TrimEnd() is { Length: > 0 } text && written.TryShow(text))
            await PublishAsync(
                written,
                new SpeechOutputProgressEvent(written.MessageId, _callId, written.PlayedNow(_clock), text),
                final: false).ConfigureAwait(false);
    }

    public async ValueTask<SpeechCut?> CutTurnAsync(string threadExecutionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(threadExecutionId);
        Utterance? playing = null;
        var resume = false;
        lock (_gate)
        {
            foreach (var (messageId, open) in _open.Where(pair => pair.Value.ExecutionId == threadExecutionId).ToList())
            {
                open.MarkCut();
                _open.Remove(messageId);
            }
            for (var i = _queuedList.Count - 1; i >= 0; i--)
            {
                var queued = _queuedList[i];
                if (queued.ExecutionId != threadExecutionId)
                    continue;
                queued.MarkCut();
                queued.Report(null);
                _queuedList.RemoveAt(i);
            }
            if (_playing is { } current && current.ExecutionId == threadExecutionId && !current.Finished && !current.Cut)
            {
                playing = current;
                current.MarkCut();
                if (_isPaused)
                {
                    _isPaused = false;
                    _paused = null;
                    resume = true;
                }
            }
        }
        if (playing is null)
            return null;

        // As an interrupt: synthesis stops first, then the call drops what it holds of the message.
        playing.StopSynthesis();
        try
        {
            await _player.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Call {CallId}: clearing the speech of a cancelled turn failed.", _callId);
        }
        if (resume)
            _player.Resume();
        return await ClaimAsync(playing, cancellationToken).ConfigureAwait(false);
    }

    private static string? ExecutionOf(ChannelOutput output) =>
        output.Source.Event.ThreadExecutionId ?? output.Source.Route.ThreadExecutionId;

    public async ValueTask<SpeechCut?> InterruptAsync(CancellationToken cancellationToken)
    {
        Utterance? playing;
        Utterance? finished;
        bool any;
        bool wasPaused;
        lock (_gate)
        {
            playing = _playing;
            finished = _finished;
            any = playing is not null || _queuedList.Count > 0 || _open.Count > 0;
            wasPaused = _isPaused;
            _isPaused = false;
            _paused = null;
            if (any)
            {
                playing?.MarkCut();
                foreach (var utterance in _open.Values)
                {
                    utterance.MarkCut();
                    _done.Add(utterance.MessageId);
                }
                _open.Clear();
                foreach (var queued in _queuedList)
                {
                    queued.MarkCut();
                    _done.Add(queued.MessageId);
                    queued.Report(null);
                }
                _queuedList.Clear();
            }
        }

        if (!any)
        {
            if (wasPaused)
                _player.Resume();
            return finished is null ? null : await ClaimAsync(finished, cancellationToken).ConfigureAwait(false);
        }

        // Synthesis stops first, so no frame reaches the call after the clear; then the call drops what it holds.
        playing?.StopSynthesis();
        try
        {
            await _player.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Call {CallId}: clearing the call's outbound audio failed.", _callId);
        }
        if (playing is null)
            return finished is null ? null : await ClaimAsync(finished, cancellationToken).ConfigureAwait(false);
        return await ClaimAsync(playing, cancellationToken).ConfigureAwait(false);
    }

    // A message's cut, once: to the interrupt that cut it, or to the first interrupt after it ended short on its own.
    private static async Task<SpeechCut?> ClaimAsync(Utterance utterance, CancellationToken cancellationToken)
    {
        var cut = await utterance.Reported.WaitAsync(cancellationToken).ConfigureAwait(false);
        return cut is not null && utterance.TryClaim() ? cut : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_gate)
        {
            foreach (var utterance in _open.Values)
                utterance.MarkCut();
            _open.Clear();
            _queue.Writer.TryComplete();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await QuietlyAsync(_loop).ConfigureAwait(false);
        await QuietlyAsync(_progress).ConfigureAwait(false);
        await _synthesizer.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    // The message's utterance, opened and queued on first sight; null once it was spoken or cut.
    private Utterance? OpenLocked(string messageId, string? executionId)
    {
        if (_open.TryGetValue(messageId, out var utterance))
            return utterance;
        if (_done.Contains(messageId) || Volatile.Read(ref _disposed) != 0)
            return null;
        utterance = new Utterance(messageId, new SpeechChunker(_output)) { ExecutionId = executionId };
        _open[messageId] = utterance;
        _done.Add(messageId);
        _queuedList.Add(utterance);
        _queue.Writer.TryWrite(utterance);
        return utterance;
    }

    // A message whose text is complete but whose speech has not ended: queued or playing.
    private bool TryQueuedLocked(string messageId, [NotNullWhen(true)] out Utterance? utterance)
    {
        utterance = _playing is { } playing && playing.MessageId == messageId && !playing.Finished ? playing : null;
        if (utterance is null)
        {
            foreach (var queued in _queuedList)
            {
                if (queued.MessageId == messageId)
                {
                    utterance = queued;
                    break;
                }
            }
        }
        return utterance is not null;
    }

    private async Task PlayLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                if (!await _queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Utterance? utterance;
            lock (_gate)
            {
                // Taken and made the playing one at once, so a cut never misses it.
                if (!_queue.Reader.TryRead(out utterance))
                    continue;
                var wasQueued = _queuedList.Remove(utterance);
                if (utterance.Cut || !wasQueued)
                {
                    utterance.Report(null);
                    continue;
                }
                _playing = utterance;
            }

            AudioPlaybackResult result;
            var capture = utterance.IsAnnouncement ? null : _replyAudio?.Begin(utterance.MessageId);
            try
            {
                var frames = FramesAsync(utterance, utterance.SynthesisToken(cancellationToken));
                result = await _player.PlayAsync(capture?.Wrap(frames) ?? frames, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                result = new AudioPlaybackResult(utterance.PlayedNow(_clock), AudioPlaybackOutcome.Canceled);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Call {CallId}: playing message {MessageId} failed.", _callId, utterance.MessageId);
                utterance.Fail(SpeechFailures.Describe(exception, handler: null, SpeechFailures.PlaybackFailed));
                result = new AudioPlaybackResult(utterance.PlayedNow(_clock), AudioPlaybackOutcome.Canceled);
            }
            finally
            {
                utterance.StopSynthesis();
            }

            lock (_gate)
            {
                if (ReferenceEquals(_playing, utterance))
                    _playing = null;
                if (!utterance.IsAnnouncement)
                    _finished = utterance;
                if (ReferenceEquals(_paused, utterance))
                    _paused = null;
            }
            capture?.Finish(result.Played);
            await FinishAsync(utterance, result).ConfigureAwait(false);
        }
    }

    // The message's audio for the player. Never throws: a synthesis failure ends the audio and is reported after.
    private async IAsyncEnumerable<AudioFrame> FramesAsync(
        Utterance utterance,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var audio = _synthesizer.SynthesizeAsync(utterance.MessageId, PiecesAsync(utterance, cancellationToken), cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                SpeechAudio item;
                try
                {
                    if (!await audio.MoveNextAsync().ConfigureAwait(false))
                        break;
                    item = audio.Current;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Call {CallId}: synthesizing message {MessageId} failed.", _callId, utterance.MessageId);
                    utterance.Fail(_synthesizer.DescribeFailure(exception));
                    break;
                }

                // A cut message plays nothing more, even a frame synthesized before its synthesis stopped.
                if (utterance.Cut || !utterance.Record(item))
                    break;
                if (item.Frame.SamplesPerChannel == 0)
                    continue;
                if (utterance.TryStart(_clock) && !utterance.IsAnnouncement)
                {
                    Mark(utterance, SpeechMilestoneKind.FirstAudio);
                    _tracker.Start(utterance.MessageId);
                    await PublishAsync(utterance, new SpeechOutputStartedEvent(utterance.MessageId, _callId), final: false, announce: true)
                        .ConfigureAwait(false);
                }
                yield return item.Frame;
            }
        }
        finally
        {
            utterance.AudioEnded();
            try
            {
                await audio.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogDebug(exception, "Call {CallId}: ending synthesis of message {MessageId} failed.", _callId, utterance.MessageId);
            }
        }
    }

    private async Task FinishAsync(Utterance utterance, AudioPlaybackResult result)
    {
        if (utterance.IsAnnouncement)
        {
            // Not a message: nothing heard to keep, no events.
            utterance.Finish();
            utterance.Report(null);
            return;
        }
        var played = result.Played;
        SpeechCut? cut = null;
        if (utterance.Started)
        {
            var interrupted = utterance.Cut || result.Outcome != AudioPlaybackOutcome.Completed;
            var heard = utterance.Heard(played, whole: !interrupted && utterance.Failure is null, _output, _options.Speed);
            _tracker.Stop(heard);
            if (interrupted)
            {
                cut = new SpeechCut(utterance.MessageId, heard.Text, played);
                await PublishAsync(utterance, new SpeechOutputInterruptedEvent(utterance.MessageId, _callId, played, heard.Text), final: true)
                    .ConfigureAwait(false);
            }
            else if (utterance.Failure is { } failure)
            {
                await PublishAsync(utterance, new SpeechOutputFailedEvent(utterance.MessageId, _callId, failure), final: true)
                    .ConfigureAwait(false);
            }
            else
            {
                // The live transcript ends with the whole message, then the speech is complete.
                if (utterance.TryShow(heard.Text))
                    await PublishAsync(
                        utterance,
                        new SpeechOutputProgressEvent(utterance.MessageId, _callId, played, heard.Text),
                        final: false).ConfigureAwait(false);
                await PublishAsync(utterance, new SpeechOutputCompletedEvent(utterance.MessageId, _callId, played), final: true)
                    .ConfigureAwait(false);
            }
        }
        else if (utterance.Failure is { } failure)
        {
            await PublishAsync(utterance, new SpeechOutputFailedEvent(utterance.MessageId, _callId, failure), final: true)
                .ConfigureAwait(false);
        }
        else
        {
            utterance.Finish();
        }
        utterance.Report(cut);
    }

    private async Task ProgressLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.ProgressInterval, _options.TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                Utterance? playing;
                lock (_gate)
                    playing = _playing;
                if (playing is null || playing.IsAnnouncement || !playing.Started || playing.Finished || playing.PausedAt is not null)
                    continue;
                if (_output.TranscriptTiming == VoiceTranscriptTiming.Generated)
                    continue; // the transcript had the text as it was written
                var played = playing.PlayedNow(_clock);
                var heard = playing.Heard(played, whole: false, _output, _options.Speed);
                // Only more text is news: the estimate can settle back a little once the piece's audio is complete.
                if (!playing.TryShow(heard.Text))
                    continue;
                await PublishAsync(
                    playing,
                    new SpeechOutputProgressEvent(playing.MessageId, _callId, played, heard.Text),
                    final: false,
                    onlyWhilePlaying: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Publishes in order per message: Started, Progress, then one final event, after which nothing.
    private async Task PublishAsync(
        Utterance utterance,
        AgentEvent evt,
        bool final,
        bool onlyWhilePlaying = false,
        bool announce = false)
    {
        if (utterance.IsAnnouncement)
            return;
        await _publish.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (utterance.Finished || (onlyWhilePlaying && !utterance.Announced))
                return;
            if (final)
                utterance.Finish();
            if (announce)
                utterance.Announced = true;
            await _events.PublishAsync(evt, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: publishing {Event} failed.", _callId, evt.GetType().Name);
        }
        finally
        {
            _publish.Release();
        }
    }

    internal HeardText? LiveHeard(string messageId)
    {
        Utterance? playing;
        lock (_gate)
            playing = _playing;
        if (playing is null || playing.MessageId != messageId || !playing.Started)
            return null;
        if (playing.PausedAt is { } pausedAt)
            return playing.Heard(pausedAt, whole: false, _output, _options.Speed);
        if (_clock is null)
            return null;
        return playing.Heard(playing.PlayedNow(_clock), whole: false, _output, _options.Speed);
    }

    private static async Task QuietlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Ending with the call.
        }
    }

    /// <summary>
    /// One assistant message being spoken (or an announcement, which is no message): its text, its pieces, and the audio
    /// that speaks them.
    /// </summary>
    private sealed class Utterance(string messageId, ISpeechChunker chunker, bool isAnnouncement = false)
    {
        /// <summary>Text spoken that is not in the conversation (<see cref="ICallAnnouncer"/>): no events, no heard text.</summary>
        public bool IsAnnouncement { get; } = isAnnouncement;

        private readonly object _gate = new();
        private readonly Queue<SpeechChunk> _pending = new();
        private readonly TaskCompletionSource<SpeechCut?> _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _spoken = new();
        private readonly List<int> _spokenMap = [];
        private readonly Dictionary<int, (int Start, int Length)> _chunkSpan = [];
        private readonly List<Segment> _timeline = [];
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _synthesis;
        private string _text = string.Empty;
        private int _takenSourceEnd;
        private int _taken;
        private bool _textComplete;
        private bool _audioEnded;
        private TimeSpan _audio;
        private TimeSpan _startedAt;
        private int _started;
        private int _finished;
        private volatile bool _cut;
        private volatile ProviderErrorInfo? _failure;
        private int _claimed;
        private long _pausedAt = -1;

        public string MessageId { get; } = messageId;

        /// <summary>The conversation turn that wrote the message; null for an announcement.</summary>
        public string? ExecutionId { get; init; }

        public ISpeechChunker Chunker { get; } = chunker;

        public bool Cut => _cut;

        public bool Started => Volatile.Read(ref _started) != 0;

        /// <summary>Its Started event is out, so progress may follow.</summary>
        public volatile bool Announced;

        public bool Finished => Volatile.Read(ref _finished) != 0;

        public ProviderErrorInfo? Failure => _failure;

        public Task<SpeechCut?> Reported => _reported.Task;

        /// <summary>How much had played at the pause point while paused; null when playing.</summary>
        public TimeSpan? PausedAt
        {
            get => Interlocked.Read(ref _pausedAt) is var ticks and >= 0 ? TimeSpan.FromTicks(ticks) : null;
            set => Interlocked.Exchange(ref _pausedAt, value?.Ticks ?? -1);
        }

        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        private int _shown;

        /// <summary>Whether <paramref name="text"/> is more of the message than the live transcript shows; if so it is shown.</summary>
        public bool TryShow(string text)
        {
            lock (_gate)
            {
                if (text.Length <= _shown)
                    return false;
                _shown = text.Length;
                return true;
            }
        }

        public void Report(SpeechCut? cut) => _reported.TrySetResult(cut);

        public void Finish() => Volatile.Write(ref _finished, 1);

        public void Fail(ProviderErrorInfo error) => _failure ??= error;

        public void MarkCut()
        {
            _cut = true;
            Signal();
        }

        public CancellationToken SynthesisToken(CancellationToken stop)
        {
            lock (_gate)
            {
                _synthesis = CancellationTokenSource.CreateLinkedTokenSource(stop);
                return _synthesis.Token;
            }
        }

        public void StopSynthesis()
        {
            CancellationTokenSource? synthesis;
            lock (_gate)
                synthesis = _synthesis;
            try
            {
                synthesis?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>New pieces cut from the text.</summary>
        public void Add(IReadOnlyList<SpeechChunk> chunks)
        {
            lock (_gate)
            {
                _text = Chunker.Text;
                foreach (var chunk in chunks)
                    _pending.Enqueue(chunk);
            }
            if (chunks.Count > 0)
                Signal();
        }

        /// <summary>The message's text is complete: <paramref name="text"/> when known, else what arrived.</summary>
        public void Settle(string? text)
        {
            lock (_gate)
            {
                if (_textComplete)
                    return;
            }
            var received = Chunker.Text;
            IReadOnlyList<SpeechChunk> chunks;
            if (text is null || text == received)
                chunks = Chunker.Complete();
            else if (text.StartsWith(received, StringComparison.Ordinal))
                chunks = [.. Chunker.Append(text[received.Length..]), .. Chunker.Complete()];
            else
            {
                Replace(text);
                return;
            }
            lock (_gate)
            {
                _text = Chunker.Text;
                _textComplete = true;
                foreach (var chunk in chunks)
                    _pending.Enqueue(chunk);
            }
            Signal();
        }

        /// <summary>The message's text was replaced: re-cut what is not yet spoken (taken by synthesis).</summary>
        public void Replace(string text)
        {
            lock (_gate)
            {
                _pending.Clear();
                var spokenPrefix = _text[..Math.Min(_takenSourceEnd, _text.Length)];
                if (text.StartsWith(spokenPrefix, StringComparison.Ordinal))
                {
                    var chunks = Chunker.Rewind(text, _takenSourceEnd, _taken).Concat(Chunker.Complete());
                    foreach (var chunk in chunks)
                        _pending.Enqueue(chunk);
                    _text = text;
                }
                // Otherwise the rest is dropped: what was spoken cannot be unsaid, and the new text does not follow it.
                _textComplete = true;
            }
            Signal();
        }

        /// <summary>The pieces for synthesis, as they come; ends when the text is complete and all are taken, or on a cut.</summary>
        public async IAsyncEnumerable<SpeechChunk> ChunksAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (true)
            {
                SpeechChunk? next = null;
                var ended = false;
                Task wait;
                lock (_gate)
                {
                    wait = _changed.Task;
                    if (_cut)
                    {
                        ended = true;
                    }
                    else if (_pending.TryDequeue(out var chunk))
                    {
                        next = chunk;
                        _taken = chunk.Index + 1;
                        _takenSourceEnd = chunk.SourceEnd;
                        if (_spoken.Length > 0)
                        {
                            _spoken.Append(' ');
                            _spokenMap.Add(_spokenMap[^1]);
                        }
                        _chunkSpan[chunk.Index] = (_spoken.Length, chunk.Text.Length);
                        _spoken.Append(chunk.Text);
                        _spokenMap.AddRange(chunk.SourceMap);
                    }
                    else if (_textComplete)
                    {
                        ended = true;
                    }
                }
                if (ended)
                    yield break;
                if (next is not null)
                {
                    yield return next;
                    continue;
                }
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Notes a piece of audio on the message's timeline; false once the message is cut.</summary>
        public bool Record(SpeechAudio item)
        {
            lock (_gate)
            {
                if (_cut)
                    return false;
                var segment = _timeline.Count > 0 ? _timeline[^1] : null;
                if (segment is null || segment.FirstChunk != item.FirstChunk)
                {
                    if (segment is not null)
                        segment.Ended = true;
                    segment = new Segment(item.FirstChunk, _audio);
                    _timeline.Add(segment);
                }
                segment.LastChunk = Math.Max(segment.LastChunk, item.LastChunk);
                if (item.Words is { Count: > 0 } words)
                    segment.Words.AddRange(words);
                if (item.Frame.SamplesPerChannel > 0)
                {
                    segment.Duration += item.Frame.Duration;
                    _audio += item.Frame.Duration;
                }
                return true;
            }
        }

        public void AudioEnded()
        {
            lock (_gate)
            {
                _audioEnded = true;
                if (_timeline.Count > 0)
                    _timeline[^1].Ended = true;
            }
        }

        public bool TryStart(Func<TimeSpan>? clock)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return false;
            _startedAt = clock?.Invoke() ?? TimeSpan.Zero;
            return true;
        }

        public TimeSpan PlayedNow(Func<TimeSpan>? clock)
        {
            if (clock is null || !Started)
                return TimeSpan.Zero;
            var played = clock() - _startedAt;
            return played < TimeSpan.Zero ? TimeSpan.Zero : played;
        }

        /// <summary>What was heard after <paramref name="played"/> of the message's audio.</summary>
        /// <param name="played">How much of the message's audio played.</param>
        /// <param name="whole">The playback completed: the whole message was heard.</param>
        /// <param name="output">How the text was cut.</param>
        /// <param name="speed">The speaking-rate multiplier for the syllable estimate.</param>
        public HeardText Heard(TimeSpan played, bool whole, VoiceOutputConfig output, double speed)
        {
            lock (_gate)
            {
                var allSpoken = _textComplete && _pending.Count == 0 && _audioEnded && !_cut;
                if (whole && allSpoken)
                    return new HeardText(MessageId, _text.TrimEnd(), true, played);

                var spoken = _spoken.ToString();
                var heardSpoken = 0;
                foreach (var segment in _timeline)
                {
                    if (!_chunkSpan.TryGetValue(segment.FirstChunk, out var first) ||
                        !_chunkSpan.TryGetValue(segment.LastChunk, out var last))
                        continue;
                    var textStart = first.Start;
                    var textEnd = last.Start + last.Length;
                    var segmentText = spoken[textStart..textEnd];
                    var at = played - segment.Start;
                    if (at <= TimeSpan.Zero)
                        break;
                    var length = HeardTextEstimator.HeardLength(
                        segmentText, segment.Words, at, segment.Duration, segment.Ended, speed);
                    heardSpoken = textStart + length;
                    if (length < segmentText.Length)
                        break;
                }

                var sourceEnd = heardSpoken == 0 ? 0 : _spokenMap[heardSpoken - 1] + 1;
                // Markup and punctuation glued to the last word heard go with it.
                while (sourceEnd > 0 && sourceEnd < _text.Length && !char.IsWhiteSpace(_text[sourceEnd]) && !char.IsLetterOrDigit(_text[sourceEnd]))
                    sourceEnd++;
                var complete = allSpoken && heardSpoken >= spoken.Length && spoken.Length > 0;
                var text = complete ? _text.TrimEnd() : _text[..Math.Min(sourceEnd, _text.Length)].TrimEnd();
                return new HeardText(MessageId, text, complete, played);
            }
        }

        private void Signal()
        {
            TaskCompletionSource changed;
            lock (_gate)
            {
                changed = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            changed.TrySetResult();
        }

        private sealed class Segment(int firstChunk, TimeSpan start)
        {
            public int FirstChunk { get; } = firstChunk;

            public int LastChunk { get; set; } = firstChunk;

            public TimeSpan Start { get; } = start;

            public TimeSpan Duration { get; set; }

            public bool Ended { get; set; }

            public List<SpeechWordTiming> Words { get; } = [];
        }
    }

    /// <summary>What the caller heard of this call's spoken messages.</summary>
    private sealed class OutboundPlaybackTracker(OutboundSpeech owner) : IPlaybackTracker
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, HeardText> _heard = new(StringComparer.Ordinal);
        private string? _playing;

        public string? PlayingMessageId
        {
            get
            {
                lock (_gate)
                    return _playing;
            }
        }

        public bool TryGetHeard(string messageId, [NotNullWhen(true)] out HeardText? heard)
        {
            lock (_gate)
            {
                if (_heard.TryGetValue(messageId, out heard))
                    return true;
            }
            heard = owner.LiveHeard(messageId);
            return heard is not null;
        }

        public void Start(string messageId)
        {
            lock (_gate)
                _playing = messageId;
        }

        public void Stop(HeardText heard)
        {
            lock (_gate)
            {
                if (string.Equals(_playing, heard.MessageId, StringComparison.Ordinal))
                    _playing = null;
                _heard[heard.MessageId] = heard;
            }
        }
    }
}

/// <summary>Timing for <see cref="OutboundSpeech"/>.</summary>
internal sealed record OutboundSpeechOptions
{
    /// <summary>
    /// How often the text heard of the message playing is checked; <see cref="SpeechOutputProgressEvent"/> is published
    /// when it grew. About a fifth of a spoken word, so the live transcript keeps pace with the speech. Default: 50 ms.
    /// </summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The progress clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The voice's speaking-rate multiplier, for the syllable estimate of heard text. Default: 1.</summary>
    public double Speed { get; init; } = 1.0;
}
