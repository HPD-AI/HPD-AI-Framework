#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Audio.Primitives;

namespace HPD.Calls;

/// <summary>Who holds a pause of a call's outbound playbacks; the playbacks resume once none does.</summary>
[Flags]
internal enum PlaybackPauseOwners
{
    None = 0,

    /// <summary><see cref="CallAudio.PauseAsync"/>, ended by <see cref="CallAudio.Resume"/> or a clear.</summary>
    Application = 1,

    /// <summary>The call kind's own pause, such as a SIP call this side holds.</summary>
    CallKind = 2
}

/// <summary>
/// What a call's listener has heard of its outbound audio (<see cref="CallAudio.Playback"/>): how much has played, how
/// much is still queued, marks that say when a point in the audio has played, and the changes as they happen.
/// </summary>
/// <remarks>
/// <para>
/// The playback timeline starts at zero when the call opens its outbound path (on connect, or for early media) and counts
/// only the call's own audio as it is sent or confirmed (<see cref="Accuracy"/>): silence a call kind sends on its own to
/// keep media flowing does not count, and neither do DTMF digits an RTP call sends as telephone events. A clear drops the
/// queued audio and the timeline continues from where the clear cut it off. When the call kind replaces or detaches its
/// outbound path, such as a new media session, the timeline continues from what had played; marks still pending resolve
/// as <see cref="AudioPlaybackMarkOutcome.Cleared"/> because the audio before them went with the old path.
/// </para>
/// <para>
/// Reading positions and placing marks is thread-safe. Tracking allocates nothing per frame; each mark allocates once.
/// </para>
/// </remarks>
public sealed class AudioPlayback
{
    /// <summary>The most marks that may wait at once on a call.</summary>
    public const int MaxPendingMarks = 256;

    private const int EventReaderCapacity = 128;

    private readonly object gate = new();
    private readonly List<AudioPlaybackMark> pending = [];
    private readonly List<Channel<AudioPlaybackEvent>> readers = [];
    private readonly List<PlaybackRun> runs = [];
    private readonly Action<AudioPlaybackEvent> countDropped;
    private IAudioPlaybackTracker? tracker;
    private Observer? observer;
    private long generation;
    private long offsetTicks;
    private long baseTicks;
    private long playedTicks;
    private int reserved;
    private bool ended;
    private long droppedEvents;
    private long clears;
    private AudioPlaybackClear lastClear;
    private PlaybackPauseOwners pauseOwners;
    private Task<AudioPlaybackPause>? pausing;
    private AudioPlaybackPause pausePoint;
    private int pauseClears;
    private bool pauseCutReported;
    private AudioPlaybackClear pauseCut;
    private long heldToDiscard;

    internal AudioPlayback() => countDropped = _ => Interlocked.Increment(ref droppedEvents);

    /// <summary>
    /// Gets the audio played since the call opened its outbound path: the playback timeline. With
    /// <see cref="AudioPlaybackAccuracy.Sent"/> it is what was handed to the network; with
    /// <see cref="AudioPlaybackAccuracy.CarrierConfirmed"/> what the carrier confirmed it played.
    /// </summary>
    public TimeSpan Played
    {
        get
        {
            Read(out long played, out _);
            return TimeSpan.FromTicks(played);
        }
    }

    /// <summary>Gets the audio written but not yet played: queued locally, or sent and not yet confirmed.</summary>
    public TimeSpan Queued
    {
        get
        {
            Read(out long played, out long written);
            return TimeSpan.FromTicks(Math.Max(0, written - played));
        }
    }

    /// <summary>Gets how the call knows what has played; <see cref="AudioPlaybackAccuracy.Sent"/> while it has no outbound path.</summary>
    public AudioPlaybackAccuracy Accuracy => Volatile.Read(ref tracker)?.PlaybackAccuracy ?? AudioPlaybackAccuracy.Sent;

    /// <summary>
    /// Gets a value indicating whether the outbound playbacks are paused (<see cref="CallAudio.PauseAsync"/>, or
    /// the call kind's own pause, such as a SIP call this side holds): they write nothing until the pause ends, and a
    /// playback started meanwhile waits too.
    /// </summary>
    public bool IsPaused
    {
        get
        {
            lock (gate)
            {
                return pauseOwners != PlaybackPauseOwners.None;
            }
        }
    }

