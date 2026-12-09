using HPD.Agent;

namespace HPD.Agent.TUI.Runtime;

/// <summary>Groups an observation's events into TUI batches: history in runs, every other event on its own.</summary>
internal sealed class AgentTuiEventBatcher(ThreadKey anchor, ThreadSetCursor after, ThreadJournalCursor initialObservedCursor)
{
    private const int MaxHistoryBatch = 256;
    private readonly AgentTuiEventDeliveryMode _historyMode = after.Equals(ThreadSetCursor.Start)
        ? AgentTuiEventDeliveryMode.Historical
        : AgentTuiEventDeliveryMode.CatchUp;
    private readonly List<AgentEvent> _history = new(MaxHistoryBatch);
    private ThreadSetCursor _historyCursor = after;

    /// <summary>Adds one event and returns the batches it completes, oldest first.</summary>
    internal IReadOnlyList<AgentTuiEventBatch> Add(AgentEvent evt, bool isLive, ThreadSetCursor cursor)
    {
        // Replayed events are history, except the anchor's events after the state the TUI was hydrated from.
        var fromAnchor = StringComparer.Ordinal.Equals(evt.SessionId, anchor.SessionId) &&
            StringComparer.Ordinal.Equals(evt.ThreadId, anchor.ThreadId);
        if (!isLive && (!fromAnchor || evt.ThreadSequenceNumber <= initialObservedCursor.SequenceNumber))
        {
            _history.Add(evt);
            _historyCursor = cursor;
            return _history.Count >= MaxHistoryBatch ? [Flush()!] : [];
        }

        var live = new AgentTuiEventBatch([evt], AgentTuiEventDeliveryMode.Live, initialObservedCursor, cursor);
        return Flush() is { } pending ? [pending, live] : [live];
    }

    /// <summary>Returns the history added since the last batch, if any.</summary>
    internal AgentTuiEventBatch? Flush()
    {
        if (_history.Count == 0)
            return null;
        var batch = new AgentTuiEventBatch(_history.ToArray(), _historyMode, initialObservedCursor, _historyCursor);
        _history.Clear();
        return batch;
    }
}
