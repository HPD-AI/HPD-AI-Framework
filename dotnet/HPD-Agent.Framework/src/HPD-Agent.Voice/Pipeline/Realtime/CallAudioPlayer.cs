using HPD.Calls;
using HPD.Audio.Primitives;

namespace HPD.Agent.Voice.Pipeline.Realtime;

/// <summary>
/// Plays audio on the call through <c>Call.Audio.PlayAsync</c>, one playback at a time. The frames stream into the
/// playback as they come; the call converts them to its own format (PCM16 at 8 to 48 kHz is accepted). When the frames
/// fail part way, the audio already written plays out and <see cref="PlayAsync"/> then throws the frames' failure.
/// </summary>
/// <remarks>
/// <para>
/// A pause maps to <c>Call.Audio.PauseAsync</c> and <c>Call.Audio.Resume</c>. The call pauses only the
/// playbacks running, so a playback started while paused waits here, with its frames buffering, until the resume or a
/// clear.
/// </para>
/// <para>
/// One player serves a call, whatever speaks on it (outbound speech, a realtime leg). While the call is bridged to
/// another party (<see cref="HoldAsync"/>) the agent is not heard: the running playback is cleared and a playback
/// started meanwhile ends at once as cleared, having played nothing. When given a tap, every frame is passed to it as the
/// call reads it to play (paced, about 100 ms ahead of what the caller hears): the agent's side of a call recording.
/// </para>
/// </remarks>
/// <param name="call">The call.</param>
/// <param name="played">Gets each frame as the call reads it to play; null for none.</param>
internal sealed class CallAudioPlayer(Call call, Action<AudioFrame>? played = null) : ISpeechPlayer
{
    private bool _held;

    /// <summary>Whether the agent is held off the call (bridged).</summary>
    public bool IsHeld
    {
        get
        {
            lock (_gate)
                return _held;
        }
    }

    /// <summary>
    /// Holds the agent off the call: clears what plays and plays nothing until <see cref="Release"/>. A paused playback
    /// waiting here ends as cleared.
    /// </summary>
    public async ValueTask HoldAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            _held = true;
        await ClearAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends <see cref="HoldAsync"/>: playbacks play again.</summary>
    public void Release()
    {
        lock (_gate)
            _held = false;
    }

    private const int BufferedFrames = 512;
    private readonly object _gate = new();
    private int _playing;
    private bool _paused;
    private TaskCompletionSource<bool> _unpaused = NewSignal();
    private TimeSpan _startedAt;
    private bool _running;

    public async ValueTask<SpeechPlayerPause> PauseAsync(CancellationToken cancellationToken)
    {
        TimeSpan startedAt;
        bool running;
        lock (_gate)
        {
            _paused = true;
            startedAt = _startedAt;
            running = _running;
        }
        var pause = await call.Audio.PauseAsync(cancellationToken).ConfigureAwait(false);
        if (!running || !pause.Paused)
            return new SpeechPlayerPause(TimeSpan.Zero, false);
        var played = pause.PausedAt - startedAt;
        return new SpeechPlayerPause(played < TimeSpan.Zero ? TimeSpan.Zero : played, true);
    }

    public bool Resume()
    {
        TaskCompletionSource<bool> unpaused;
        lock (_gate)
        {
            if (!_paused)
                return false;
            _paused = false;
            unpaused = _unpaused;
            _unpaused = NewSignal();
        }
        unpaused.TrySetResult(true);
        call.Audio.Resume();
        return true;
    }

