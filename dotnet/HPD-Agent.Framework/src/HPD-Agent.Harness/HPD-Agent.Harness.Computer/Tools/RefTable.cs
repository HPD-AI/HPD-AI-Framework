namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Short refs for windows (<c>w1</c>) and elements (<c>e12</c>), stable for a session: the same window or element gets the
/// same ref every time it is seen, so a ref from an earlier turn still names it. A ref is only a name; every action
/// re-resolves the identity behind it against the live element first (lessons ledger E3), so an element that is gone is
/// refused, never acted on by position. Bounded: past <see cref="Capacity"/> the oldest element refs expire.
/// </summary>
internal sealed class RefTable
{
    private readonly Dictionary<string, string> _windowRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WindowId> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _elementRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ElementIdentity> _elements = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();
    private long _nextWindow, _nextElement;

    public int Capacity { get; init; } = 8192;

    public string Window(WindowId window)
    {
        lock (_gate)
        {
            if (_windowRefs.TryGetValue(window.Value, out var known)) return known;
            var r = "w" + (++_nextWindow).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _windowRefs[window.Value] = r;
            _windows[r] = window;
            return r;
        }
    }

    public string Element(ElementIdentity identity)
    {
        var key = Key(identity);
        lock (_gate)
        {
            if (_elementRefs.TryGetValue(key, out var known))
            {
                _elements[known] = identity; // the newest identity evidence for the same element
                return known;
            }
            var r = "e" + (++_nextElement).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _elementRefs[key] = r;
            _elements[r] = identity;
            _order.Enqueue(r);
            while (_order.Count > Capacity)
            {
                var old = _order.Dequeue();
                if (_elements.Remove(old, out var gone)) _elementRefs.Remove(Key(gone));
            }
            return r;
        }
    }

    public bool TryWindow(string? reference, out WindowId window)
    {
        lock (_gate) return _windows.TryGetValue(reference ?? "", out window);
    }

    public bool TryElement(string? reference, out ElementIdentity identity)
    {
        lock (_gate) return _elements.TryGetValue(reference ?? "", out identity!);
    }

    private static string Key(ElementIdentity identity) => identity.Window.Value + "\u0001" + identity.NativeId;
}
