using HPD.Agent.ToolHarness.Coding.Debugging;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>The debug trees, sessions and breakpoints <see cref="CodingDebugger"/> has seen.</summary>
public sealed class CodingDebuggerState
{
    // Debugger event ids remembered so an event read again is reduced once, and Debug calls remembered so a call read
    // again keeps its outcome.
    internal const int MaxRememberedEvents = 4096;
    internal const int MaxRememberedCalls = 1024;

    private readonly Dictionary<string, CodingDebugTree> _trees = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodingDebugSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodingDebugBreakpointSelection> _selections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DebugLifecyclePresentation> _lifecycles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DebugCall> _calls = new(StringComparer.Ordinal);
    private readonly RecentIds _recentCalls;

    internal CodingDebuggerState()
    {
        _recentCalls = new RecentIds(MaxRememberedCalls, id => _calls.Remove(id));
    }

    /// <summary>The debug trees, by id.</summary>
    public IReadOnlyDictionary<string, CodingDebugTree> Trees => _trees;

    /// <summary>The debug sessions, by "{tree}:{session}".</summary>
    public IReadOnlyDictionary<string, CodingDebugSession> Sessions => _sessions;

    /// <summary>The breakpoints each Debug call set.</summary>
    public IReadOnlyCollection<CodingDebugBreakpointSelection> BreakpointSelections => _selections.Values;

    /// <summary>The tree to show first: stopped, then running, then starting, then ended; the latest changed among equals.</summary>
    public string? ActiveTreeId { get; private set; }

    /// <summary>Counts changes to the trees.</summary>
    public long Version { get; private set; }

    internal RecentIds RecentEvents { get; } = new(MaxRememberedEvents);

    internal IReadOnlyDictionary<string, CodingDebugBreakpointSelection> SelectionsByRow => _selections;

    internal DebugCall Call(string callId)
    {
        if (!_calls.TryGetValue(callId, out var call))
        {
            call = new DebugCall(callId);
            _calls[callId] = call;
            _recentCalls.Add(callId);
        }
        return call;
    }

    internal DebugCall? FindCall(string callId) => _calls.GetValueOrDefault(callId);

    internal CodingDebugTree Tree(string treeId)
    {
        if (!_trees.TryGetValue(treeId, out var tree))
        {
            tree = new CodingDebugTree(treeId);
            _trees[treeId] = tree;
        }
        return tree;
    }

    internal CodingDebugSession Session(string treeId, string sessionId)
    {
        var key = $"{treeId}:{sessionId}";
        if (!_sessions.TryGetValue(key, out var session))
        {
            session = new CodingDebugSession(treeId, sessionId);
            _sessions[key] = session;
        }
        return session;
    }

    internal DebugLifecyclePresentation Lifecycle(IDebugEvent @event)
    {
        if (!_lifecycles.TryGetValue(@event.DebugTreeId, out var lifecycle))
        {
            lifecycle = new DebugLifecyclePresentation(@event.DebugTreeId, @event.AdapterId, @event.ToolCallId);
            _lifecycles[@event.DebugTreeId] = lifecycle;
        }
        lifecycle.ToolCallId ??= @event.ToolCallId;
        lifecycle.AdapterId = @event.AdapterId;
        return lifecycle;
    }

    internal DebugLifecyclePresentation? LifecycleByCall(string toolCallId)
        => _lifecycles.Values.FirstOrDefault(lifecycle => lifecycle.ToolCallId == toolCallId);

    internal static string SelectionRowId(DebugBreakpointSelectionAppliedEvent @event)
        => $"breakpoints:{@event.DebugTreeId}:{@event.ToolCallId}:{@event.BreakpointKind}";

    internal CodingDebugBreakpointSelection Apply(DebugBreakpointSelectionAppliedEvent @event)
    {
        var selection = CodingDebugBreakpointSelection.Create(@event, SelectionRowId(@event));
        _selections[selection.RowId] = selection;
        return selection;
    }

    internal CodingDebugBreakpointSelection? Reconcile(DebugBreakpointChangedEvent changed)
    {
        foreach (var selection in _selections.Values)
        {
            if (selection.DebugTreeId != changed.DebugTreeId || selection.DebugSessionId != changed.DebugSessionId ||
                !selection.Items.TryGetValue(changed.ClientBreakpointId, out var item))
                continue;
            if (changed.Change == DebugBreakpointChangeKind.Removed)
            {
                selection.Items.Remove(changed.ClientBreakpointId);
            }
            else
            {
                item.Acknowledged = changed.Acknowledged;
                item.Verified = changed.Verified;
                item.ResolvedLine = changed.ResolvedLine;
                item.ResolvedColumn = changed.ResolvedColumn;
                item.SafeMessage = changed.SafeMessage;
            }
            selection.HasEvolved = true;
            return selection;
        }
        return null;
    }

