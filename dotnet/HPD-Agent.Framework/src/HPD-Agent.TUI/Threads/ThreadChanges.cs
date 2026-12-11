namespace HPD.Agent.TUI.Threads;

/// <summary>What changed in a <see cref="ThreadProjection"/>'s timeline.</summary>
public enum ThreadChangeKind
{
    /// <summary>A timeline item was added. Read it whole.</summary>
    ItemAdded,

    /// <summary>A timeline item changed. Read it whole. <see cref="ThreadChange.PreviousItemId"/> is set when its id changed.</summary>
    ItemUpdated,

    /// <summary>A timeline item was removed.</summary>
    ItemRemoved,

    /// <summary>A part was added to a work item.</summary>
    PartAdded,

    /// <summary>A part of a work item changed. Read it whole.</summary>
    PartUpdated,

    /// <summary>
    /// Text was added to the end of a message or a part; <see cref="ThreadChange.Text"/> is what was added. A view that
    /// shows the item can append it instead of reading the item again.
    /// </summary>
    TextAppended,

    /// <summary>The projection started again: read it whole. Every change before this one in the set is void.</summary>
    Reset
}

/// <summary>State of a <see cref="ThreadProjection"/> besides its timeline.</summary>
[Flags]
public enum ThreadStateChanges
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary><see cref="ThreadProjection.Activity"/>, and with it whether text can be sent.</summary>
    Activity = 1 << 0,

    /// <summary><see cref="ThreadProjection.PendingRequests"/>.</summary>
    PendingRequests = 1 << 1,

    /// <summary><see cref="ThreadProjection.Execution"/>.</summary>
    Execution = 1 << 2,

    /// <summary><see cref="ThreadProjection.ContextUsage"/>.</summary>
    ContextUsage = 1 << 3,

    /// <summary><see cref="ThreadProjection.Error"/> or the errors of turns, tools and the execution.</summary>
    Errors = 1 << 4,

    /// <summary>Extension state.</summary>
    Extensions = 1 << 5,

    /// <summary><see cref="ThreadProjection.SubAgentInvocations"/>.</summary>
    SubAgents = 1 << 6,

    /// <summary><see cref="ThreadProjection.ActiveTools"/>.</summary>
    ActiveTools = 1 << 7,

    /// <summary>A subagent's thread projection (<see cref="ThreadProjection.Children"/>) changed.</summary>
    Children = 1 << 8
}

/// <summary>One change to a timeline.</summary>
/// <param name="Kind">What changed.</param>
/// <param name="Projection">The projection whose timeline changed: the thread, or one of its subagents' threads.</param>
/// <param name="ItemId">The timeline item.</param>
/// <param name="PartId">The work part, for part changes and text added to a part.</param>
/// <param name="Text">The text added, for <see cref="ThreadChangeKind.TextAppended"/>.</param>
/// <param name="PreviousItemId">The item's id before an update that changed it.</param>
public sealed record ThreadChange(
    ThreadChangeKind Kind,
    ThreadProjection Projection,
    string ItemId,
    string? PartId = null,
    string? Text = null,
    string? PreviousItemId = null);

/// <summary>What changed in a <see cref="ThreadProjection"/> since its last <see cref="ThreadProjection.Changed"/>.</summary>
public sealed class ThreadChangeSet
{
    internal ThreadChangeSet(ThreadProjection projection, IReadOnlyList<ThreadChange> changes, ThreadStateChanges state, long version)
    {
        Projection = projection;
        Changes = changes;
        State = state;
        Version = version;
    }

    /// <summary>The projection that raised the set: the thread's.</summary>
    public ThreadProjection Projection { get; }

    /// <summary>Timeline changes, oldest first, merged: text added to an item also added or rewritten in the set is left out.</summary>
    public IReadOnlyList<ThreadChange> Changes { get; }

    /// <summary>Other state that changed.</summary>
    public ThreadStateChanges State { get; }

    /// <summary>The projection's <see cref="ThreadProjection.Version"/> after the changes.</summary>
    public long Version { get; }