    // A playback runs and no pause holds it.
    internal bool IsSending
    {
        get
        {
            lock (gate)
            {
                return runs.Count > 0 && pauseOwners == PlaybackPauseOwners.None;
            }
        }
    }

    /// <summary>Gets how many events <see cref="ReadEventsAsync"/> readers lost because they fell behind.</summary>
    public long DroppedEvents => Interlocked.Read(ref droppedEvents);

    /// <summary>
    /// Places a mark at the current end of the queued audio. Its <see cref="AudioPlaybackMark.Reached"/> completes with
    /// <see cref="AudioPlaybackMarkOutcome.Played"/> once everything written before it has played, at once when nothing is
    /// queued; marks resolve in the order of their positions.
    /// </summary>
    /// <remarks>
    /// On a carrier with marks the call sends a carrier mark at this point, and the mark resolves on the carrier's echo. A
    /// mark placed after the call ended resolves as <see cref="AudioPlaybackMarkOutcome.CallEnded"/>.
    /// </remarks>
    /// <param name="name">A name for the mark, kept for the application; it is not sent to the peer.</param>
    /// <exception cref="InvalidOperationException">256 marks (<see cref="MaxPendingMarks"/>) are already waiting.</exception>
    public AudioPlaybackMark Mark(string? name = null)
    {
        IAudioPlaybackTracker? current;
        long stamp;
        long offset;
        long origin;
        lock (gate)
        {
            if (ended)
            {
                var late = new AudioPlaybackMark(name, TimeSpan.FromTicks(playedTicks));
                late.Resolve(AudioPlaybackMarkOutcome.CallEnded);
                return late;
            }

            if (pending.Count + reserved >= MaxPendingMarks)
            {
                throw new InvalidOperationException(
                    $"{MaxPendingMarks} playback marks are already waiting; await or clear some before placing more.");
            }

            reserved++;
            current = tracker;
            stamp = generation;
            offset = offsetTicks;
            origin = baseTicks;
        }

        // Outside the lock: the sink may report progress to the observer while it places the mark.
        long position = current is null ? -1 : offset + (current.MarkPlaybackPosition().Ticks - origin);
        lock (gate)
        {
            reserved--;
            if (position < 0)
            {
                position = playedTicks;
            }

            var mark = new AudioPlaybackMark(name, TimeSpan.FromTicks(position));
            if (ended)
            {
                mark.Resolve(AudioPlaybackMarkOutcome.CallEnded);
            }
            else if (stamp != generation && position > playedTicks)
            {
                // The outbound path changed while the mark was placed; the audio before it went with the old path.
                mark.Resolve(AudioPlaybackMarkOutcome.Cleared);
            }
            else if (position <= playedTicks)
            {
                mark.Resolve(AudioPlaybackMarkOutcome.Played);
                PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.MarkReached, Position = mark.Position, Mark = mark });
            }
            else
            {
                // Positions grow, so the mark nearly always goes last; a racing mark is put in its place.
                int index = pending.Count;
                while (index > 0 && pending[index - 1].Position.Ticks > position)
                {
                    index--;
                }

                pending.Insert(index, mark);
            }