    internal IReadOnlyList<CodingDebugBreakpointSelection> ObserveHits(DebugPrimaryStopAvailableEvent stopped)
    {
        var selections = _selections.Values
            .Where(selection => selection.DebugTreeId == stopped.DebugTreeId && selection.DebugSessionId == stopped.DebugSessionId)
            .OrderBy(selection => selection.RowId, StringComparer.Ordinal)
            .ToArray();
        // A stop whose breakpoint the adapter could not name is counted once, on the likeliest selection.
        var unknownOwner = stopped.HitBreakpointIdentityUnknown
            ? selections.FirstOrDefault(selection => stopped.SourcePreview is not null && selection.Kind == DebugBreakpointKind.Source)
              ?? selections.FirstOrDefault()
            : null;
        var changed = new List<CodingDebugBreakpointSelection>();
        foreach (var selection in selections)
        {
            var touched = false;
            foreach (var clientId in stopped.HitBreakpointClientIds)
            {
                if (!selection.Items.TryGetValue(clientId, out var item))
                    continue;
                item.HitCount++;
                touched = true;
            }
            if (ReferenceEquals(selection, unknownOwner))
            {
                selection.UnknownHitCount++;
                touched = true;
            }
            if (!touched)
                continue;
            selection.HasEvolved = true;
            changed.Add(selection);
        }
        return changed;
    }

    internal IEnumerable<CodingDebugBreakpointSelection> SelectionsOfSession(string treeId, string sessionId)
        => _selections.Values.Where(selection => selection.DebugTreeId == treeId && selection.DebugSessionId == sessionId);

    internal void Touch(string treeId)
    {
        Tree(treeId).LastChanged = ++Version;
        SelectActive();
    }

    internal void Evict(string treeId)
    {
        _trees.Remove(treeId);
        _lifecycles.Remove(treeId);
        foreach (var key in _sessions.Keys.Where(key => key.StartsWith(treeId + ":", StringComparison.Ordinal)).ToArray())
            _sessions.Remove(key);
        foreach (var key in _selections.Where(pair => pair.Value.DebugTreeId == treeId).Select(pair => pair.Key).ToArray())
            _selections.Remove(key);
        SelectActive();
    }

    private void SelectActive()
        => ActiveTreeId = _trees.Values
            .OrderByDescending(tree => Rank(tree.Status))
            .ThenByDescending(tree => tree.LastChanged)
            .Select(tree => tree.DebugTreeId)
            .FirstOrDefault();

    private static int Rank(string status)
        => status switch
        {
            "Stopped" => 4,
            "Running" => 3,
            "Starting" => 2,
            "Terminated" or "Faulted" => 1,
            _ => 0
        };
}

/// <summary>One debug tree: a debugged program and its sessions.</summary>
public sealed class CodingDebugTree
{
    internal const int MaxOutputLines = 100;
    private readonly Queue<string> _output = new();

    internal CodingDebugTree(string debugTreeId) => DebugTreeId = debugTreeId;

    /// <summary>The tree's id.</summary>
    public string DebugTreeId { get; }

    /// <summary>The debug adapter.</summary>
    public string? AdapterId { get; internal set; }

    /// <summary>"Starting", "Running", "Stopped", "Terminated", "Faulted" or the adapter's own status.</summary>
    public string Status { get; internal set; } = "Starting";

    /// <summary>When the tree last changed, in <see cref="CodingDebuggerState.Version"/>.</summary>
    public long LastChanged { get; internal set; }

    /// <summary>How many breakpoints are requested and resolved.</summary>
    public DebugBreakpointCounts Breakpoints { get; internal set; } = new(0, 0, 0, 0);

    /// <summary>Threads running.</summary>
    public int ThreadCount { get; internal set; }

    /// <summary>Modules loaded.</summary>
    public int ModuleCount { get; internal set; }

    /// <summary>Sources loaded.</summary>
    public int SourceCount { get; internal set; }

    /// <summary>Output records the adapter dropped.</summary>
    public long DroppedOutputRecords { get; internal set; }

    /// <summary>The latest output, at most 100 records.</summary>
    public IReadOnlyCollection<string> Output => _output;

    internal void AddOutput(string text)
    {
        _output.Enqueue(text);
        while (_output.Count > MaxOutputLines)
            _output.Dequeue();
    }
}

