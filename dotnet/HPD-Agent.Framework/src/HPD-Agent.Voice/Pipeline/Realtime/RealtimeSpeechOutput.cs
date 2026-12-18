using System.Diagnostics.CodeAnalysis;
using System.Text;
using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline.Outbound;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.Extensions.Logging;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Realtime;

/// <summary>
/// Plays a realtime model's speech on the call: the <see cref="AssistantAudioDeltaEvent"/> pieces of each assistant
/// message, read live from the channel's output, one message at a time in order. It keeps each message's text, from the
/// same output, to tell what the caller heard when speech is cut short (by barge-in or by the call ending), and has
/// history keep that text. Speech can pause at the point heard and resume from it (a false interruption).
/// </summary>
/// <remarks>
/// <para>
/// Events, as on a chat call (<c>OutboundSpeech</c>): <see cref="SpeechOutputStartedEvent"/> when a message starts to
/// play; <see cref="SpeechOutputProgressEvent"/> with the message's text heard so far each time it grows while it plays
/// (with <see cref="VoiceTranscriptTiming.Generated"/>, as the text arrives instead), and once more with the whole text
/// when it plays to the end; <see cref="SpeechOutputPausedEvent"/> and <see cref="SpeechOutputResumedEvent"/> around a
/// pause; then one of <see cref="SpeechOutputCompletedEvent"/>, <see cref="SpeechOutputInterruptedEvent"/> or
/// <see cref="SpeechOutputFailedEvent"/>. The text is the model's transcript of its audio; the text heard is the share of
/// it that the audio played covers (<see cref="HeardOf"/>).
/// </para>
/// <para>
/// A message that reaches its end with no model audio (the core <c>SayAsync</c>: a greeting, a tool's or a workflow's
/// words) is spoken with the agent's text-to-speech client when it has one, in the same queue, so it is cut, paused and
/// truncated like the model's speech. Announcements (<see cref="ICallAnnouncer"/>) use that client too. Without one,
/// such text is written to history but not spoken.
/// </para>
/// </remarks>
internal sealed class RealtimeSpeechOutput : ICallAnnouncer, IAsyncDisposable
{
    private readonly VoiceCallSetup _call;
    private readonly ISpeechPlayer _player;
    private readonly RealtimePlaybackTracker _tracker;
    private readonly ILogger _logger;
    private readonly Action _interrupted;
    private readonly object _gate = new();
    // Not single-reader: IsSpeaking and barge-in count the queue, which a single-reader unbounded channel cannot.
    private readonly Pipe.Channel<Utterance> _queue = Pipe.Channel.CreateUnbounded<Utterance>(
        new Pipe.UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
    private readonly Dictionary<string, Utterance> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cut = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StringBuilder> _texts = new(StringComparer.Ordinal);
    private readonly List<Task> _replacements = [];
    private readonly HashSet<string> _withAudio = new(StringComparer.Ordinal);
    private readonly HashSet<Utterance> _announcements = [];
    private readonly List<Task> _syntheses = [];
    private readonly ISpeechSynthesizer? _textSpeech;
    private readonly VoiceOutputSettings _output;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<TimeSpan>? _clock;
    // Publishes in order per message, and nothing after a message's final event. Under _publish.
    private readonly SemaphoreSlim _publish = new(1, 1);
    private readonly Dictionary<string, string> _shown = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private Utterance? _playing;
    private Utterance? _paused;
    private bool _isPaused;

    public RealtimeSpeechOutput(
        VoiceCallSetup call,
        ISpeechPlayer player,
        RealtimePlaybackTracker tracker,
        ILogger logger,
        Action interrupted,
        ISpeechSynthesizer? textSpeech = null,
        Func<TimeSpan>? clock = null)
    {
        _clock = clock;
        _call = call;
        _player = player;
        _tracker = tracker;
        _logger = logger;
        _interrupted = interrupted;
        _textSpeech = textSpeech;
        _output = call.Voice.Output;
    }

    /// <summary>How often the text heard of the message playing is checked for <see cref="SpeechOutputProgressEvent"/>.</summary>
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Whether text without model audio, and announcements, can be spoken: the agent has text to speech.</summary>
    public bool SpeaksText => _textSpeech is not null;

    public Task AnnounceAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (_textSpeech is null)
            return Task.CompletedTask;
        lock (_gate)
            return SpeakTextLocked("announcement-" + Guid.NewGuid().ToString("N"), text, isAnnouncement: true)?.Handled
                ?? Task.CompletedTask;
    }

