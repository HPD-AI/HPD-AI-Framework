using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Short refs for windows (<c>w1</c>) and elements (<c>e12</c>), stable for a session: the same window or element gets the
/// same ref every time it is seen, so a ref from an earlier turn still names it. A ref is only a name; every action
/// re-resolves the identity behind it against the live element first (lessons ledger E3), so an element that is gone is
/// refused, never acted on by position. Bounded: past <see cref="Capacity"/> the oldest element refs expire.
/// </summary>
/// <param name="numbers">The sequence its refs are numbered from; tables that share one never give the same ref (its own by default).</param>
internal sealed class RefTable(RefNumbers? numbers = null)
{
    private readonly RefNumbers _numbers = numbers ?? new RefNumbers();
    private readonly Dictionary<string, string> _windowRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WindowId> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ElementIdentity> _windowRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _elementRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ElementIdentity> _elements = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();

    public int Capacity { get; init; } = 8192;

    public string Window(WindowId window)
    {
        lock (_gate)
        {
            if (_windowRefs.TryGetValue(window.Value, out var known)) return known;
            var r = "w" + _numbers.NextWindow().ToString(System.Globalization.CultureInfo.InvariantCulture);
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
            var r = "e" + _numbers.NextElement().ToString(System.Globalization.CultureInfo.InvariantCulture);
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

    /// <summary>The ref of an element its app rebuilt now names the new one (unless that has a ref already).</summary>
    public void Rebuilt(ElementIdentity was, ElementIdentity now)
    {
        lock (_gate)
        {
            if (_elementRefs.ContainsKey(Key(now)) || !_elementRefs.Remove(Key(was), out var r)) return;
            _elementRefs[Key(now)] = r;
            _elements[r] = now;
        }
    }

    /// <summary>
    /// The ref <see cref="Element"/> would return for <paramref name="identity"/> now, without issuing one: to measure a line
    /// that may not be shown. Never text to deliver: two elements without a ref preview as the same one.
    /// </summary>
    public string Preview(ElementIdentity identity)
    {
        lock (_gate)
            return _elementRefs.TryGetValue(Key(identity), out var known) ? known : "e" + _numbers.ComingElement.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public bool TryWindow(string? reference, out WindowId window)
    {
        lock (_gate) return _windows.TryGetValue(reference ?? "", out window);
    }

    /// <summary>
    /// Records the window's root element: the first node of its accessibility walk (window-vocabulary.yaml
    /// rules.window_identity). A window step acts through it, and it is re-resolved live before every action.
    /// </summary>
    public void WindowRoot(WindowId window, ElementIdentity root)
    {
        lock (_gate)
        {
            if (_windowRefs.TryGetValue(window.Value, out var r)) _windowRoots[r] = root;
        }
    }

    /// <summary>The window's root element identity, when a walk of the window has been seen.</summary>
    public bool TryWindowRoot(string? reference, out ElementIdentity root)
    {
        lock (_gate) return _windowRoots.TryGetValue(reference ?? "", out root!);
    }

    /// <summary>The window ref an element's identity belongs to, issuing one if the window is new.</summary>
    public string WindowOf(ElementIdentity identity) => Window(identity.Window);

    public bool TryElement(string? reference, out ElementIdentity identity) => LookUp(reference, out identity) == RefLookup.Found;

    /// <summary>
    /// The identity behind an element ref, or why there is none: <see cref="RefLookup.Expired"/> for a ref that was
    /// issued and is no longer known here (aged out, or from an earlier desktop: observe again),
    /// <see cref="RefLookup.Unknown"/> for one never issued.
    /// </summary>
    public RefLookup LookUp(string? reference, out ElementIdentity identity)
    {
        lock (_gate)
        {
            if (_elements.TryGetValue(reference ?? "", out identity!)) return RefLookup.Found;
            return reference is ['e', .. var digits] && long.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && _numbers.ElementGiven(n)
                ? RefLookup.Expired
                : RefLookup.Unknown;
        }
    }

    /// <summary>What the model is told about a ref that is <see cref="RefLookup.Expired"/>.</summary>
    public static string ExpiredMessage(string reference) => $"{reference} has expired: many elements were seen since, or it is from an earlier desktop or run, or from another agent.";

    private static string Key(ElementIdentity identity) => identity.Key;
}

/// <summary>
/// The numbers refs are made from, never given twice. Every agent of the process shares one: a ref from a desktop that is
/// gone, or from another agent, is then refused, never read as another element here. A number a conversation already shows
/// (<see cref="SeenRefs"/>) is skipped, one by one: text on a screen can use up the numbers it names, and no more.
/// </summary>
internal sealed class RefNumbers
{
    public static readonly RefNumbers Shared = new();

    private readonly Lock _gate = new();
    private readonly Sequence _windows = new(), _elements = new();

    /// <summary>The last window number given.</summary>
    public long Windows { get { lock (_gate) return _windows.Last; } }

    /// <summary>The last element number given.</summary>
    public long Elements { get { lock (_gate) return _elements.Last; } }

    /// <summary>The element number given next.</summary>
    public long ComingElement { get { lock (_gate) return _elements.Coming; } }

    /// <summary>The next numbers are higher than these: what an earlier process gave last.</summary>
    public void Past(long windows, long elements)
    {
        lock (_gate) { _windows.Past(windows); _elements.Past(elements); }
    }

    /// <summary>These numbers are never given.</summary>
    public void Skip(IEnumerable<long> windows, IEnumerable<long> elements)
    {
        lock (_gate) { _windows.Skip(windows); _elements.Skip(elements); }
    }

    /// <summary>Whether an element number was given, here or, as a conversation shows it, by someone else.</summary>
    public bool ElementGiven(long number)
    {
        lock (_gate) return number >= 1 && (number <= _elements.Last || _elements.IsSkipped(number));
    }

    public long NextWindow() { lock (_gate) return _windows.Next(); }

    public long NextElement() { lock (_gate) return _elements.Next(); }

    private sealed class Sequence
    {
        /// <summary>Only numbers still ahead: one already passed is never given anyway.</summary>
        private readonly SortedSet<long> _skipped = [];

        public long Last { get; private set; }

        public long Coming
        {
            get
            {
                var n = Last + 1;
                foreach (var s in _skipped)
                {
                    if (s != n) break;
                    n++;
                }
                return n;
            }
        }

        public long Next()
        {
            Past(Coming);
            return Last;
        }

        public void Past(long number)
        {
            if (number <= Last) return;
            Last = number;
            while (_skipped.Count > 0 && _skipped.Min <= number) _skipped.Remove(_skipped.Min);
        }

        public void Skip(IEnumerable<long> numbers)
        {
            foreach (var n in numbers) if (n > Last) _skipped.Add(n);
        }

        public bool IsSkipped(long number) => _skipped.Contains(number);
    }
}

internal enum RefLookup { Found, Expired, Unknown }

/// <summary>
/// What Observe keeps for a session: the refs, and the last tree delivered for each view (window, root and filters) so a
/// later read can return only what changed.
/// </summary>
internal sealed class ObserveState
{
    private readonly OrderedDictionary<string, TreeBaseline> _baselines = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public RefTable Refs { get; init; } = new();

    /// <summary>Views remembered; past this the oldest is forgotten (a later read of it returns the whole tree).</summary>
    public int BaselineCapacity { get; init; } = 64;

    private readonly Dictionary<string, ObserveTree> _lastTree = new(StringComparer.Ordinal);
    private string? _worked;

    /// <summary>The window last read, captured or acted in: where a batch that names no window starts.</summary>
    public string? WorkedIn
    {
        get { lock (_gate) return _worked; }
        set { lock (_gate) _worked = value; }
    }

    /// <summary>The last tree read of a window, as it was asked: Act reports what changed against it.</summary>
    public ObserveTree? LastTree(string window)
    {
        lock (_gate) return _lastTree.GetValueOrDefault(window);
    }

    public void ReadTree(ObserveTree request)
    {
        lock (_gate)
        {
            _lastTree[request.Window] = request with { Changes = false };
            _worked = request.Window;
        }
    }

    private readonly Queue<HashSet<string>> _given = new();

    /// <summary>Records the element refs one result gave the model (a run never hides an element whose ref is that recent).</summary>
    public void Gave(IEnumerable<string> references)
    {
        lock (_gate)
        {
            _given.Enqueue(references.ToHashSet(StringComparer.Ordinal));
            while (_given.Count > ProjectionRules.GivenRefResults) _given.Dequeue();
        }
    }

    /// <summary>Whether one of the last results gave the model this ref.</summary>
    public bool RecentlyGiven(string reference)
    {
        lock (_gate) return _given.Any(g => g.Contains(reference));
    }

    private readonly OrderedDictionary<string, CaptureOf> _captures = new(StringComparer.Ordinal);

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

    private readonly Dictionary<WindowId, IReadOnlySet<string>> _doubted = [];

    /// <summary>Remembers which elements of a window said they have the keyboard and were not believed, as last seen.</summary>
    public void Doubt(WindowId window, IReadOnlySet<string> elements)
    {
        lock (_gate)
            if (elements.Count > 0) _doubted[window] = elements;
            else _doubted.Remove(window);
    }

    public bool Doubted(ElementIdentity id)
    {
        lock (_gate) return _doubted.TryGetValue(id.Window, out var elements) && elements.Contains(id.Key);
    }

    /// <summary>The whole window as last seen, whatever part of it the read asked for: what Act compares with.</summary>
    public static string WholeView(string window) => window + "\u0002";

    public TreeBaseline? Baseline(string view)
    {
        lock (_gate) return _baselines.GetValueOrDefault(view);
    }

    public void Remember(string view, TreeBaseline baseline)
    {
        lock (_gate)
        {
            _baselines.Remove(view);
            _baselines.Add(view, baseline);
            while (_baselines.Count > BaselineCapacity) _baselines.RemoveAt(0);
        }
    }
}

/// <summary>The elements a tree read saw, by identity, and whether that read saw everything it was asked for.</summary>
/// <param name="Stopped">The walk stopped before the end (node budget, deadline): nothing missing from it is known gone.</param>
/// <param name="Cuts">Keys of the elements whose children the walk did not read: what is under them is unknown.</param>
internal sealed record TreeBaseline(IReadOnlyDictionary<string, Seen> Elements, bool Stopped, IReadOnlySet<string> Cuts);