            return mark;
        }
    }

    /// <summary>
    /// Reads playback changes, from the moment of the call on, until the call closes: audio starting after silence, marks
    /// reached, clears with their cut, and the queue draining. Events come per change, never per frame. Any number of
    /// readers may read at once; each sees every change while it reads.
    /// </summary>
    /// <remarks>
    /// Each reader holds up to 128 unread events; beyond that its oldest unread event is dropped and counted in
    /// <see cref="DroppedEvents"/>. A reader that starts after the call closed ends at once.
    /// </remarks>
    /// <param name="cancellationToken">Stops reading.</param>
    public async IAsyncEnumerable<AudioPlaybackEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<AudioPlaybackEvent> channel = Channel.CreateBounded(
            new BoundedChannelOptions(EventReaderCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            countDropped);
        lock (gate)
        {
            if (ended)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                readers.Add(channel);
            }
        }

        try
        {
            await foreach (AudioPlaybackEvent change in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return change;
            }
        }
        finally
        {
            lock (gate)
            {
                readers.Remove(channel);
            }
        }
    }

    /// <summary>Gets the end of the written audio on the playback timeline.</summary>
    internal TimeSpan Written
    {
        get
        {
            Read(out _, out long written);
            return TimeSpan.FromTicks(written);
        }
    }

    /// <summary>
    /// Follows a new outbound path (or none): the timeline continues from what had played on the old one, the old path's
    /// queued audio counts as dropped, and marks still pending resolve as cleared.
    /// </summary>
    internal void Attach(IAudioPlaybackTracker? next)
    {
        IAudioPlaybackTracker? previous;
        long stamp;
        lock (gate)
        {
            if (ReferenceEquals(tracker, next))
            {
                return;
            }

            previous = tracker;
            stamp = generation;
        }

        long oldPlayed = 0;
        long oldWritten = 0;
        if (previous is not null)
        {
            previous.SetPlaybackObserver(null);
            previous.GetPlaybackPosition(out TimeSpan played, out TimeSpan written);
            oldPlayed = played.Ticks;
            oldWritten = written.Ticks;
        }

        long origin = 0;
        if (next is not null)
        {
            next.GetPlaybackPosition(out TimeSpan played, out _);
            origin = played.Ticks;
        }

        Observer? attached;
        lock (gate)
        {
            if (stamp != generation)
            {
                // Another attach won the race; it already moved the timeline.
                attached = null;
            }
            else
            {
                observer?.Detach();
                if (previous is not null)
                {
                    playedTicks = Math.Max(playedTicks, offsetTicks + (oldPlayed - baseTicks));
                }

                long discarded = previous is null ? 0 : Math.Max(0, offsetTicks + (oldWritten - baseTicks) - playedTicks);
                bool hadMarks = pending.Count > 0;
                ResolvePlayedLocked();
                ResolveAllLocked(AudioPlaybackMarkOutcome.Cleared);
                if (discarded > 0 || hadMarks)
                {
                    var cut = new AudioPlaybackClear(TimeSpan.FromTicks(playedTicks), TimeSpan.FromTicks(discarded));
                    PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Cleared, Position = cut.PlayedAt, Clear = cut });
                }

                generation++;
                tracker = next;
                offsetTicks = playedTicks;
                baseTicks = origin;
                attached = next is null || ended ? null : new Observer(this, generation);
                observer = attached;
            }
        }

        if (attached is not null)
        {
            next!.SetPlaybackObserver(attached);
        }
    }

    /// <summary>
    /// Clears the outbound path: running playbacks stop first, the path drops its queue and reports the cut, and pending
    /// marks resolve as cleared. A path that reports no cut (it keeps no queue, or has stopped) is cut where it stands.
    /// </summary>
    internal async ValueTask<AudioPlaybackClear> ClearAsync(IClearableAudioSink path, CancellationToken cancellationToken)
    {
        PlaybackRun[] stopping;
        long before;
        lock (gate)
        {
            stopping = [.. runs];
            before = clears;

            // A clear ends the application's pause with the playbacks it held; their held audio is discarded with the rest.
            pauseOwners &= ~PlaybackPauseOwners.Application;
            if (pauseOwners == PlaybackPauseOwners.None && pausing is null)
            {
                pausePoint = default;
            }

            heldToDiscard = 0;
            foreach (PlaybackRun run in stopping)
            {
                heldToDiscard += run.HeldTicks;
            }
        }

        foreach (PlaybackRun run in stopping)
        {
            run.MarkCleared();
        }

        Read(out _, out long writtenBefore);
        try
        {
            await path.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The clear did not happen (cancelled, or the path failed): the stopped playbacks end where they stand.
            lock (gate)
            {
                heldToDiscard = 0;
            }

            var standing = new AudioPlaybackClear(Played, TimeSpan.Zero);
            foreach (PlaybackRun run in stopping)
            {
                run.SetCut(standing);
            }

            throw;
        }

        AudioPlaybackClear cut;
        bool reported;
        lock (gate)
        {
            reported = clears != before;
            cut = lastClear;
        }

        if (!reported)
        {
            Read(out long played, out _);
            cut = new AudioPlaybackClear(TimeSpan.FromTicks(played), TimeSpan.FromTicks(Math.Max(0, writtenBefore - played)));
            lock (gate)
            {
                cut = ReportClearLocked(cut);
            }
        }

        foreach (PlaybackRun run in stopping)
        {
            run.SetCut(cut);
        }

        return cut;
    }

    /// <summary>Registers a playback so a clear stops it; <paramref name="ended"/> and <paramref name="cancellationToken"/> stop it too.</summary>
    internal PlaybackRun BeginRun(CancellationToken cancellationToken, CancellationToken ended, TimeProvider clock)
    {
        var run = new PlaybackRun(cancellationToken, ended, clock);
        lock (gate)
        {
            runs.Add(run);
            if (pauseOwners != PlaybackPauseOwners.None)
            {
                // Started during a pause: it waits for the pause to end, with nothing held.
                run.RequestPause();
            }
        }

        return run;
    }

    internal void EndRun(PlaybackRun run)
    {
        lock (gate)
        {
            runs.Remove(run);

            // The application's pause holds playbacks; once none is left it has nothing to hold.
            if (runs.Count == 0 && pausing is null)
            {
                pauseOwners &= ~PlaybackPauseOwners.Application;
                if (pauseOwners == PlaybackPauseOwners.None)
                {
                    pausePoint = default;
                }
            }
        }

        run.Dispose();
    }

    /// <summary>
    /// Pauses the running playbacks for <paramref name="owner"/>: they stop writing, <paramref name="path"/> drops what
    /// they queued, and each keeps the audio of its own that had not played, to send again on resume. With the pause
    /// already in effect it returns that pause's point. The application's pause with nothing playing does nothing.
    /// </summary>
    internal async Task<AudioPlaybackPause> PauseAsync(IClearableAudioSink? path, PlaybackPauseOwners owner, CancellationToken cancellationToken)
    {
        PlaybackRun[] targets;
        TaskCompletionSource<AudioPlaybackPause> pause;
        Task<AudioPlaybackPause>? join = null;
        lock (gate)
        {
            if (pauseOwners != PlaybackPauseOwners.None)
            {
                // Already paused, or pausing: this owner holds the same pause.
                pauseOwners |= owner;
                if (pausing is null)
                {
                    return pausePoint;
                }

                join = pausing;
                targets = [];
                pause = null!;
            }
            else if (ended || (owner == PlaybackPauseOwners.Application && runs.Count == 0))
            {
                targets = [];
                pause = null!;
            }
            else
            {
                pauseOwners = owner;
                targets = [.. runs];
                pause = new TaskCompletionSource<AudioPlaybackPause>(TaskCreationOptions.RunContinuationsAsynchronously);
                pausing = pause.Task;
            }
        }

        if (join is not null)
        {
            return await join.ConfigureAwait(false);
        }

        if (pause is null)
        {
            // Nothing playing (or the call ended): nothing pauses.
            return new AudioPlaybackPause(Played, TimeSpan.Zero, Paused: false);
        }

        AudioPlaybackPause point;
        try
        {
            point = await PauseCoreAsync(path, targets, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The path failed in a way the pause cannot account for: no pause is left in effect, and the playbacks go on.
            lock (gate)
            {
                pausing = null;
                pauseOwners = PlaybackPauseOwners.None;
                ResumeRunsLocked();
            }

            pause.TrySetException(exception);
            _ = pause.Task.Exception;
            throw;
        }

        pause.TrySetResult(point);
        return point;
    }

    /// <summary>
    /// Ends <paramref name="owner"/>'s pause. Once no owner holds the pause the playbacks resume: each sends the audio it
    /// held first and goes on, the timeline continuing from the pause point.
    /// </summary>
    /// <returns>True when <paramref name="owner"/> held the pause.</returns>
    internal bool Resume(PlaybackPauseOwners owner)
    {
        lock (gate)
        {
            if ((pauseOwners & owner) == 0)
            {
                return false;
            }

            pauseOwners &= ~owner;
            if (pauseOwners == PlaybackPauseOwners.None && pausing is null)
            {
                ResumeRunsLocked();
            }

            return true;
        }
    }

    private async Task<AudioPlaybackPause> PauseCoreAsync(IClearableAudioSink? path, PlaybackRun[] targets, CancellationToken cancellationToken)
    {
        // The playbacks stop writing first, so nothing they write lands behind the clear.
        foreach (PlaybackRun run in targets)
        {
            await run.RequestPause().ConfigureAwait(false);
        }

        // Only a path that tracks its own playback can say what of the queue had not played. A path that counts audio
        // as played once handed over is not cleared: what it queued plays out, and the pause falls at its end.
        IAudioPlaybackTracker? current = Volatile.Read(ref tracker);
        AudioPlaybackClear cut;
        Read(out long playedBefore, out long writtenBefore);
        if (targets.Length == 0 || path is null || current is null || current is ForwardedPlaybackTracker)
        {
            cut = new AudioPlaybackClear(TimeSpan.FromTicks(current is null ? playedBefore : writtenBefore), TimeSpan.Zero);
        }
        else
        {
            lock (gate)
            {
                pauseClears++;
                pauseCutReported = false;
            }

            bool cleared = true;
            bool reported;
            try
            {
                await path.ClearAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ObjectDisposedException)
            {
                // The clear did not happen: what was queued still plays, and the playbacks pause after it.
                cleared = false;
            }
            finally
            {
                lock (gate)
                {
                    pauseClears--;
                }
            }

            lock (gate)
            {
                reported = pauseCutReported;
                cut = pauseCut;
            }

            if (!cleared)
            {
                cut = new AudioPlaybackClear(TimeSpan.FromTicks(writtenBefore), TimeSpan.Zero);
            }
            else if (!reported)
            {
                Read(out long played, out _);
                cut = new AudioPlaybackClear(TimeSpan.FromTicks(played), TimeSpan.FromTicks(Math.Max(0, writtenBefore - played)));
            }
        }

        lock (gate)
        {
            // Each playback holds what of its own audio had not played, from the queue the clear dropped.
            long remaining = cut.Discarded.Ticks;
            long held = 0;
            foreach (PlaybackRun run in targets)
            {
                long played = Math.Clamp(cut.PlayedAt.Ticks - run.StartTicks, 0, Math.Max(0, run.WrittenTicks));
                long unplayed = Math.Max(0, run.WrittenTicks - played);
                long keep = Math.Min(Math.Min(unplayed, remaining), PlaybackRun.MaxHeldTicks);
                if (run.Hold(keep))
                {
                    remaining -= keep;
                    held += keep;
                }
            }

            pausePoint = new AudioPlaybackPause(cut.PlayedAt, TimeSpan.FromTicks(held), Paused: true);
            PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Paused, Position = cut.PlayedAt });
            pausing = null;
            if (runs.Count == 0)
            {
                pauseOwners &= ~PlaybackPauseOwners.Application;
            }

            if (pauseOwners == PlaybackPauseOwners.None)
            {
                // Resumed, or cleared, while the pause was being made.
                ResumeRunsLocked();
            }

            return pausePoint;
        }
    }

    private void ResumeRunsLocked()
    {
        bool any = false;
        foreach (PlaybackRun run in runs)
        {
            any |= run.Resume();
        }

        if (any || pausePoint.Paused)
        {
            PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Resumed, Position = TimeSpan.FromTicks(Math.Max(playedTicks, pausePoint.PausedAt.Ticks)) });
        }

        pausePoint = default;
    }

    /// <summary>The call ended: pending marks resolve as <see cref="AudioPlaybackMarkOutcome.CallEnded"/> and readers end.</summary>
    internal void OnCallEnded()
    {
        IAudioPlaybackTracker? current;
        Channel<AudioPlaybackEvent>[] closing;
        lock (gate)
        {
            if (ended)
            {
                return;
            }

            ended = true;
            ResolveAllLocked(AudioPlaybackMarkOutcome.CallEnded);
            observer?.Detach();
            observer = null;
            current = tracker;
            closing = [.. readers];
            readers.Clear();
        }

        current?.SetPlaybackObserver(null);
        foreach (Channel<AudioPlaybackEvent> reader in closing)
        {
            reader.Writer.TryComplete();
        }
    }

    // Reads the tracker outside the lock and maps it onto the call's timeline.
    private void Read(out long played, out long written)
    {
        IAudioPlaybackTracker? current;
        long offset;
        long origin;
        long known;
        lock (gate)
        {
            current = tracker;
            offset = offsetTicks;
            origin = baseTicks;
            known = playedTicks;
        }

        if (current is null)
        {
            played = written = known;
            return;
        }

        current.GetPlaybackPosition(out TimeSpan sinkPlayed, out TimeSpan sinkWritten);
        played = Math.Max(known, offset + (sinkPlayed.Ticks - origin));
        written = Math.Max(played, offset + (sinkWritten.Ticks - origin));
    }

    private void OnStarted(Observer source, TimeSpan position)
    {
        lock (gate)
        {
            if (source.IsCurrent)
            {
                long at = Math.Max(playedTicks, offsetTicks + (position.Ticks - baseTicks));
                PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Started, Position = TimeSpan.FromTicks(at) });
            }
        }
    }

    private void OnProgress(Observer source, TimeSpan played)
    {
        lock (gate)
        {
            if (source.IsCurrent)
            {
                AdvanceLocked(played);
            }
        }
    }

    private void OnDrained(Observer source, TimeSpan position)
    {
        lock (gate)
        {
            if (source.IsCurrent)
            {
                AdvanceLocked(position);
                PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Drained, Position = TimeSpan.FromTicks(playedTicks) });
            }
        }
    }

    private void OnCleared(Observer source, TimeSpan playedAt, TimeSpan discarded)
    {
        PlaybackRun[] stopping;
        AudioPlaybackClear cut;
        lock (gate)
        {
            if (!source.IsCurrent)
            {
                return;
            }

            AdvanceLocked(playedAt);
            cut = new AudioPlaybackClear(TimeSpan.FromTicks(playedTicks), discarded < TimeSpan.Zero ? TimeSpan.Zero : discarded);
            if (pauseClears > 0)
            {
                // A pause's own clear: the playbacks stay, paused, and their marks stay pending for the resent audio.
                pauseCut = cut;
                pauseCutReported = true;
                return;
            }

            cut = ReportClearLocked(cut);
            stopping = [.. runs];
        }

        // Cancellation callbacks run off this thread (CancelAsync), never under the sink's lock.
        foreach (PlaybackRun run in stopping)
        {
            run.MarkCleared();
            run.SetCut(cut);
        }
    }

    private void AdvanceLocked(TimeSpan sinkPlayed)
    {
        long at = offsetTicks + (sinkPlayed.Ticks - baseTicks);
        if (at > playedTicks)
        {
            playedTicks = at;
        }

        ResolvePlayedLocked();
    }

    private AudioPlaybackClear ReportClearLocked(AudioPlaybackClear cut)
    {
        if (heldToDiscard > 0)
        {
            // Paused playbacks held this audio back from the path; the clear discards it too.
            cut = cut with { Discarded = cut.Discarded + TimeSpan.FromTicks(heldToDiscard) };
            heldToDiscard = 0;
        }

        ResolvePlayedLocked();
        ResolveAllLocked(AudioPlaybackMarkOutcome.Cleared);
        lastClear = cut;
        clears++;
        PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Cleared, Position = cut.PlayedAt, Clear = cut });
        return cut;
    }

    private void ResolvePlayedLocked()
    {
        int reached = 0;
        while (reached < pending.Count && pending[reached].Position.Ticks <= playedTicks)
        {
            AudioPlaybackMark mark = pending[reached];
            mark.Resolve(AudioPlaybackMarkOutcome.Played);
            PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.MarkReached, Position = mark.Position, Mark = mark });
            reached++;
        }

        if (reached > 0)
        {
            pending.RemoveRange(0, reached);
        }
    }

    private void ResolveAllLocked(AudioPlaybackMarkOutcome outcome)
    {
        foreach (AudioPlaybackMark mark in pending)
        {
            mark.Resolve(outcome);
        }

        pending.Clear();
    }

    private void PublishLocked(in AudioPlaybackEvent change)
    {
        foreach (Channel<AudioPlaybackEvent> reader in readers)
        {
            reader.Writer.TryWrite(change);
        }
    }

    /// <summary>
    /// One <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/> in progress: what stops it, the cut of the
    /// clear that did, and its pause: whether it may write, the audio it holds to send again, and the signal to go on.
    /// </summary>
    internal sealed class PlaybackRun : IDisposable
    {
        /// <summary>The most audio a paused playback holds to send again: far more than the outbound path ever queues.</summary>
        public static readonly long MaxHeldTicks = TimeSpan.FromSeconds(1).Ticks;

        private readonly CancellationTokenSource stop;
        private readonly object cutGate = new();
        private readonly object pauseGate = new();
        private readonly List<CancellationTokenSource> retiredWakes = [];
        private TaskCompletionSource<AudioPlaybackClear>? cut;
        private CancellationTokenSource wake;
        private TaskCompletionSource? idle;
        private TaskCompletionSource? resumed;
        private bool paused;
        private bool writing;
        private bool disposed;
        private long heldTicks;
        private long writtenTicks;
        private long pauses;
        private readonly TimeProvider clock;
        private long pausedSince;
        private TimeSpan pausedBefore;

        public PlaybackRun(CancellationToken cancellationToken, CancellationToken ended, TimeProvider clock)
        {
            this.clock = clock;
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended);
            wake = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        }

        public CancellationToken Token => stop.Token;

        /// <summary>Gets a token that fires when the playback ends or pauses: its waits for the schedule and the drain use it.</summary>
        public CancellationToken WakeToken
        {
            get
            {
                lock (pauseGate)
                {
                    return disposed ? stop.Token : wake.Token;
                }
            }
        }

        /// <summary>Gets or sets where the playback started on the call's timeline.</summary>
        public long StartTicks { get; set; }

        /// <summary>Gets the playback's audio written to the outbound path, less what a pause holds.</summary>
        public long WrittenTicks => Interlocked.Read(ref writtenTicks);

        /// <summary>Gets the audio a pause holds for the playback to send again.</summary>
        public long HeldTicks
        {
            get
            {
                lock (pauseGate)
                {
                    return heldTicks;
                }
            }
        }

        /// <summary>Gets how many times the playback has paused; the playback waits out each, even one already resumed.</summary>
        public long Pauses => Interlocked.Read(ref pauses);

        /// <summary>Gets how long the playback has been paused in all, on the call's clock.</summary>
        public TimeSpan PausedTime
        {
            get
            {
                lock (pauseGate)
                {
                    return paused ? pausedBefore + clock.GetElapsedTime(pausedSince) : pausedBefore;
                }
            }
        }

        /// <summary>Gets a value indicating whether a clear stopped the playback.</summary>
        public bool Cleared => Volatile.Read(ref cut) is not null;

        /// <summary>Gets the clear's cut once it is known.</summary>
        public Task<AudioPlaybackClear> Cut => Volatile.Read(ref cut)?.Task ?? Task.FromResult(default(AudioPlaybackClear));

        public void AddWritten(TimeSpan duration) => Interlocked.Add(ref writtenTicks, duration.Ticks);

        /// <summary>
        /// Starts a write unless the playback is paused, or paused (and perhaps already resumed) since <paramref name="pausesSeen"/>
        /// pauses were waited out: the audio that pause held is sent again before anything else. <see cref="EndWrite"/> follows a
        /// true result.
        /// </summary>
        /// <param name="pausesSeen">The number of pauses the playback has waited out (<see cref="Pauses"/>).</param>
        public bool BeginWrite(long pausesSeen)
        {
            lock (pauseGate)
            {
                if (paused || pauses != pausesSeen)
                {
                    return false;
                }

                writing = true;
                return true;
            }
        }

        public void EndWrite()
        {
            TaskCompletionSource? done;
            lock (pauseGate)
            {
                writing = false;
                done = idle;
                idle = null;
            }

            done?.TrySetResult();
        }

        /// <summary>Pauses the playback: it writes nothing more, and the task completes once a write in progress is done.</summary>
        public Task RequestPause()
        {
            CancellationTokenSource? interrupt = null;
            Task done = Task.CompletedTask;
            lock (pauseGate)
            {
                if (disposed)
                {
                    return done;
                }

                if (!paused)
                {
                    paused = true;
                    pausedSince = clock.GetTimestamp();
                    Interlocked.Increment(ref pauses);
                    resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    interrupt = wake;
                }

                if (writing)
                {
                    idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    done = idle.Task;
                }
            }

            if (interrupt is not null)
            {
                // Callbacks run off this thread, never under the caller's lock.
                _ = interrupt.CancelAsync();
            }

            return done;
        }

        /// <summary>Holds <paramref name="ticks"/> of the playback's written audio to send again; false once it ended.</summary>
        public bool Hold(long ticks)
        {
            lock (pauseGate)
            {
                if (disposed || !paused)
                {
                    return false;
                }

                heldTicks += ticks;
                Interlocked.Add(ref writtenTicks, -ticks);
                return true;
            }
        }

        /// <summary>Takes the held audio, once the playback resumed, to send it again.</summary>
        public long TakeHeld()
        {
            lock (pauseGate)
            {
                long held = heldTicks;
                heldTicks = 0;
                return held;
            }
        }

        /// <summary>Waits until the pause ends; throws <see cref="OperationCanceledException"/> when the playback stops meanwhile.</summary>
        public Task WaitResumedAsync()
        {
            lock (pauseGate)
            {
                return (resumed?.Task ?? Task.CompletedTask).WaitAsync(stop.Token);
            }
        }

        /// <summary>Lets the playback go on; false when it was not paused.</summary>
        public bool Resume()
        {
            TaskCompletionSource? go;
            lock (pauseGate)
            {
                if (!paused || disposed)
                {
                    return false;
                }

                paused = false;
                pausedBefore += clock.GetElapsedTime(pausedSince);
                retiredWakes.Add(wake);
                wake = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                go = resumed;
                resumed = null;
            }

            go?.TrySetResult();
            return true;
        }

        public void MarkCleared()
        {
            lock (cutGate)
            {
                if (cut is not null)
                {
                    return;
                }

                Volatile.Write(ref cut, new TaskCompletionSource<AudioPlaybackClear>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            try
            {
                _ = stop.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The playback already ended.
            }
        }

        public void SetCut(AudioPlaybackClear value) => Volatile.Read(ref cut)?.TrySetResult(value);

        public void Dispose()
        {
            TaskCompletionSource? done;
            lock (pauseGate)
            {
                disposed = true;
                done = idle;
                idle = null;
            }

            // A pause waiting for this playback to stop writing goes on.
            done?.TrySetResult();
            wake.Dispose();
            foreach (CancellationTokenSource retired in retiredWakes)
            {
                retired.Dispose();
            }

            stop.Dispose();
        }
    }

    /// <summary>The observer handed to one attached tracker; it goes stale when the tracker is replaced or the call ends.</summary>
    private sealed class Observer(AudioPlayback owner, long generation) : IAudioPlaybackObserver
    {
        private volatile bool detached;

        // Read under the owner's lock.
        public bool IsCurrent => !detached && owner.generation == generation;

        public void Detach() => detached = true;

        public void OnPlaybackStarted(TimeSpan position) => owner.OnStarted(this, position);

        public void OnPlaybackProgress(TimeSpan played) => owner.OnProgress(this, played);

        public void OnPlaybackDrained(TimeSpan position) => owner.OnDrained(this, position);

        public void OnPlaybackCleared(TimeSpan playedAt, TimeSpan discarded) => owner.OnCleared(this, playedAt, discarded);
    }
}