/// <summary>One debug session in a tree.</summary>
public sealed class CodingDebugSession
{
    internal CodingDebugSession(string debugTreeId, string debugSessionId)
    {
        DebugTreeId = debugTreeId;
        DebugSessionId = debugSessionId;
    }

    /// <summary>The tree.</summary>
    public string DebugTreeId { get; }

    /// <summary>The session's id.</summary>
    public string DebugSessionId { get; }

    /// <summary>"Starting", "Running" or "Stopped".</summary>
    public string Status { get; internal set; } = "Starting";

    /// <summary>The stopped thread, while stopped.</summary>
    public int? StoppedThreadId { get; internal set; }

    /// <summary>Why it stopped, while stopped.</summary>
    public string? StopReason { get; internal set; }

    /// <summary>Which stop this is, while stopped.</summary>
    public long? SuspensionEpoch { get; internal set; }

    /// <summary>Where it stopped, once known.</summary>
    public DebugPrimaryStopAvailableEvent? CurrentStop { get; internal set; }

    internal string StopRowId => $"stop:{DebugTreeId}:{DebugSessionId}:{SuspensionEpoch}";

    internal CodingDebugStoppedRow StopRow(bool active)
        => new(DebugTreeId, DebugSessionId, StoppedThreadId, SuspensionEpoch ?? 0, StopReason ?? "stopped", CurrentStop, active);
}

/// <summary>The breakpoints one Debug call set.</summary>
public sealed class CodingDebugBreakpointSelection
{
    private CodingDebugBreakpointSelection()
    {
    }

    /// <summary>The tree.</summary>
    public required string DebugTreeId { get; init; }

    /// <summary>The session.</summary>
    public required string DebugSessionId { get; init; }

    /// <summary>The Debug call.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>The kind of breakpoint.</summary>
    public required DebugBreakpointKind Kind { get; init; }

    /// <summary>The breakpoints before the call.</summary>
    public required IReadOnlyList<DebugBreakpointSelectionEventItem> Before { get; init; }

    /// <summary>What the call added and removed.</summary>
    public required IReadOnlyList<DebugBreakpointSelectionDelta> Changes { get; init; }

    /// <summary>The source around source breakpoints.</summary>
    public IReadOnlyList<DebugSourcePreview> SourcePreviews { get; private init; } = [];

    /// <summary>Whether details were left out.</summary>
    public bool DetailsTruncated { get; private init; }

    /// <summary>Stops the adapter could not tie to a breakpoint, counted here.</summary>
    public int UnknownHitCount { get; internal set; }

    /// <summary>Whether the breakpoints changed since the call.</summary>
    public bool HasEvolved { get; internal set; }

    /// <summary>The breakpoints now.</summary>
    public IReadOnlyList<DebugBreakpointSelectionEventItem> After => Items.Values.Select(static item => item.ToEventItem()).ToArray();

    /// <summary>The breakpoints hit.</summary>
    public IReadOnlySet<string> HitBreakpointClientIds
        => Items.Values.Where(static item => item.HitCount > 0).Select(static item => item.ClientBreakpointId).ToHashSet(StringComparer.Ordinal);

    /// <summary>How many are requested, resolved and hit.</summary>
    public DebugBreakpointCounts Counts
    {
        get
        {
            var verified = Items.Values.Count(static item => item.Verified);
            return new(Items.Count, Items.Values.Count(static item => item.Acknowledged), verified,
                Math.Max(0, Items.Count - verified), Items.Values.Count(static item => item.HitCount > 0), UnknownHitCount);
        }
    }

    internal string RowId { get; private init; } = "";

    internal Dictionary<string, DebugBreakpointItem> Items { get; } = new(StringComparer.Ordinal);

    internal static CodingDebugBreakpointSelection Create(DebugBreakpointSelectionAppliedEvent evt, string rowId)
    {
        var selection = new CodingDebugBreakpointSelection
        {
            DebugTreeId = evt.DebugTreeId,
            DebugSessionId = evt.DebugSessionId,
            ToolCallId = evt.ToolCallId,
            Kind = evt.BreakpointKind,
            Before = evt.Before,
            Changes = evt.Changes,
            SourcePreviews = evt.SourcePreviews,
            DetailsTruncated = evt.DetailsTruncated,
            RowId = rowId
        };
        foreach (var item in evt.After)
            selection.Items[item.ClientBreakpointId] = DebugBreakpointItem.Create(item);
        return selection;
    }

