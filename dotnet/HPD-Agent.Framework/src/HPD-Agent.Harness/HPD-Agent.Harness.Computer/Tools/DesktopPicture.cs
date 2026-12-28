using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What is true of a session's desktop, whichever conversation asks: the one place its changes are heard, what its elements'
/// keyboard claims are worth, and what its captures showed. It outlives a helper;
/// <see cref="ListenTo(IAccessibilityBackend)"/> follows the next one. It never answers in place of a read: an app may change
/// without an event, so silence proves nothing. What a conversation knows of the desktop is its <see cref="ToldRecord"/>.
/// </summary>
internal sealed class DesktopPicture
{
    private readonly object _gate = new();
    private readonly OrderedDictionary<string, IReadOnlySet<string>> _doubted = new(StringComparer.Ordinal);
    private readonly OrderedDictionary<string, CaptureOf> _captures = new(StringComparer.Ordinal);
    private Func<CancellationToken, ValueTask<ChangeFeed?>>? _subscribe;
    private Task<ChangeFeed?>? _feed;

    private const int WindowCapacity = 64;

    /// <summary>Remembers which elements of a window said they have the keyboard and were not believed, as last read.</summary>
    public void Doubt(string window, IReadOnlySet<string> elements)
    {
        lock (_gate)
        {
            _doubted.Remove(window);
            _doubted.Add(window, elements);
            while (_doubted.Count > WindowCapacity) _doubted.RemoveAt(0);
        }
    }

    public bool Doubted(string window, string element)
    {
        lock (_gate) return _doubted.GetValueOrDefault(window)?.Contains(element) == true;
    }

    /// <summary>What a capture of this session showed (its zoom shows the same); as many as the capture ledger keeps.</summary>
    public CaptureOf? CaptureOf(string captureId)
    {
        lock (_gate) return _captures.GetValueOrDefault(captureId);
    }

    public void Captured(string captureId, CaptureOf of, int capacity)
    {
        lock (_gate)
        {
            _captures[captureId] = of;
            while (_captures.Count > capacity) _captures.RemoveAt(0);
        }
    }

    // ------------------------------------------------------------------ what is heard

    /// <summary>Hears the changes of this helper's desktop (every app, every kind) from now on; none where it offers no events.</summary>
    public void ListenTo(IAccessibilityBackend? desktop) => ListenTo(desktop is IAccessibilityEvents events
        ? async ct => (await events.SubscribeAsync(null, new HashSet<EventKind>(EventInfo.All), Deadline.After(TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false)).Feed
        : null);

    public void ListenTo(Func<CancellationToken, ValueTask<ChangeFeed?>>? subscribe)
    {
        lock (_gate) (_subscribe, _feed) = (subscribe, null);
    }

    /// <summary>Starts to listen, when it has not, without waiting for it.</summary>
    public void Listen() => _ = Started();

    /// <summary>The changes heard since listening began, as far as it has begun; does not wait for it.</summary>
    public ChangeFeed? Feed
    {
        get { lock (_gate) return _feed is { IsCompletedSuccessfully: true } feed ? feed.Result : null; }
    }

    /// <summary>The changes heard since listening began; null when the desktop offers no change events.</summary>
    public async ValueTask<ChangeFeed?> FeedAsync(CancellationToken ct)
    {
        if (Started() is not { } feed) return null;
        try { return await feed.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return null; }
    }

    private Task<ChangeFeed?>? Started()
    {
        lock (_gate)
        {
            if (_subscribe is not { } subscribe) return null;
            // A subscription that failed is tried again by the next one who asks.
            if (_feed is null || _feed.IsFaulted || _feed.IsCanceled) _feed = Task.Run(async () => await subscribe(CancellationToken.None).ConfigureAwait(false));
            return _feed;
        }
    }
}
