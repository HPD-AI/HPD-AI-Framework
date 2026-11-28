namespace HPD.Agent;

/// <summary>Stable identity of one thread journal.</summary>
public readonly record struct ThreadKey(string SessionId, string ThreadId);

/// <summary>Position in an append-only thread journal: the sequence number of the last event read.</summary>
public readonly record struct ThreadJournalCursor(long SequenceNumber)
{
    /// <summary>Gets the position before the first event.</summary>
    public static ThreadJournalCursor Start => new(0);
}

/// <summary>Optimistic condition applied to an atomic journal append.</summary>
public readonly record struct ThreadAppendCondition(ThreadJournalCursor? ExpectedCursor = null)
{
    public static ThreadAppendCondition Any => default;
}

/// <summary>Result of atomically committing events to one thread journal.</summary>
public sealed record ThreadEventAppendResult(
    IReadOnlyList<AgentEvent> CommittedEvents,
    ThreadJournalCursor PreviousCursor,
    ThreadJournalCursor CurrentCursor);

/// <summary>Lightweight metadata for a thread journal. Reading it never projects event history.</summary>
/// <param name="Parent">The thread that created this thread, when one did.</param>
public sealed record ThreadDescriptor(
    ThreadKey Key,
    string? Name,
    string? Description,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long Head,
    int MessageCount,
    ThreadForkDescriptor? Fork,
    ThreadKey? Parent,
    IReadOnlyDictionary<string, object> Metadata)
{
    /// <summary>Gets the fork operation that created the thread, when a fork did.</summary>
    public ThreadPreparationDescriptor? Preparation { get; init; }
}

public sealed record ThreadForkDescriptor(
    string SourceThreadId,
    string? MessageId,
    int? MessageIndex);

public sealed record ThreadListRequest(int MaxCount = int.MaxValue);

/// <summary>
/// One execution's start, as the session store indexes it: which agent ran on which thread, and
/// when. The store records it with the <see cref="ThreadExecutionStartedEvent"/> that starts the
/// execution; the thread's journal stays the record of what the execution did.
/// </summary>
/// <param name="ThreadExecutionId">The execution.</param>
/// <param name="AgentId">The agent that ran it.</param>
/// <param name="Thread">The thread it ran on.</param>
/// <param name="StartedAt">When it started.</param>
public sealed record ThreadExecutionStart(
    string ThreadExecutionId,
    string AgentId,
    ThreadKey Thread,
    DateTimeOffset StartedAt)
{
    internal static ThreadExecutionStart? From(ThreadKey thread, AgentEvent evt) =>
        evt is ThreadExecutionStartedEvent started
            ? new ThreadExecutionStart(started.ThreadExecutionId, started.AgentId, thread, started.StartedAt)
            : null;
}

/// <summary>Selects one agent's executions.</summary>
/// <param name="AgentId">The agent whose executions to list.</param>
/// <param name="SessionId">Limits the starts to one session; null lists every session.</param>
/// <param name="MaxCount">The most starts to return, newest first.</param>
public sealed record ThreadExecutionQuery(
    string AgentId,
    string? SessionId = null,
    int MaxCount = int.MaxValue);

/// <summary>Metadata-only view of the current journal head.</summary>
public sealed record ThreadEventHead(
    long ThreadSequenceNumber,
    DateTimeOffset UpdatedAt)
{
    public ThreadJournalCursor Cursor => new(ThreadSequenceNumber);
}

/// <summary>A bounded, sequence-native journal read.</summary>
public sealed record ThreadEventReadRequest(
    ThreadJournalCursor After,
    long? Through = null,
    int MaxBatchEventCount = 256);

/// <summary>A contiguous batch of canonical thread events.</summary>
public sealed record ThreadEventBatch(
    IReadOnlyList<AgentEvent> Events,
    long FirstThreadSequenceNumber,
    long LastThreadSequenceNumber);

/// <summary>Controls store-level catch-up and committed observation.</summary>
public sealed record ThreadObservationOptions(
    int MaxBatchEventCount = 256);

public sealed record FileThreadDescriptorState(
    string Schema,
    int Version,
    ThreadDescriptor Descriptor,
    IReadOnlyList<string> MessageIds,
    IReadOnlyList<ThreadExecutionStart> ExecutionStarts,
    long CurrentSegmentStart,
    int CurrentSegmentEventCount);

/// <summary>Raised when an optimistic journal append observes a different head.</summary>
public sealed class ThreadAppendConflictException : InvalidOperationException
{
    public ThreadAppendConflictException(ThreadKey thread, ThreadJournalCursor expected, ThreadJournalCursor actual)
        : base($"Thread '{thread.ThreadId}' cursor mismatch. Expected {expected.SequenceNumber}, actual {actual.SequenceNumber}.")
    {
        Thread = thread;
        ExpectedCursor = expected;
        ActualCursor = actual;
    }

    public ThreadKey Thread { get; }
    public ThreadJournalCursor ExpectedCursor { get; }
    public ThreadJournalCursor ActualCursor { get; }
}

public sealed class ThreadCursorConflictException : InvalidOperationException
{
    public ThreadCursorConflictException(ThreadKey thread, ThreadJournalCursor cursor, ThreadJournalCursor head)
        : base($"Thread '{thread.ThreadId}' cursor {cursor.SequenceNumber} is beyond head {head.SequenceNumber}.")
    {
        Thread = thread;
        Cursor = cursor;
        Head = head;
    }

    public ThreadKey Thread { get; }
    public ThreadJournalCursor Cursor { get; }
    public ThreadJournalCursor Head { get; }
}

public sealed class ThreadDeletedException : InvalidOperationException
{
    public ThreadDeletedException(ThreadKey thread)
        : base($"Thread '{thread.ThreadId}' in session '{thread.SessionId}' was deleted.")
    {
        Thread = thread;
    }

    public ThreadKey Thread { get; }
}

