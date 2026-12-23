using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The one record of how a session's desktop looked when it was last read, and the one place its changes are heard: what
/// Observe and Act compare a new read with. It outlives a helper; <see cref="ListenTo(IAccessibilityBackend)"/> follows the
/// next one. It never answers in place of a read: an app may change without an event, so silence proves nothing.
/// </summary>
/// <remarks>Windows are named by their refs, which stay the same for a window found again after a restart.</remarks>
internal sealed class DesktopPicture
{
    private readonly OrderedDictionary<string, WindowPicture> _windows = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private Func<CancellationToken, ValueTask<ChangeFeed?>>? _subscribe;
    private Task<ChangeFeed?>? _feed;

    /// <summary>Windows remembered; past this the one read longest ago is forgotten (its next read has nothing to compare with).</summary>
    public int WindowCapacity { get; init; } = 64;

    /// <summary>Narrowed reads remembered for each window, beside the whole of it.</summary>
    public int ViewCapacity { get; init; } = 16;

    // ------------------------------------------------------------------ what was seen

    /// <summary>The whole window as last read, whatever part of it the read asked for; null when it was never read.</summary>
    public TreeBaseline? Whole(string window)
    {
        lock (_gate) return _windows.GetValueOrDefault(window)?.Whole;
    }

    /// <summary>Remembers the whole window, and gives what was remembered before.</summary>
    public TreeBaseline? SeeWhole(string window, TreeBaseline now)
    {
        lock (_gate)
        {
            var picture = Of(window);
            var before = picture.Whole;
            picture.Whole = now;
            return before;
        }
    }

    /// <summary>Remembers a narrowed read of a window (<paramref name="view"/>: its root and filters), and gives what it showed before.</summary>
    public TreeBaseline? SeeView(string window, string view, TreeBaseline now)
    {
        lock (_gate)
        {
            var views = Of(window).Views;
            views.Remove(view, out var before);
            views.Add(view, now);
            while (views.Count > ViewCapacity) views.RemoveAt(0);
            return before;
        }
    }

    /// <summary>The last tree read of a window, as the model asked for it.</summary>
    public ObserveTree? LastAsked(string window)
    {
        lock (_gate) return _windows.GetValueOrDefault(window)?.Asked;
    }

    public void Asked(ObserveTree request)
    {
        lock (_gate) Of(request.Window).Asked = request with { Changes = false };
    }

    /// <summary>Remembers which elements of a window said they have the keyboard and were not believed, as last read.</summary>
    public void Doubt(string window, IReadOnlySet<string> elements)
    {
        lock (_gate) Of(window).Doubted = elements;
    }

    public bool Doubted(string window, string element)
    {
        lock (_gate) return _windows.GetValueOrDefault(window)?.Doubted.Contains(element) == true;
    }

    /// <summary>The window's record, as the one used last.</summary>
    private WindowPicture Of(string window)
    {
        if (!_windows.Remove(window, out var picture)) picture = new WindowPicture();
        _windows.Add(window, picture);
        while (_windows.Count > WindowCapacity) _windows.RemoveAt(0);
        return picture;
    }

    private sealed class WindowPicture
    {
        public TreeBaseline? Whole { get; set; }

        public OrderedDictionary<string, TreeBaseline> Views { get; } = new(StringComparer.Ordinal);

        public ObserveTree? Asked { get; set; }

        public IReadOnlySet<string> Doubted { get; set; } = new HashSet<string>();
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

    /// <summary>The changes heard since listening began; null when the desktop offers no change events.</summary>
    public async ValueTask<ChangeFeed?> FeedAsync(CancellationToken ct)
    {
        if (Started() is not { } feed) return null;
        try { return await feed.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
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

/// <summary>The elements a tree read saw, by identity, and whether that read saw everything it was asked for.</summary>
/// <param name="Stopped">The walk stopped before the end (node budget, deadline): nothing missing from it is known gone.</param>
/// <param name="Cuts">Keys of the elements whose children the walk did not read: what is under them is unknown.</param>
internal sealed record TreeBaseline(IReadOnlyDictionary<string, Seen> Elements, bool Stopped, IReadOnlySet<string> Cuts);