    internal CodingDebugBreakpointsRow CreateRow()
        => new(Label(), Kind, Before, After, Changes, Counts, HitBreakpointClientIds, SourcePreviews, DetailsTruncated);

    private string Label()
    {
        var added = Changes.Count(static change => change.Kind == DebugBreakpointSelectionDeltaKind.Added);
        var removed = Changes.Count(static change => change.Kind == DebugBreakpointSelectionDeltaKind.Removed);
        var description = HasEvolved
            ? ""
            : added > 0 && removed > 0 ? $"+{added} −{removed}"
            : added > 0 ? $"+{added}"
            : removed > 0 ? $"−{removed}"
            : "updated";
        var counts = Counts;
        var suffix = counts.Hit > 0 ? $" · {counts.Hit} hit" : "";
        if (counts.UnknownHit > 0)
            suffix += $" · {counts.UnknownHit} unidentified stop{(counts.UnknownHit == 1 ? "" : "s")}";
        return $"• Breakpoints{(description.Length > 0 ? $" {description}" : "")} · {counts.Verified}/{counts.Requested} resolved{suffix}";
    }
}

/// <summary>One breakpoint of a selection, as it resolves and is hit.</summary>
internal sealed class DebugBreakpointItem
{
    public required string ClientBreakpointId { get; init; }
    public required DebugBreakpointKind Kind { get; init; }
    public string? DisplayPath { get; init; }
    public long? RequestedLine { get; init; }
    public long? RequestedColumn { get; init; }
    public long? ResolvedLine { get; set; }
    public long? ResolvedColumn { get; set; }
    public string? SafeDisplayName { get; init; }
    public string? Condition { get; init; }
    public string? HitCondition { get; init; }
    public string? LogMessage { get; init; }
    public bool Acknowledged { get; set; }
    public bool Verified { get; set; }
    public string? SafeMessage { get; set; }
    public int HitCount { get; set; }

    public static DebugBreakpointItem Create(DebugBreakpointSelectionEventItem item)
        => new()
        {
            ClientBreakpointId = item.ClientBreakpointId,
            Kind = item.Kind,
            DisplayPath = item.DisplayPath,
            RequestedLine = item.RequestedLine,
            RequestedColumn = item.RequestedColumn,
            ResolvedLine = item.ResolvedLine,
            ResolvedColumn = item.ResolvedColumn,
            SafeDisplayName = item.SafeDisplayName,
            Condition = item.Condition,
            HitCondition = item.HitCondition,
            LogMessage = item.LogMessage,
            Acknowledged = item.Acknowledged,
            Verified = item.Verified,
            SafeMessage = item.SafeMessage
        };

    public DebugBreakpointSelectionEventItem ToEventItem()
        => new()
        {
            ClientBreakpointId = ClientBreakpointId,
            Kind = Kind,
            DisplayPath = DisplayPath,
            RequestedLine = RequestedLine,
            RequestedColumn = RequestedColumn,
            ResolvedLine = ResolvedLine,
            ResolvedColumn = ResolvedColumn,
            SafeDisplayName = SafeDisplayName,
            Condition = Condition,
            HitCondition = HitCondition,
            LogMessage = LogMessage,
            Acknowledged = Acknowledged,
            Verified = Verified,
            SafeMessage = SafeMessage
        };
}

/// <summary>Which debugger event shows a Debug call, once one does.</summary>
internal enum DebugCallClaim
{
    Pending,
    Lifecycle,
    Breakpoint,
    Execution,
    Mutation,
    Folded,
    Fallback
}

/// <summary>One Debug call: its action, which event shows it, and the activity row last written for it.</summary>
internal sealed class DebugCall(string toolCallId)
{
    public string ToolCallId { get; } = toolCallId;
    public string Action { get; set; } = "unknown";
    public DebugActionPresentationPolicy? Policy { get; set; }
    public DebugCallClaim Claim { get; set; } = DebugCallClaim.Pending;
    public bool Succeeded { get; set; }
    public string? ResultText { get; set; }
    public CodingDebugActivityRow? Row { get; set; }
    public string RowId => $"activity:{ToolCallId}";
}

/// <summary>How a debug tree's start and end are shown.</summary>
internal sealed class DebugLifecyclePresentation(string debugTreeId, string adapterId, string? toolCallId)
{
    public string DebugTreeId { get; } = debugTreeId;
    public string AdapterId { get; set; } = adapterId;
    public string? ToolCallId { get; set; } = toolCallId;
    public string Status { get; set; } = "preparing";
    public string? Detail { get; set; }
    public bool Terminal { get; set; }
    public bool Failed { get; set; }
}
