#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Audio.Primitives;

namespace HPD.Audio.Calls;

/// <summary>
/// What a call's listener has heard of its outbound audio (<see cref="AudioCall.Playback"/>): how much has played, how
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
public sealed class AudioCallPlayback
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

    internal AudioCallPlayback() => countDropped = _ => Interlocked.Increment(ref droppedEvents);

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
                ReportClearLocked(cut);
            }
        }

        foreach (PlaybackRun run in stopping)
        {
            run.SetCut(cut);
        }

        return cut;
    }

    /// <summary>Registers a playback so a clear stops it; <paramref name="ended"/> and <paramref name="cancellationToken"/> stop it too.</summary>
    internal PlaybackRun BeginRun(CancellationToken cancellationToken, CancellationToken ended)
    {
        var run = new PlaybackRun(cancellationToken, ended);
        lock (gate)
        {
            runs.Add(run);
        }

        return run;
    }

    internal void EndRun(PlaybackRun run)
    {
        lock (gate)
        {
            runs.Remove(run);
        }

        run.Dispose();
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
            ReportClearLocked(cut);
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

    private void ReportClearLocked(AudioPlaybackClear cut)
    {
        ResolvePlayedLocked();
        ResolveAllLocked(AudioPlaybackMarkOutcome.Cleared);
        lastClear = cut;
        clears++;
        PublishLocked(new AudioPlaybackEvent { Kind = AudioPlaybackEventKind.Cleared, Position = cut.PlayedAt, Clear = cut });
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

    /// <summary>One <see cref="AudioCall.PlayAsync(IAudioSource, CancellationToken)"/> in progress: what stops it, and the cut of the clear that did.</summary>
    internal sealed class PlaybackRun : IDisposable
    {
        private readonly CancellationTokenSource stop;
        private readonly object cutGate = new();
        private TaskCompletionSource<AudioPlaybackClear>? cut;

        public PlaybackRun(CancellationToken cancellationToken, CancellationToken ended) =>
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended);

        public CancellationToken Token => stop.Token;

        /// <summary>Gets a value indicating whether a clear stopped the playback.</summary>
        public bool Cleared => Volatile.Read(ref cut) is not null;

        /// <summary>Gets the clear's cut once it is known.</summary>
        public Task<AudioPlaybackClear> Cut => Volatile.Read(ref cut)?.Task ?? Task.FromResult(default(AudioPlaybackClear));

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

        public void Dispose() => stop.Dispose();
    }

    /// <summary>The observer handed to one attached tracker; it goes stale when the tracker is replaced or the call ends.</summary>
    private sealed class Observer(AudioCallPlayback owner, long generation) : IAudioPlaybackObserver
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