    public async ValueTask StopAnnouncementsAsync(CancellationToken cancellationToken)
    {
        var clear = false;
        lock (_gate)
        {
            foreach (var announcement in _announcements)
            {
                _cut.Add(announcement.MessageId);
                announcement.Frames.Writer.TryComplete();
                if (ReferenceEquals(_playing, announcement))
                {
                    clear = true;
                    if (_isPaused)
                    {
                        _isPaused = false;
                        _paused = null;
                    }
                }
            }
            _announcements.Clear();
        }
        if (!clear)
            return;
        await _player.ClearAsync(cancellationToken).ConfigureAwait(false);
        _player.Resume();
    }

    /// <summary>True while a message's speech is playing or queued.</summary>
    public bool IsSpeaking
    {
        get
        {
            lock (_gate)
                return _playing is not null || _open.Count > 0 || _queue.Reader.Count > 0;
        }
    }

    /// <summary>True while the speech is paused by <see cref="PauseAsync"/>.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate)
                return _isPaused;
        }
    }

    /// <summary>
    /// Pauses the speech at the point heard; the model's audio keeps arriving and is kept. Publishes
    /// <see cref="SpeechOutputPausedEvent"/> when a message was playing.
    /// </summary>
    /// <returns>False when nothing was speaking.</returns>
    public async ValueTask<bool> PauseAsync(CancellationToken cancellationToken)
    {
        Utterance? playing;
        lock (_gate)
        {
            if (_isPaused)
                return true;
            if (_playing is null && _open.Count == 0 && _queue.Reader.Count == 0)
                return false;
            _isPaused = true;
            playing = _playing;
        }
        var pause = await _player.PauseAsync(cancellationToken).ConfigureAwait(false);
        if (playing is null || playing.IsAnnouncement || !pause.Playing)
            return true;
        string text;
        TimeSpan received;
        lock (_gate)
        {
            if (!_isPaused)
                return true;
            _paused = playing;
            playing.PausedAt = pause.Played;
            text = _texts.TryGetValue(playing.MessageId, out var builder) ? builder.ToString() : string.Empty;
            received = playing.Received;
        }
        await PublishAsync(
            playing.MessageId,
            new SpeechOutputPausedEvent(playing.MessageId, _call.Call.Id, pause.Played, HeardOf(text, pause.Played, received).Length),
            final: false).ConfigureAwait(false);
        return true;
    }

    /// <summary>Resumes paused speech from the pause point, publishing <see cref="SpeechOutputResumedEvent"/>.</summary>
    /// <returns>False when the speech was not paused.</returns>
    public async ValueTask<bool> ResumeAsync(CancellationToken cancellationToken)
    {
        Utterance? paused;
        TimeSpan? at;
        lock (_gate)
        {
            if (!_isPaused)
                return false;
            _isPaused = false;
            paused = _paused;
            _paused = null;
            at = paused?.PausedAt;
            if (paused is not null)
                paused.PausedAt = null;
        }
        _player.Resume();
        if (paused is not null && at is { } played)
            await PublishAsync(paused.MessageId, new SpeechOutputResumedEvent(paused.MessageId, _call.Call.Id, played), final: false)
                .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Waits, up to <paramref name="timeout"/>, for history to keep the heard text of the messages cut so far: a caller's
    /// turn goes after it.
    /// </summary>
    public async Task WaitForReplacementsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_gate)
            pending = [.. _replacements.Where(static task => !task.IsCompleted)];
        if (pending.Length == 0)
            return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Call {CallId}: the heard text was not stored within {Timeout}; the caller's turn is sent anyway.",
                _call.Call.Id, timeout);
        }
    }

    /// <summary>Reads the channel's output and plays the speech in it until the output ends or the call ends.</summary>
    public async Task RunAsync(IAsyncEnumerable<ChannelOutput> outputs, CancellationToken cancellationToken)
    {
        var playing = PlayAsync(cancellationToken);
        var progress = ProgressAsync(cancellationToken);
        try
        {
            await foreach (var output in outputs.WithCancellation(cancellationToken).ConfigureAwait(false))
                Take(output);
        }
        finally
        {
            lock (_gate)
            {
                foreach (var utterance in _open.Values)
                    utterance.Frames.Writer.TryComplete();
                _open.Clear();
            }
            _queue.Writer.TryComplete();
            await QuietlyAsync(playing).ConfigureAwait(false);
            await QuietlyAsync(progress).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Barge-in: drops the rest of the message playing (paused or not) and every queued one, clears the call's outbound
    /// audio, and cancels the turn producing the speech. The message playing is then replaced with what the caller heard:
    /// up to the pause point when paused. Returns once the cut message's end is handled, so its replacement is among those
    /// <see cref="WaitForReplacementsAsync"/> waits for.
    /// </summary>
    /// <remarks>
    /// The turn is cancelled before the replacement is asked for: the replacement waits behind the turn, and a cancel
    /// after it would cancel the replacement waiting in the thread's queue too.
    /// </remarks>
    /// <returns>False when nothing was speaking, so nothing was cut.</returns>
    public async ValueTask<bool> BargeInAsync(CancellationToken cancellationToken)
    {
        Utterance? cutPlaying;
        lock (_gate)
        {
            _isPaused = false;
            _paused = null;
            cutPlaying = _playing;
            if (_playing is null && _open.Count == 0 && _queue.Reader.Count == 0)
                return false;
            if (_playing is { } playing)
            {
                _cut.Add(playing.MessageId);
                playing.Frames.Writer.TryComplete();
            }
            foreach (var utterance in _open.Values)
            {
                _cut.Add(utterance.MessageId);
                utterance.Frames.Writer.TryComplete();
            }
            _open.Clear();
            while (_queue.Reader.TryRead(out var queued))
            {
                _cut.Add(queued.MessageId);
                queued.Frames.Writer.TryComplete();
            }
        }

        _interrupted();
        await _player.ClearAsync(cancellationToken).ConfigureAwait(false);
        if (cutPlaying is not null)
            await cutPlaying.Handled.WaitAsync(cancellationToken).ConfigureAwait(false);
        else
            await InterruptTurnAsync("barge-in").ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
        Task[] replacements;
        Task[] syntheses;
        lock (_gate)
        {
            replacements = [.. _replacements];
            syntheses = [.. _syntheses];
        }
        foreach (var synthesis in syntheses)
            await QuietlyAsync(synthesis).ConfigureAwait(false);
        foreach (var replacement in replacements)
            await QuietlyAsync(replacement).ConfigureAwait(false);
        if (_textSpeech is not null)
            await _textSpeech.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    // A message or an announcement spoken with the agent's text to speech: queued now, its audio written as it comes.
    private Utterance? SpeakTextLocked(string id, string text, bool isAnnouncement)
    {
        if (_textSpeech is null)
            return null;
        var utterance = new Utterance(id, new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            ChannelCount = 1,
            SampleRate = _textSpeech.SampleRate
        })
        {
            IsAnnouncement = isAnnouncement
        };
        if (isAnnouncement)
            _announcements.Add(utterance);
        if (!_queue.Writer.TryWrite(utterance))
        {
            utterance.Done();
            return utterance;
        }
        _syntheses.Add(Task.Run(() => SynthesizeAsync(utterance, text)));
        return utterance;
    }

    private async Task SynthesizeAsync(Utterance utterance, string text)
    {
        var token = _stop.Token;
        try
        {
            var chunker = new SpeechChunker(_output);
            IReadOnlyList<SpeechChunk> chunks = [.. chunker.Append(text), .. chunker.Complete()];
            await foreach (var audio in _textSpeech!.SynthesizeAsync(utterance.MessageId, chunks.ToAsyncEnumerable(), token)
                               .ConfigureAwait(false))
            {
                if (audio.Frame.SamplesPerChannel == 0)
                    continue;
                lock (_gate)
                {
                    if (_cut.Contains(utterance.MessageId))
                        break;
                    utterance.Received += audio.Frame.Duration;
                    if (!utterance.Frames.Writer.TryWrite(audio.Frame))
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: synthesizing {Id} failed.", _call.Call.Id, utterance.MessageId);
        }
        finally
        {
            utterance.Frames.Writer.TryComplete();
        }
    }

    private void Take(ChannelOutput output)
    {
        switch (output)
        {
            case ChannelOutput.Other { Source.Event: AssistantAudioDeltaEvent audio }:
                TakeAudio(audio);
                break;
            case ChannelOutput.TextDelta delta:
                string written;
                lock (_gate)
                    written = TextOf(delta.MessageId).Append(delta.Text).ToString();
                if (output.IsLive)
                    ShowWritten(delta.MessageId, written);
                break;
            case ChannelOutput.TextCompleted completed:
                if (output.IsLive)
                    ShowWritten(completed.MessageId, completed.Text);
                lock (_gate)
                {
                    TextOf(completed.MessageId).Clear().Append(completed.Text);
                    // Text the model did not speak (SayAsync: a greeting, a tool's words) is spoken with text to speech.
                    if (output.IsLive && _textSpeech is not null && !_withAudio.Contains(completed.MessageId) &&
                        !_cut.Contains(completed.MessageId) && !string.IsNullOrWhiteSpace(completed.Text))
                    {
                        _withAudio.Add(completed.MessageId);
                        SpeakTextLocked(completed.MessageId, completed.Text, isAnnouncement: false);
                    }
                }
                break;
            case ChannelOutput.TurnFinished or ChannelOutput.TurnFailed:
                // A turn's speech ends with the turn, final piece or not.
                lock (_gate)
                {
                    foreach (var utterance in _open.Values)
                        utterance.Frames.Writer.TryComplete();
                    _open.Clear();
                }
                break;
        }
    }

    private void TakeAudio(AssistantAudioDeltaEvent audio)
    {
        lock (_gate)
        {
            if (_cut.Contains(audio.MessageId))
                return;
            _withAudio.Add(audio.MessageId);
            if (!_open.TryGetValue(audio.MessageId, out var utterance))
            {
                if (audio.Audio.Length == 0 && audio.IsFinal)
                    return;
                utterance = new Utterance(audio.MessageId, FormatOf(audio.MediaType));
                _open[audio.MessageId] = utterance;
                _queue.Writer.TryWrite(utterance);
            }

            if (audio.Audio.Length >= sizeof(short))
            {
                var bytes = audio.Audio.Length - audio.Audio.Length % (sizeof(short) * utterance.Format.ChannelCount);
                var frame = new AudioFrame
                {
                    Data = audio.Audio.AsMemory(0, bytes),
                    Format = utterance.Format,
                    SamplesPerChannel = bytes / sizeof(short) / utterance.Format.ChannelCount
                };
                utterance.Received += frame.Duration;
                utterance.Frames.Writer.TryWrite(frame);
            }

            if (audio.IsFinal)
            {
                utterance.Frames.Writer.TryComplete();
                _open.Remove(audio.MessageId);
            }
        }
    }

    private async Task PlayAsync(CancellationToken cancellationToken)
    {
        await foreach (var utterance in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (_gate)
            {
                if (_cut.Contains(utterance.MessageId))
                {
                    utterance.Done();
                    continue;
                }
                _playing = utterance;
            }
            try
            {
                if (!await PlayOneAsync(utterance, cancellationToken).ConfigureAwait(false))
                    return;
            }
            finally
            {
                utterance.Done();
            }
        }
    }

    // Plays one message and handles its end; false once the call has ended.
    private async Task<bool> PlayOneAsync(Utterance utterance, CancellationToken cancellationToken)
    {
        if (utterance.IsAnnouncement)
            return await PlayAnnouncementAsync(utterance, cancellationToken).ConfigureAwait(false);
        _tracker.Start(utterance.MessageId);
        await PublishAsync(utterance.MessageId, new SpeechOutputStartedEvent(utterance.MessageId, _call.Call.Id), final: false)
            .ConfigureAwait(false);

        AudioPlaybackResult result;
        var capture = _call.ReplyAudio?.Begin(utterance.MessageId);
        try
        {
            var frames = StartingAsync(utterance, utterance.Frames.Reader.ReadAllAsync(cancellationToken));
            result = await _player.PlayAsync(capture?.Wrap(frames) ?? frames, cancellationToken)
                .ConfigureAwait(false);
            capture?.Finish(result.Played);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Canceled);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: playing message {MessageId} failed.", _call.Call.Id, utterance.MessageId);
            await PublishAsync(
                utterance.MessageId,
                new SpeechOutputFailedEvent(
                    utterance.MessageId,
                    _call.Call.Id,
                    SpeechFailures.Describe(exception, handler: null, SpeechFailures.PlaybackFailed)),
                final: true).ConfigureAwait(false);
            lock (_gate)
                _playing = null;
            _tracker.Stop(utterance.MessageId, new HeardText(utterance.MessageId, string.Empty, false, TimeSpan.Zero));
            return true;
        }

        bool cut;
        bool bargedIn;
        string text;
        TimeSpan received;
        lock (_gate)
        {
            _playing = null;
            if (ReferenceEquals(_paused, utterance))
                _paused = null;
            bargedIn = _cut.Contains(utterance.MessageId);
            cut = bargedIn || result.Outcome == AudioPlaybackOutcome.Cleared;
            text = _texts.TryGetValue(utterance.MessageId, out var builder) ? builder.ToString() : string.Empty;
            received = utterance.Received;
        }

        if (!cut && result.Outcome == AudioPlaybackOutcome.Completed)
        {
            _tracker.Stop(utterance.MessageId, new HeardText(utterance.MessageId, text, true, result.Played));
            // The live transcript ends with the whole message, then the speech is complete.
            await ShowAsync(utterance.MessageId, result.Played, text.TrimEnd()).ConfigureAwait(false);
            await PublishAsync(
                utterance.MessageId,
                new SpeechOutputCompletedEvent(utterance.MessageId, _call.Call.Id, result.Played),
                final: true).ConfigureAwait(false);
            return true;
        }

        var heard = HeardOf(text, result.Played, received);
        _tracker.Stop(utterance.MessageId, new HeardText(utterance.MessageId, heard, false, result.Played));
        await PublishAsync(
            utterance.MessageId,
            new SpeechOutputInterruptedEvent(utterance.MessageId, _call.Call.Id, result.Played, heard),
            final: true).ConfigureAwait(false);
        // Cut by barge-in, or by the call ending (hang-up, paused or not): the turn producing the speech is cancelled
        // first, then history keeps what the caller heard. The replacement waits behind the running turn, so it runs on
        // its own. Cut by someone else's clear, the turn goes on.
        var ended = cancellationToken.IsCancellationRequested ||
            result.Outcome is AudioPlaybackOutcome.CallEnded or AudioPlaybackOutcome.Canceled;
        var reason = ended ? "call ended" : bargedIn ? "barge-in" : null;
        lock (_gate)
            _replacements.Add(InterruptAndReplaceAsync(utterance.MessageId, heard, reason));
        return !cancellationToken.IsCancellationRequested;
    }

    // An announcement is no message: no events, nothing heard to keep, no turn to cancel.
    private async Task<bool> PlayAnnouncementAsync(Utterance utterance, CancellationToken cancellationToken)
    {
        try
        {
            await _player.PlayAsync(utterance.Frames.Reader.ReadAllAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: playing an announcement failed.", _call.Call.Id);
        }
        lock (_gate)
        {
            _playing = null;
            if (ReferenceEquals(_paused, utterance))
                _paused = null;
            _announcements.Remove(utterance);
        }
        return !cancellationToken.IsCancellationRequested;
    }

    // Notes when a message's first audio goes to the player: its played time counts from then.
    private async IAsyncEnumerable<AudioFrame> StartingAsync(Utterance utterance, IAsyncEnumerable<AudioFrame> frames)
    {
        await foreach (var frame in frames.ConfigureAwait(false))
        {
            utterance.TryStart(_clock);
            yield return frame;
        }
    }

    // With TranscriptTiming Spoken (the default), the text heard of the message playing, as it grows.
    private async Task ProgressAsync(CancellationToken cancellationToken)
    {
        if (_clock is null || _output.TranscriptTiming == VoiceTranscriptTiming.Generated)
            return;
        try
        {
            using var timer = new PeriodicTimer(ProgressInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                Utterance? playing;
                string text;
                TimeSpan received;
                lock (_gate)
                {
                    playing = _playing;
                    if (playing is null || playing.IsAnnouncement || !playing.Started || _isPaused)
                        continue;
                    text = _texts.TryGetValue(playing.MessageId, out var builder) ? builder.ToString() : string.Empty;
                    received = playing.Received;
                }
                var played = playing.PlayedNow(_clock);
                await ShowAsync(playing.MessageId, played, HeardOf(text, played, received)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // With TranscriptTiming Generated, the text as the model writes it.
    private void ShowWritten(string messageId, string text)
    {
        if (_output.TranscriptTiming != VoiceTranscriptTiming.Generated || string.IsNullOrWhiteSpace(text))
            return;
        TimeSpan played;
        lock (_gate)
        {
            if (_cut.Contains(messageId))
                return;
            played = _playing is { MessageId: var id } playing && id == messageId ? playing.PlayedNow(_clock) : TimeSpan.Zero;
        }
        _ = ShowAsync(messageId, played, text.TrimEnd());
    }

    // A progress event when the text grew: only more text is news.
    private async Task ShowAsync(string messageId, TimeSpan played, string text)
    {
        if (text.Length == 0)
            return;
        await _publish.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_finished.Contains(messageId) ||
                _shown.TryGetValue(messageId, out var shown) && shown.Length >= text.Length)
                return;
            _shown[messageId] = text;
            await _call.Events.PublishAsync(
                new SpeechOutputProgressEvent(messageId, _call.Call.Id, played, text), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: publishing the progress of {MessageId} failed.", _call.Call.Id, messageId);
        }
        finally
        {
            _publish.Release();
        }
    }

    // Publishes a message's speech event in order; nothing after its final event (completed, interrupted, failed).
    private async Task PublishAsync(string messageId, AgentEvent evt, bool final)
    {
        await _publish.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_finished.Contains(messageId))
                return;
            if (final)
            {
                _finished.Add(messageId);
                _shown.Remove(messageId);
            }
            await _call.Events.PublishAsync(evt, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: publishing {Event} failed.", _call.Call.Id, evt.GetType().Name);
        }
        finally
        {
            _publish.Release();
        }
    }

    private async Task InterruptAndReplaceAsync(string messageId, string heard, string? interruptReason)
    {
        if (interruptReason is not null)
            await InterruptTurnAsync(interruptReason).ConfigureAwait(false);
        await ReplaceAsync(messageId, heard).ConfigureAwait(false);
    }

    // Cancels the turn producing the speech, so it runs no tools and reads no more of the reply. The provider's response
    // goes on (the realtime abstraction cannot cancel it); the realtime executor marks it abandoned and the caller's next
    // turn reads it to its end before asking for another.
    private async Task InterruptTurnAsync(string reason)
    {
        try
        {
            await _call.Channel.InterruptAsync(
                reason.Replace(' ', '-') + "-" + Guid.NewGuid().ToString("N"), threadExecutionId: null, reason, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: interrupting the agent's turn ({Reason}) failed.", _call.Call.Id, reason);
        }
    }

    private async Task ReplaceAsync(string messageId, string heard)
    {
        try
        {
            await _call.Channel.ReplaceMessageAsync(messageId, heard, "heard").ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: replacing message {MessageId} with the heard text failed.",
                _call.Call.Id, messageId);
        }
    }

    /// <summary>
    /// The text heard: the share of the message's text that the played share of its audio covers, cut back to a word
    /// end. Text and audio stream together, so the audio received so far stands for the text received so far.
    /// </summary>
    internal static string HeardOf(string text, TimeSpan played, TimeSpan received)
    {
        if (text.Length == 0 || played <= TimeSpan.Zero || received <= TimeSpan.Zero)
            return string.Empty;
        var share = Math.Min(1.0, played / received);
        if (share >= 1.0)
            return text;
        var length = (int)Math.Floor(text.Length * share);
        while (length > 0 && length < text.Length && !char.IsWhiteSpace(text[length]))
            length--;
        return text[..length].TrimEnd();
    }

    private StringBuilder TextOf(string messageId)
    {
        if (!_texts.TryGetValue(messageId, out var builder))
            _texts[messageId] = builder = new StringBuilder();
        return builder;
    }

    // The model's audio format: PCM16 mono at the media type's rate, or the session's 24 kHz.
    private static AudioFormat FormatOf(string? mediaType)
        => new()
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            ChannelCount = 1,
            SampleRate = AudioContent.GetSampleRate(mediaType) ?? RealtimeCallSession.DefaultSampleRate
        };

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

    private sealed class Utterance(string messageId, AudioFormat format)
    {
        public string MessageId { get; } = messageId;

        public AudioFormat Format { get; } = format;

        public Pipe.Channel<AudioFrame> Frames { get; } = Pipe.Channel.CreateUnbounded<AudioFrame>(
            new Pipe.UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        private readonly TaskCompletionSource _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan Received { get; set; }

        private TimeSpan _startedAt;
        private int _started;

        /// <summary>Whether the message's first audio went to the player.</summary>
        public bool Started => Volatile.Read(ref _started) != 0;

        /// <summary>Notes the clock at the message's first audio; once.</summary>
        public void TryStart(Func<TimeSpan>? clock)
        {
            if (Started)
                return;
            _startedAt = clock?.Invoke() ?? TimeSpan.Zero;
            Volatile.Write(ref _started, 1);
        }

        /// <summary>How much of the message has played by the call's clock; zero without one or before it started.</summary>
        public TimeSpan PlayedNow(Func<TimeSpan>? clock)
        {
            if (clock is null || !Started)
                return TimeSpan.Zero;
            var played = clock() - _startedAt;
            return played < TimeSpan.Zero ? TimeSpan.Zero : played;
        }

        /// <summary>Text spoken that is not in the conversation (<see cref="ICallAnnouncer"/>).</summary>
        public bool IsAnnouncement { get; init; }

        /// <summary>How much had played at the pause point while paused; null when playing. Under the output's lock.</summary>
        public TimeSpan? PausedAt { get; set; }

        /// <summary>Completes once the message's end is handled (its replacement started, when cut).</summary>
        public Task Handled => _handled.Task;

        public void Done() => _handled.TrySetResult();
    }
}

/// <summary>What the caller heard of the realtime model's messages on this call.</summary>
internal sealed class RealtimePlaybackTracker : IPlaybackTracker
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
            return _heard.TryGetValue(messageId, out heard);
    }

    internal void Start(string messageId)
    {
        lock (_gate)
            _playing = messageId;
    }

    internal void Stop(string messageId, HeardText heard)
    {
        lock (_gate)
        {
            if (string.Equals(_playing, messageId, StringComparison.Ordinal))
                _playing = null;
            _heard[messageId] = heard;
        }
    }
}
