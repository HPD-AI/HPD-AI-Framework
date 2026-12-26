using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// One change signal: "something in this app may have changed, re-read". It carries no value
/// from the event payload, on purpose (spec events.rules), but for an announcement, whose text is the event.
/// </summary>
/// <param name="ProcessId">The app it came from, when the backend can tell: null stands for any app.</param>
/// <param name="Native">The native event, for diagnostics (<c>Object:StateChanged</c>, <c>StructureChanged</c>).</param>
internal sealed record ChangeSignal(EventKind Kind, int? ProcessId, string Native, DateTimeOffset At)
{
    /// <summary>What the app announced (<see cref="EventKind.Announcement"/> only).</summary>
    public string? Text { get; init; }
}

/// <summary>Something an app announced: a screen reader would have said it.</summary>
internal sealed record Announcement(int? ProcessId, string Text, DateTimeOffset At);

/// <summary>How a wait for the UI to settle ended.</summary>
internal enum SettleResult
{
    /// <summary>A change after the input, then <see cref="EventInfo.SettleQuiet"/> with no further change.</summary>
    Settled,

    /// <summary>Nothing changed before the deadline. Not proof that nothing happened: some apps emit no events.</summary>
    NoChange,

    /// <summary>Changes kept coming until the deadline.</summary>
    StillChanging,
}

/// <summary>
/// The signals one subscription has heard. Thread-safe: backends publish from their event
/// threads, the agent drains and waits. When more than <see cref="EventInfo.BacklogLimit"/>
/// signals are queued, the feed stops queueing and reports <see cref="Overflowed"/>: every app
/// is then dirty (spec events.settle.backlog_limit).
/// </summary>
internal sealed class ChangeFeed
{
    private readonly object _gate = new();
    private readonly List<ChangeSignal> _queue = [];
    private readonly int _limit;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ChangeFeed(int? backlogLimit = null) => _limit = backlogLimit ?? EventInfo.BacklogLimit;

    /// <summary>True when signals were dropped: treat every app as changed.</summary>
    public bool Overflowed { get; private set; }

    /// <summary>When the last signal arrived, or null.</summary>
    public DateTimeOffset? LastChange { get; private set; }

    /// <summary>Total signals heard (including dropped ones).</summary>
    public long Count { get; private set; }

    private readonly Dictionary<int, DateTimeOffset> _last = [];
    private DateTimeOffset _lastOfAny;
    private readonly Queue<Announcement> _said = new();

    /// <summary>
    /// When the last signal came that may be from this app; null when the app was never heard, which proves nothing: some never
    /// say anything.
    /// </summary>
    public DateTimeOffset? LastFrom(int processId)
    {
        lock (_gate) return !_last.TryGetValue(processId, out var own) ? null : own > _lastOfAny ? own : _lastOfAny;
    }

    /// <summary>The announcements heard after this time, oldest first (the last <see cref="EventInfo.AnnouncementsKept"/> are kept).</summary>
    public IReadOnlyList<Announcement> SaidSince(DateTimeOffset time)
    {
        lock (_gate) return [.. _said.Where(s => s.At > time)];
    }

    public void Publish(ChangeSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        TaskCompletionSource wake;
        lock (_gate)
        {
            Count++;
            LastChange = signal.At;
            if (signal.ProcessId is { } process) _last[process] = signal.At;
            else _lastOfAny = signal.At;
            if (signal.Text is { Length: > 0 } text)
            {
                _said.Enqueue(new Announcement(signal.ProcessId, text, signal.At));
                if (_said.Count > EventInfo.AnnouncementsKept) _said.Dequeue();
            }
            if (_queue.Count < _limit) _queue.Add(signal);
            else Overflowed = true;
            wake = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wake.TrySetResult();
    }

    /// <summary>Takes the queued signals and clears the overflow mark. <paramref name="overflowed"/>: some were dropped.</summary>
    public IReadOnlyList<ChangeSignal> Drain(out bool overflowed)
    {
        lock (_gate)
        {
            var taken = _queue.ToArray();
            _queue.Clear();
            overflowed = Overflowed;
            Overflowed = false;
            return taken;
        }
    }

    /// <summary>
    /// Completes when the next signal arrives or after <paramref name="max"/>, whichever is first: a waiter re-reads on a
    /// signal instead of sleeping out its poll (spec events.rules: a signal only ends a wait early).
    /// </summary>
    public async Task NextAsync(TimeSpan max, CancellationToken cancellationToken = default)
    {
        Task next;
        lock (_gate) next = _changed.Task;
        await Task.WhenAny(next, Task.Delay(max, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Waits for a change after <paramref name="since"/> and then <paramref name="quiet"/> without one
    /// (default <see cref="EventInfo.SettleQuiet"/>). A repaint or a signal is never proof of readiness;
    /// this only ends a wait early (spec events.rules).
    /// </summary>
    /// <param name="busyUntil">Quiet counts from here at the earliest: a change heard while input was still being sent says nothing of what its end does.</param>
    public async Task<SettleResult> SettleAsync(DateTimeOffset since, Deadline deadline, TimeSpan? quiet = null, CancellationToken cancellationToken = default, DateTimeOffset? busyUntil = null)
    {
        var q = quiet ?? EventInfo.SettleQuiet;
        while (true)
        {
            Task next;
            DateTimeOffset? last;
            lock (_gate) { next = _changed.Task; last = LastChange; }
            var now = DateTimeOffset.UtcNow;
            if (last is { } l && l >= since)
            {
                var quietFor = now - (busyUntil is { } b && b > l ? b : l);
                if (quietFor >= q) return SettleResult.Settled;
                if (deadline.Expired) return SettleResult.StillChanging;
                var wait = q - quietFor < deadline.Remaining ? q - quietFor : deadline.Remaining;
                await Task.WhenAny(next, Task.Delay(wait, cancellationToken)).ConfigureAwait(false);
            }
            else
            {
                if (deadline.Expired) return SettleResult.NoChange;
                await Task.WhenAny(next, Task.Delay(deadline.Remaining, cancellationToken)).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>A live subscription to change signals. Dispose to stop listening.</summary>
internal interface IChangeSubscription : IAsyncDisposable
{
    ChangeFeed Feed { get; }

    /// <summary>The kinds this backend can actually hear on this OS; others were asked for but are not delivered.</summary>
    IReadOnlySet<EventKind> Listening { get; }
}

/// <summary>Change signals from the accessibility layer of one OS, mapped through the generated event table.</summary>
internal interface IAccessibilityEvents
{
    /// <summary>Starts listening for <paramref name="kinds"/>, for one window's app or (null) every app.</summary>
    ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken cancellationToken = default);
}
