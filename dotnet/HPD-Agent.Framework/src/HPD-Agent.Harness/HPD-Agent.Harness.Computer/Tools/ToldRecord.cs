using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What one conversation knows of the desktop: how each window looked when it was last read for it, and which windows it was
/// told of. What <c>changes</c> and the notes compare with, so two conversations on one desktop each hear of a change once.
/// </summary>
/// <remarks>
/// Windows are named by their refs, which stay the same for a window found again after a restart. Memory only: it holds the text
/// of windows, and goes with the desktop's session.
/// </remarks>
internal sealed class ToldRecord
{
    private readonly OrderedDictionary<string, WindowTold> _windows = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Where the keyboard was, and what was selected there, as last said.</summary>
    public string? Now { get; set; }

    /// <summary>Windows remembered; past this the one read longest ago is forgotten (its next read has nothing to compare with).</summary>
    public int WindowCapacity { get; init; } = 64;

    /// <summary>Narrowed reads remembered for each window, beside the whole of it.</summary>
    public int ViewCapacity { get; init; } = 16;

    // ------------------------------------------------------------------ what windows looked like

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
            var told = Of(window);
            var before = told.Whole;
            told.Whole = now;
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

    /// <summary>In how many notes in a row each of a window's elements changed, by its ref.</summary>
    public IReadOnlyDictionary<string, int> Repeats(string window)
    {
        lock (_gate) return _windows.GetValueOrDefault(window)?.Repeats ?? new Dictionary<string, int>();
    }

    /// <summary>A note told of these changes in the window: an element that is not among them starts again from none.</summary>
    public void Noted(string window, IEnumerable<string> changed)
    {
        lock (_gate)
        {
            var told = Of(window);
            var before = told.Repeats;
            told.Repeats = changed.Distinct().ToDictionary(r => r, r => before.GetValueOrDefault(r) + 1, StringComparer.Ordinal);
        }
    }

    /// <summary>The window's record, as the one used last.</summary>
    private WindowTold Of(string window)
    {
        if (!_windows.Remove(window, out var told)) told = new WindowTold();
        _windows.Add(window, told);
        while (_windows.Count > WindowCapacity) _windows.RemoveAt(0);
        return told;
    }

    private sealed class WindowTold
    {
        public TreeBaseline? Whole { get; set; }

        public OrderedDictionary<string, TreeBaseline> Views { get; } = new(StringComparer.Ordinal);

        public ObserveTree? Asked { get; set; }

        public Dictionary<string, int> Repeats { get; set; } = [];
    }

    // ------------------------------------------------------------------ which windows there are

    private Dictionary<WindowId, WindowInfo>? _open;

    /// <summary>The windows this conversation takes to be open; null before its first look.</summary>
    public IReadOnlyDictionary<WindowId, WindowInfo>? Open
    {
        get { lock (_gate) return _open is null ? null : new Dictionary<WindowId, WindowInfo>(_open); }
    }

    /// <summary>The window it takes to be in front.</summary>
    public WindowId? Front { get; private set; }

    /// <summary>It was told of the announcements up to this time, or they came before its first look.</summary>
    public DateTimeOffset HeardTo { get; set; }

    /// <summary>These are the windows there are, and it knows: they were listed for it, or were there before its first look.</summary>
    public void SeeAll(WindowInventory windows)
    {
        lock (_gate)
        {
            // An app that did not answer may still have its windows.
            if (_open is null) HeardTo = DateTimeOffset.UtcNow;
            if (_open is null || windows.Complete) _open = [];
            foreach (var w in windows.Windows) _open[w.Id] = w;
        }
        SeeFront(windows);
    }

    public void SeeOpened(WindowInfo window)
    {
        lock (_gate) if (_open is not null) _open[window.Id] = window;
    }

    public void SeeClosed(WindowId window)
    {
        lock (_gate) _open?.Remove(window);
    }

    public void SeeFront(WindowInventory windows)
    {
        if (windows.Windows.FirstOrDefault(w => w.Focused.IsTrue()) is { } front) Front = front.Id;
    }
}

/// <summary>The elements a tree read saw, by identity, and whether that read saw everything it was asked for.</summary>
/// <param name="Stopped">The walk stopped before the end (node budget, deadline): nothing missing from it is known gone.</param>
/// <param name="Cuts">Keys of the elements whose children the walk did not read: what is under them is unknown.</param>
internal sealed record TreeBaseline(IReadOnlyDictionary<string, Seen> Elements, bool Stopped, IReadOnlySet<string> Cuts)
{
    /// <summary>When the read began: what is heard later may be a change since.</summary>
    public DateTimeOffset ReadAt { get; init; }
}
