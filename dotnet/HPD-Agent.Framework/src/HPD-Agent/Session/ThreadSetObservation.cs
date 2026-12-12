using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using HPD.Agent.Serialization;
using HPD.Events;

namespace HPD.Agent;

/// <summary>The threads one observation covers: every thread of a session, or a thread hierarchy.</summary>
public sealed record ThreadSetScope
{
    private ThreadSetScope(string sessionId, ThreadKey? anchor, AgentEventHierarchy hierarchy)
    {
        SessionId = sessionId;
        Anchor = anchor;
        Hierarchy = hierarchy;
    }

    /// <summary>Every thread of the session, including threads created while it is observed.</summary>
    public static ThreadSetScope Session(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return new ThreadSetScope(sessionId, null, AgentEventHierarchy.ThreadAndDescendants);
    }

    /// <summary>The threads selected beneath <paramref name="anchor"/>, found from the parents threads store.</summary>
    /// <remarks>Replay reads the anchor's session; a descendant stored in another session is seen from its first live event.</remarks>
    public static ThreadSetScope Thread(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ThreadAndDescendants)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(anchor.SessionId, nameof(anchor));
        ArgumentException.ThrowIfNullOrWhiteSpace(anchor.ThreadId, nameof(anchor));
        if (!Enum.IsDefined(hierarchy))
            throw new ArgumentOutOfRangeException(nameof(hierarchy), hierarchy, "Unknown agent event hierarchy.");
        return new ThreadSetScope(anchor.SessionId, anchor, hierarchy);
    }

    /// <summary>The session observed, or the anchor's session.</summary>
    public string SessionId { get; }

    /// <summary>The hierarchy's anchor; null for a session scope.</summary>
    public ThreadKey? Anchor { get; }

    /// <summary>The threads selected relative to <see cref="Anchor"/>; unused for a session scope.</summary>
    public AgentEventHierarchy Hierarchy { get; }

    internal IEventDeliveryPolicy CreatePolicy() => Anchor is { } anchor
        ? new AgentHierarchyDeliveryPolicy(anchor, Hierarchy)
        : new AgentSessionDeliveryPolicy(SessionId);

    internal bool Includes(IReadOnlyList<ThreadKey> path) => Anchor is { } anchor
        ? AgentHierarchyDeliveryPolicy.Includes(path, anchor, Hierarchy)
        : string.Equals(path[^1].SessionId, SessionId, StringComparison.Ordinal);
}

/// <summary>Where a <see cref="ThreadSetObservation"/> starts reading.</summary>
public abstract record ThreadSetReadStart
{
    private ThreadSetReadStart() { }

    /// <summary>Replays every thread in scope from its first event, then follows live events.</summary>
    public static ThreadSetReadStart Beginning { get; } = new FromCursor(ThreadSetCursor.Start);

    /// <summary>
    /// Only events published after the observation was opened; nothing is replayed. A message already streaming
    /// when the observation was opened is read from where it was.
    /// </summary>
    public static ThreadSetReadStart Live { get; } = new LiveOnly();

    /// <summary>Replays what follows <paramref name="cursor"/>, then follows live events.</summary>
    public static ThreadSetReadStart After(ThreadSetCursor cursor) =>
        new FromCursor(cursor ?? throw new ArgumentNullException(nameof(cursor)));

    /// <summary>True when this start reads only events published after the observation was opened.</summary>
    public bool IsLive => this is LiveOnly;

    /// <summary>Gets the cursor a replay starts after; false for <see cref="Live"/>.</summary>
    public bool TryGetCursor(out ThreadSetCursor cursor)
    {
        if (this is FromCursor from)
        {
            cursor = from.Cursor;
            return true;
        }
        cursor = ThreadSetCursor.Start;
        return false;
    }

    internal sealed record FromCursor(ThreadSetCursor Cursor) : ThreadSetReadStart;