    /// <summary>Whether the projection started again: read it whole, after the last reset change.</summary>
    public bool IsReset => Changes.Any(static change => change.Kind == ThreadChangeKind.Reset);
}

/// <summary>Collects a projection's changes between notifications and merges them.</summary>
internal sealed class ThreadChangeRecorder
{
    private readonly List<ThreadChange> _changes = [];

    internal ThreadStateChanges State { get; private set; }

    internal bool IsEmpty => _changes.Count == 0 && State == ThreadStateChanges.None;

    internal void Flag(ThreadStateChanges state) => State |= state;

    internal void Reset(ThreadProjection projection)
    {
        if (projection.Parent is null)
            _changes.Clear();
        else
            _changes.RemoveAll(change => change.Projection == projection);
        _changes.Add(new ThreadChange(ThreadChangeKind.Reset, projection, string.Empty));
    }

    internal void Add(ThreadChange change)
    {
        switch (change.Kind)
        {
            case ThreadChangeKind.TextAppended:
                AddText(change);
                return;
            case ThreadChangeKind.ItemAdded:
                _changes.Add(change);
                return;
            case ThreadChangeKind.ItemUpdated:
                if (Covers(change.Projection, change.ItemId, null, includeParts: false))
                {
                    if (change.PreviousItemId is not null)
                        _changes.Add(change);
                    return;
                }
                _changes.RemoveAll(existing => existing.Projection == change.Projection &&
                    existing.ItemId == change.ItemId &&
                    existing.Kind is ThreadChangeKind.TextAppended or ThreadChangeKind.PartUpdated);
                _changes.Add(change);
                return;
            case ThreadChangeKind.ItemRemoved:
                var added = _changes.Any(existing => existing.Projection == change.Projection &&
                    existing.ItemId == change.ItemId && existing.Kind == ThreadChangeKind.ItemAdded);
                _changes.RemoveAll(existing => existing.Projection == change.Projection && existing.ItemId == change.ItemId);
                if (!added)
                    _changes.Add(change);
                return;
            case ThreadChangeKind.PartAdded:
                if (Covers(change.Projection, change.ItemId, null, includeParts: false))
                    return;
                _changes.Add(change);
                return;
            case ThreadChangeKind.PartUpdated:
                if (Covers(change.Projection, change.ItemId, change.PartId, includeParts: true))
                    return;
                _changes.RemoveAll(existing => existing.Projection == change.Projection &&
                    existing.ItemId == change.ItemId && existing.PartId == change.PartId &&
                    existing.Kind == ThreadChangeKind.TextAppended);
                _changes.Add(change);
                return;
            default:
                _changes.Add(change);
                return;
        }
    }

    internal (IReadOnlyList<ThreadChange> Changes, ThreadStateChanges State) Take()
    {
        var changes = _changes.ToArray();
        var state = State;
        _changes.Clear();
        State = ThreadStateChanges.None;
        return (changes, state);
    }

    private void AddText(ThreadChange change)
    {
        if (string.IsNullOrEmpty(change.Text))
            return;
        if (Covers(change.Projection, change.ItemId, change.PartId, includeParts: true))
            return;
        if (_changes.Count > 0 && _changes[^1] is { Kind: ThreadChangeKind.TextAppended } last &&
            last.Projection == change.Projection && last.ItemId == change.ItemId && last.PartId == change.PartId)
        {
            _changes[^1] = last with { Text = last.Text + change.Text };
            return;
        }
        _changes.Add(change);
    }

    // Whether the set already makes a reader read the item (or the part) whole.
    private bool Covers(ThreadProjection projection, string itemId, string? partId, bool includeParts)
    {
        foreach (var existing in _changes)
        {
            if (existing.Projection != projection || existing.ItemId != itemId)
                continue;
            if (existing.Kind is ThreadChangeKind.ItemAdded or ThreadChangeKind.ItemUpdated)
                return true;
            if (includeParts && partId is not null && existing.PartId == partId &&
                existing.Kind is ThreadChangeKind.PartAdded or ThreadChangeKind.PartUpdated)
                return true;
        }
        return false;
    }
}
