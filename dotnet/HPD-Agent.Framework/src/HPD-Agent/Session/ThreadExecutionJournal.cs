using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace HPD.Agent;

/// <summary>
/// Keeps the execution facts of each thread read so far, one cache per store, and reads only
/// what was committed after them. Journals are append-only, so the facts already read never change.
/// </summary>
internal sealed class ThreadExecutionJournal
{
    private static readonly ConditionalWeakTable<ISessionStore, ThreadExecutionJournal> Journals = new();

    private readonly ISessionStore _store;
    private readonly ConcurrentDictionary<ThreadKey, Entry> _threads = new();

    private ThreadExecutionJournal(ISessionStore store) => _store = store;

    /// <summary>Returns the shared cache for the store.</summary>
    public static ThreadExecutionJournal For(ISessionStore store) =>
        Journals.GetValue(store, static owner => new ThreadExecutionJournal(owner));

    /// <summary>Returns the thread's execution facts in sequence order, or null when the thread does not exist.</summary>
    public async ValueTask<IReadOnlyList<AgentEvent>?> ReadAsync(ThreadKey thread, CancellationToken cancellationToken)
    {
        var entry = _threads.GetOrAdd(thread, static _ => new Entry());
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var head = await _store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                entry.Reset();
                return null;
            }

            // A head behind what was read means the thread was deleted and created again.
            if (head.ThreadSequenceNumber < entry.Applied.SequenceNumber)
                entry.Reset();

            if (head.ThreadSequenceNumber > entry.Applied.SequenceNumber)
            {
                await foreach (var batch in _store.ReadThreadEventsAsync(
                    thread,
                    new ThreadEventReadRequest(entry.Applied, head.ThreadSequenceNumber),
                    cancellationToken).ConfigureAwait(false))
                {
                    entry.Events.AddRange(batch.Events.Where(ThreadExecutionProjector.IsProjectionEvent));
                    entry.Applied = new ThreadJournalCursor(batch.LastThreadSequenceNumber);
                }
            }

            return entry.Events.ToArray();
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<AgentEvent> Events { get; } = [];
        public ThreadJournalCursor Applied { get; set; } = ThreadJournalCursor.Start;

        public void Reset()
        {
            Events.Clear();
            Applied = ThreadJournalCursor.Start;
        }
    }
}