    public async Task<AudioPlaybackResult> PlayAsync(IAsyncEnumerable<AudioFrame> audio, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _playing, 1) == 1)
            throw new InvalidOperationException("Another playback is running on the call.");
        try
        {
            // Feeding stops when the playback ends, however it ends.
            using var feeding = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var frames = audio.GetAsyncEnumerator(feeding.Token);
            try
            {
                if (!await frames.MoveNextAsync().ConfigureAwait(false))
                    return new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Completed);

                await using var pipe = new BoundedAudioFramePipe(frames.Current.Format, BufferedFrames);
                await pipe.WriteAsync(frames.Current, cancellationToken).ConfigureAwait(false);
                var feed = FeedAsync(frames, pipe, feeding.Token);
                try
                {
                    return await StartAsync(pipe, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await feeding.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await feed.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // The playback ended first: cleared, cancelled or the call ended.
                    }
                }
            }
            finally
            {
                await frames.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
                _running = false;
            Volatile.Write(ref _playing, 0);
        }
    }

    public ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> unpaused;
        lock (_gate)
        {
            _paused = false;
            unpaused = _unpaused;
            _unpaused = NewSignal();
        }
        // A playback waiting for the resume ends cleared, having played nothing.
        unpaused.TrySetResult(false);
        return call.Audio.ClearAsync(cancellationToken);
    }

    // Starts the call's playback, after the pause when paused and once the call sends. The check and the start are one step
    // under the lock, so a pause either sees the playback running (and the call pauses it) or holds it here.
    private async Task<AudioPlaybackResult> StartAsync(BoundedAudioFramePipe pipe, CancellationToken cancellationToken)
    {
        var refusedWhileSending = false;
        while (true)
        {
            Task<bool> unpaused;
            Task<AudioPlaybackResult>? playing = null;
            var waitsForSend = false;
            lock (_gate)
            {
                if (_held)
                    return new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Cleared);
                if (!_paused)
                {
                    _startedAt = call.Audio.Playback.Played;
                    try
                    {
                        playing = call.Audio.PlayAsync(played is null ? pipe : new TappedSource(pipe, played), cancellationToken);
                        _running = true;
                    }
                    catch (CallException) when (call.End is null && (!call.Audio.State.CanSend || !refusedWhileSending))
                    {
                        // The call stopped sending for a while: the speech waits for it, as it waits out a pause. When it sends
                        // again by now, that came just after the refusal and the next try plays. A second refusal of a call that
                        // sends is another matter (the call is ending), and is thrown.
                        waitsForSend = true;
                        refusedWhileSending = call.Audio.State.CanSend;
                    }
                }
                unpaused = _unpaused.Task;
            }
            if (playing is not null)
                return await playing.ConfigureAwait(false);
            var ended = call.WaitForEndAsync(cancellationToken);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sends = waitsForSend ? SendsAsync(waiting.Token) : null;
            var first = sends is null
                ? await Task.WhenAny(unpaused, ended).ConfigureAwait(false)
                : await Task.WhenAny(unpaused, ended, sends).ConfigureAwait(false);
            await waiting.CancelAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // The states of an ended call end too, so either task may be the one that saw the end.
            if (first == ended || call.End is not null)
            {
                await ended.ConfigureAwait(false); // throws when cancelled
                return new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.CallEnded);
            }
            if (first == unpaused && !await unpaused.ConfigureAwait(false))
                return new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Cleared);
        }
    }

    // Completes once the call sends audio, or ends.
    private async Task SendsAsync(CancellationToken cancellationToken)
    {
        await foreach (var state in call.Audio.ReadStatesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (state.CanSend)
                return;
        }
    }

    /// <summary>A source that shows each frame read from it to a tap; the caller keeps ownership of the inner source.</summary>
    private sealed class TappedSource(IAudioSource inner, Action<AudioFrame> tap) : IAudioSource
    {
        public AudioFormat Format => inner.Format;

        public bool CanChangeFormat => inner.CanChangeFormat;

        public AudioSourceState State => inner.State;

        public bool TryRead(out AudioFrame frame)
        {
            if (!inner.TryRead(out frame))
                return false;
            Tap(frame);
            return true;
        }

        public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (result.HasFrame)
                Tap(result.Frame);
            return result;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Tap(in AudioFrame frame)
        {
            try
            {
                tap(frame);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A recording failure never stops the speech.
            }
        }
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Feeds the frames into the playback. When the frames fail, the pipe still completes, so the playback ends after the
    // audio written so far instead of waiting for frames that never come; PlayAsync then throws the failure.
    private static async Task FeedAsync(
        IAsyncEnumerator<AudioFrame> frames,
        BoundedAudioFramePipe pipe,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await frames.MoveNextAsync().ConfigureAwait(false))
                await pipe.WriteAsync(frames.Current, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Not awaited: the completion waits for the playback to drain the pipe, and the playback is awaited above.
            _ = pipe.CompleteAsync(CancellationToken.None).AsTask()
                .ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            throw;
        }
        await pipe.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
