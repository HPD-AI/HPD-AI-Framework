namespace HPD.Agent.TUI.Threads;

/// <summary>One event in a <see cref="ThreadEventLogState"/>.</summary>
/// <param name="Index">Position in the log, from 0; stable while the entry is kept.</param>
/// <param name="Type">The event's type name.</param>
/// <param name="Timestamp">The event's time.</param>
/// <param name="SequenceNumber">The journal sequence number, for events the journal kept.</param>
/// <param name="Phase">How the event arrived.</param>
/// <param name="Depth">0 for the thread's own events, plus one for each subagent level.</param>
/// <param name="Event">The event.</param>
public sealed record ThreadEventLogEntry(
    long Index,
    string Type,
    DateTimeOffset Timestamp,
    long? SequenceNumber,
    ThreadEventPhase Phase,
    int Depth,
    AgentEvent Event);

/// <summary>The newest events of a thread, with a count per type.</summary>
/// <param name="Entries">The newest entries, oldest first, at most the log's limit.</param>
/// <param name="Counts">Every event seen, by type, including ones the limit dropped.</param>
/// <param name="Total">Every event seen.</param>
/// <param name="LastSequenceNumbers">
/// The highest journal sequence number seen per thread: a replayed event at or below it is not counted again.
/// </param>
public sealed record ThreadEventLogState(
    IReadOnlyList<ThreadEventLogEntry> Entries,
    IReadOnlyDictionary<string, long> Counts,
    long Total,
    IReadOnlyDictionary<string, long> LastSequenceNumbers)
{
    /// <summary>No events.</summary>
    public static ThreadEventLogState Empty { get; } = new([], new Dictionary<string, long>(), 0, new Dictionary<string, long>());
}

/// <summary>
/// Keeps a thread's raw events, newest last, with a count per type: a developer's view of what the runtime sent. Journal
/// events read again after a reconnect are recognized by sequence number and not counted twice.
/// </summary>
public sealed class ThreadEventLogExtension : ThreadEventExtension<ThreadEventLogState>
{
    /// <summary>The key the state is kept under.</summary>
    public const string DefaultKey = "eventLog";

    private readonly int _limit;

    /// <summary>Creates the extension.</summary>
    /// <param name="limit">How many entries to keep; at least 1. Default 500.</param>
    /// <param name="key">The key the state is kept under.</param>
    public ThreadEventLogExtension(int limit = 500, string key = DefaultKey) : base(key, ThreadEventLogState.Empty)
        => _limit = Math.Max(1, limit);

    /// <inheritdoc />
    public override ThreadEventLogState Reduce(ThreadEventLogState state, AgentEvent @event, ThreadEventContext context)
    {
        long? sequence = @event.ThreadSequenceNumber > 0 ? @event.ThreadSequenceNumber : null;
        var threadKey = context.Thread is { } thread ? $"{thread.SessionId}/{thread.ThreadId}" : string.Empty;
        if (sequence is { } seen && state.LastSequenceNumbers.TryGetValue(threadKey, out var last) && seen <= last)
            return state;
        var type = @event.GetType().Name;
        var entry = new ThreadEventLogEntry(state.Total, type, @event.Timestamp, sequence, context.Phase, context.Depth, @event);
        var entries = state.Entries.Count >= _limit
            ? [.. state.Entries.Skip(state.Entries.Count - _limit + 1), entry]
            : (IReadOnlyList<ThreadEventLogEntry>)[.. state.Entries, entry];
        var counts = new Dictionary<string, long>(state.Counts) { [type] = state.Counts.GetValueOrDefault(type) + 1 };
        var lastSequences = state.LastSequenceNumbers;
        if (sequence is { } value)
            lastSequences = new Dictionary<string, long>(state.LastSequenceNumbers) { [threadKey] = value };
        return new ThreadEventLogState(entries, counts, state.Total + 1, lastSequences);
    }
}