    internal sealed record LiveOnly : ThreadSetReadStart;
}

/// <summary>One event read by a <see cref="ThreadSetObservation"/>.</summary>
/// <param name="Delivery">The event and its route.</param>
/// <param name="IsLive">False for an event replayed from before the observation began; true for every later event.</param>
/// <param name="Cursor">The position after this event. Resuming from it reads only what follows.</param>
public sealed record ThreadSetDelivery(AgentEventDelivery Delivery, bool IsLive, ThreadSetCursor Cursor);

/// <summary>
/// Reads a set of threads as one stream of events with their routes and cursors: replayed and then live, or live
/// only. <see cref="ThreadSetObservation"/> reads them in-process; a remote client can provide the same reader over
/// the hosted event stream.
/// </summary>
/// <remarks>
/// An observation is read once. Disposing it stops observation without affecting execution. A reader that falls
/// behind the live events gets <see cref="ThreadSetObservationFellBehindException"/> and resumes from the last cursor
/// it read with a new observation.
/// </remarks>
public interface IThreadSetObservation : IAsyncDisposable
{
    /// <summary>The threads observed.</summary>
    ThreadSetScope Scope { get; }

    /// <summary>The codec that encodes and decodes the observed events.</summary>
    AgentEventCodec EventCodec { get; }

    /// <summary>Reads the threads from <paramref name="from"/>, then their live events, until cancelled or disposed.</summary>
    /// <param name="from">Where to start; null is <see cref="ThreadSetReadStart.Beginning"/>.</param>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <exception cref="InvalidOperationException">The observation was already read.</exception>
    /// <exception cref="ThreadSetObservationFellBehindException">The reader fell behind the live events.</exception>
    IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
        ThreadSetReadStart? from = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads a set of threads as one stream of events with their routes and cursors: replayed from a
/// <see cref="ThreadSetCursor"/> and then live, with no event twice and none missed, or live only.
/// </summary>
/// <remarks>
/// <para>Live events are collected from the moment the observation is opened. Reading first replays each thread in
/// scope up to its journal head, listing the threads again until a pass finds no new one, so threads created during
/// replay are replayed too. It then reads the live events: a committed event at or before a thread's position is
/// skipped, and one past a gap is preceded by the missing events read from the journal. Threads created later are
/// seen from their first live event, with their earlier events read from the journal.</para>
/// <para>Read from <see cref="ThreadSetReadStart.Live"/>, nothing is replayed or filled in: each thread is read from its
/// first event published after the observation was opened.</para>
/// <para>Text and reasoning are read live as uncommitted chunks. When their message ends, the journal holds them again
/// as one stored delta; a reader that read the chunks live does not read that delta again.</para>
/// <para>Order is kept per thread; threads are not interleaved in any promised order. Disposing stops observation
/// without affecting execution.</para>
/// <para>A reader that falls behind the live events does not slow execution: once its buffer is full, reading throws
/// <see cref="ThreadSetObservationFellBehindException"/> after the events already buffered. Open a new observation and
/// read it after the last cursor read; committed events are read again from the journal.</para>
/// </remarks>
public sealed class ThreadSetObservation : IThreadSetObservation
{
    private readonly ISessionStore _store;
    private readonly DeliveryInbox<AgentEventDelivery> _live;
    private int _read;

    internal ThreadSetObservation(ISessionStore store, ThreadSetScope scope, DeliveryInbox<AgentEventDelivery> live)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _live = live ?? throw new ArgumentNullException(nameof(live));
    }

    /// <summary>The threads observed.</summary>
    public ThreadSetScope Scope { get; }

    /// <summary>The codec of the store the threads are read from.</summary>
    public AgentEventCodec EventCodec => _store.EventCodec;

    /// <summary>Reads the threads from <paramref name="from"/>, then their live events, until cancelled or disposed.</summary>
    /// <param name="from">Where to start; null is <see cref="ThreadSetReadStart.Beginning"/>.</param>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <exception cref="InvalidOperationException">The observation was already read.</exception>
    /// <exception cref="ThreadCursorConflictException">The cursor is past a thread's journal head.</exception>
    /// <exception cref="ThreadSetObservationFellBehindException">The reader fell behind the live events.</exception>
    public IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
        ThreadSetReadStart? from = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _read, 1) != 0)
            throw new InvalidOperationException("An observation can be read once.");
        return (from ?? ThreadSetReadStart.Beginning) switch
        {
            ThreadSetReadStart.FromCursor start => ReadCoreAsync(start.Cursor, replay: true, cancellationToken),
            _ => ReadCoreAsync(ThreadSetCursor.Start, replay: false, cancellationToken)
        };
    }

    /// <summary>Stops observation without affecting execution.</summary>
    public ValueTask DisposeAsync() => _live.DisposeAsync();

    private async IAsyncEnumerable<ThreadSetDelivery> ReadCoreAsync(
        ThreadSetCursor cursor,
        bool replay,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var lineage = new StoredLineage(_store);
        var replayed = new HashSet<ThreadKey>();
        // Messages still open whose start this read took from history, per thread. A read that opened while such a
        // message was under way missed its early chunks: it drops the message's live chunks and reads its stored
        // deltas, so the text arrives whole.
        var fromHistory = new Dictionary<ThreadKey, HashSet<string>>();
        // Messages whose end was replayed from history. A live chunk of one can still be in the inbox, published
        // before the replay reached the message's end; it is stale, because the stored deltas were already read.
        var endedInHistory = new Dictionary<ThreadKey, HashSet<string>>();
        while (replay && await ListUnreplayedAsync(lineage, replayed, cancellationToken).ConfigureAwait(false) is { Count: > 0 } threads)
        {
            foreach (var thread in threads)
            {
                replayed.Add(thread);
                var head = await _store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
                if (head is null)
                    continue;
                if (head.ThreadSequenceNumber < cursor[thread].SequenceNumber)
                    throw new ThreadCursorConflictException(thread, cursor[thread], head.Cursor);
                if (head.ThreadSequenceNumber == cursor[thread].SequenceNumber)
                    continue;
                var path = await lineage.PathAsync(thread, cancellationToken).ConfigureAwait(false);
                await foreach (var batch in _store.ReadThreadEventsAsync(
                                   thread,
                                   new ThreadEventReadRequest(cursor[thread], head.ThreadSequenceNumber),
                                   cancellationToken).ConfigureAwait(false))
                {
                    foreach (var evt in batch.Events)
                    {
                        cursor = cursor.With(thread, new ThreadJournalCursor(evt.ThreadSequenceNumber));
                        TrackMessage(fromHistory, thread, evt);
                        RememberEnd(endedInHistory, thread, evt);
                        yield return new ThreadSetDelivery(
                            new AgentEventDelivery(evt, new AgentEventRoute(thread, path, evt.ThreadExecutionId)),
                            IsLive: false,
                            cursor);
                    }
                }
            }
        }

        // Messages whose chunks were read live, per thread: their stored deltas are not read again.
        var streamed = new Dictionary<ThreadKey, HashSet<string>>();
        var reader = _live.Reader;
        while (await WaitForLiveAsync(reader, cursor, cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var delivery))
            {
                var sequence = delivery.Event.ThreadSequenceNumber;
                if (sequence <= 0)
                {
                    if (DeltaMessageId(delivery.Event) is { } streamedId)
                    {
                        if (fromHistory.TryGetValue(delivery.Route.Origin, out var partial) && partial.Contains(streamedId))
                            continue;
                        if (endedInHistory.TryGetValue(delivery.Route.Origin, out var ended) && ended.Contains(streamedId))
                            continue;
                        if (!streamed.TryGetValue(delivery.Route.Origin, out var messages))
                            streamed[delivery.Route.Origin] = messages = new HashSet<string>(StringComparer.Ordinal);
                        messages.Add(streamedId);
                    }
                    yield return new ThreadSetDelivery(delivery, IsLive: true, cursor);
                    continue;
                }

                var origin = delivery.Route.Origin;
                if (!replay && !cursor.Positions.ContainsKey(origin))
                {
                    // Live only: a thread is read from the first event seen of it, with nothing filled in before.
                    cursor = cursor.With(origin, new ThreadJournalCursor(sequence));
                    yield return new ThreadSetDelivery(delivery, IsLive: true, cursor);
                    continue;
                }
                var position = cursor[origin];
                if (sequence <= position.SequenceNumber)
                    continue;
                if (sequence > position.SequenceNumber + 1)
                {
                    // Events committed while this thread was not followed, delivered out of order, or the stored
                    // deltas of a message that just ended.
                    streamed.TryGetValue(origin, out var messages);
                    var path = await lineage.PathAsync(origin, cancellationToken).ConfigureAwait(false);
                    await foreach (var batch in _store.ReadThreadEventsAsync(
                                       origin,
                                       new ThreadEventReadRequest(position, sequence - 1),
                                       cancellationToken).ConfigureAwait(false))
                    {
                        foreach (var evt in batch.Events)
                        {
                            cursor = cursor.With(origin, new ThreadJournalCursor(evt.ThreadSequenceNumber));
                            if (messages is not null && DeltaMessageId(evt) is { } messageId && messages.Contains(messageId))
                                continue;
                            Forget(fromHistory, origin, evt);
                            yield return new ThreadSetDelivery(
                                new AgentEventDelivery(evt, new AgentEventRoute(origin, path, evt.ThreadExecutionId)),
                                IsLive: true,
                                cursor);
                        }
                    }
                    streamed.Remove(origin);
                }

                cursor = cursor.With(origin, new ThreadJournalCursor(sequence));
                Forget(fromHistory, origin, delivery.Event);
                yield return new ThreadSetDelivery(delivery, IsLive: true, cursor);
            }
        }
    }

    /// <summary>Remembers the message an end event closes, so its late live chunks are dropped.</summary>
    private static void RememberEnd(Dictionary<ThreadKey, HashSet<string>> ended, ThreadKey thread, AgentEvent evt)
    {
        var id = evt switch
        {
            TextMessageEndEvent end => end.MessageId,
            ReasoningMessageEndEvent end => end.MessageId,
            _ => null
        };
        if (id is null)
            return;
        if (!ended.TryGetValue(thread, out var messages))
            ended[thread] = messages = new HashSet<string>(StringComparer.Ordinal);
        messages.Add(id);
    }

    /// <summary>Forgets a message at its end.</summary>
    private static void Forget(Dictionary<ThreadKey, HashSet<string>> started, ThreadKey thread, AgentEvent evt)
    {
        if (evt is TextMessageEndEvent or ReasoningMessageEndEvent)
            TrackMessage(started, thread, evt);
    }

    /// <summary>Remembers a message whose start is delivered, and forgets it at its end.</summary>
    private static void TrackMessage(Dictionary<ThreadKey, HashSet<string>> started, ThreadKey thread, AgentEvent evt)
    {
        switch (evt)
        {
            case TextMessageStartEvent { MessageId: { } id }:
                Add(id);
                break;
            case ReasoningMessageStartEvent { MessageId: { } id }:
                Add(id);
                break;
            case TextMessageEndEvent end:
                Remove(end.MessageId);
                break;
            case ReasoningMessageEndEvent end:
                Remove(end.MessageId);
                break;
        }

        void Add(string id)
        {
            if (!started.TryGetValue(thread, out var messages))
                started[thread] = messages = new HashSet<string>(StringComparer.Ordinal);
            messages.Add(id);
        }

        void Remove(string id)
        {
            if (started.TryGetValue(thread, out var messages))
                messages.Remove(id);
        }
    }

    private static async ValueTask<bool> WaitForLiveAsync(
        System.Threading.Channels.ChannelReader<AgentEventDelivery> reader,
        ThreadSetCursor cursor,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (EventInboxOverflowException overflow)
        {
            throw new ThreadSetObservationFellBehindException(cursor, overflow);
        }
    }

    /// <summary>The message a text or reasoning delta belongs to; null for any other event.</summary>
    private static string? DeltaMessageId(AgentEvent delta) => delta switch
    {
        TextDeltaEvent text => text.MessageId,
        ReasoningDeltaEvent reasoning => reasoning.MessageId,
        _ => null
    };

    /// <summary>The threads in scope not yet replayed, oldest first.</summary>
    private async Task<List<ThreadKey>> ListUnreplayedAsync(
        StoredLineage lineage,
        HashSet<ThreadKey> replayed,
        CancellationToken cancellationToken)
    {
        var descriptors = new List<ThreadDescriptor>();
        await foreach (var descriptor in _store.ListThreadsAsync(Scope.SessionId, new ThreadListRequest(), cancellationToken)
                           .ConfigureAwait(false))
        {
            lineage.Remember(descriptor);
            if (!replayed.Contains(descriptor.Key))
                descriptors.Add(descriptor);
        }

        var threads = new List<ThreadKey>(descriptors.Count);
        foreach (var descriptor in descriptors
                     .OrderBy(static descriptor => descriptor.CreatedAt)
                     .ThenBy(static descriptor => descriptor.Key.ThreadId, StringComparer.Ordinal))
        {
            if (Scope.Includes(await lineage.PathAsync(descriptor.Key, cancellationToken).ConfigureAwait(false)))
                threads.Add(descriptor.Key);
        }
        return threads;
    }

    /// <summary>Root-to-thread paths from the parents threads store, each thread read once.</summary>
    private sealed class StoredLineage(ISessionStore store)
    {
        private readonly Dictionary<ThreadKey, ThreadKey?> _parents = [];
        private readonly Dictionary<ThreadKey, ImmutableArray<ThreadKey>> _paths = [];

        internal void Remember(ThreadDescriptor descriptor) => _parents.TryAdd(descriptor.Key, descriptor.Parent);

        internal async ValueTask<ImmutableArray<ThreadKey>> PathAsync(ThreadKey thread, CancellationToken cancellationToken)
        {
            if (_paths.TryGetValue(thread, out var known))
                return known;
            var reversed = new List<ThreadKey> { thread };
            var current = thread;
            while (true)
            {
                if (!_parents.TryGetValue(current, out var parent))
                {
                    parent = (await store.GetThreadAsync(current, cancellationToken).ConfigureAwait(false))?.Parent;
                    _parents[current] = parent;
                }
                if (parent is not { } next)
                    break;
                if (reversed.Contains(next))
                    throw new InvalidOperationException("A cycle was detected in persisted runtime thread lineage.");
                reversed.Add(next);
                current = next;
            }
            reversed.Reverse();
            var path = reversed.ToImmutableArray();
            _paths[thread] = path;
            return path;
        }
    }
}

/// <summary>
/// Ends a <see cref="ThreadSetObservation"/> whose reader fell behind its live events. Execution was not slowed; open a
/// new observation and read it after <see cref="Cursor"/>.
/// </summary>
public sealed class ThreadSetObservationFellBehindException : InvalidOperationException
{
    /// <summary>Initializes the exception with the position after the last event read.</summary>
    public ThreadSetObservationFellBehindException(ThreadSetCursor cursor, Exception? innerException = null)
        : base("The observation's reader fell behind its live events. Open a new observation and read it after Cursor.", innerException)
    {
        Cursor = cursor;
    }

    /// <summary>The position after the last event read. Resuming from it misses nothing.</summary>
    public ThreadSetCursor Cursor { get; }
}
