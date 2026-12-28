using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What Act keeps for one desktop, beside the refs: the input lock, the replay store, and when input was last sent
/// (what a settle wait counts changes from).
/// </summary>
internal sealed class ActState
{
    private long _lastInputTicks = DateTimeOffset.MinValue.UtcTicks;

    /// <summary>Held for the whole of one Act call: a batch runs without another call's input in between.</summary>
    public SemaphoreSlim Input { get; } = new(1, 1);

    public ReplayStore Replay { get; } = new();

    /// <summary>When the last input was sent: what a settle wait counts changes from.</summary>
    public DateTimeOffset LastInput
    {
        get => new(Interlocked.Read(ref _lastInputTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _lastInputTicks, value.UtcTicks);
    }

    /// <summary>
    /// The window a click was last sent into, while nothing but keys and text followed it: the click chose where the keyboard
    /// is, so input may follow it there when the app does not say what has focus.
    /// </summary>
    public WindowId? Clicked { get; set; }

    /// <summary>Where each window stood when the pointer was last brought into it (physical-vocabulary.yaml <c>act.arrive_first</c>).</summary>
    public Dictionary<WindowId, Rect> Entered { get; } = [];

    /// <summary>The item the last step selected: keys without a target are for it (physical-vocabulary.yaml <c>act.selected_item</c>).</summary>
    public ElementIdentity? Selected { get; set; }

    /// <summary>The cell editor text was last typed into: a step on another cell ends that edit first.</summary>
    public CellEdit? Editing { get; set; }

    /// <summary>A save its app asked something about, until it is answered.</summary>
    public SaveQuestion? SaveAsked { get; set; }

    /// <summary>Called with each app Act opened: it stops with the desktop.</summary>
    public Action<IProcessInvocationHandle>? Opened { get; init; }
}

/// <param name="Cell">The cell that is edited.</param>
/// <param name="At">Its place, when it was named by one: a table can hand out a cell under a new identity.</param>
/// <param name="Editor">What holds the text until the edit ends.</param>
internal sealed record CellEdit(ElementIdentity Cell, ActCell? At, ElementIdentity Editor);

/// <param name="Before">The windows that were there before it asked: the question is in one that was not.</param>
/// <param name="Within">Or in this one, when the question is a part of the document's window.</param>
internal sealed record SaveQuestion(int ProcessId, IReadOnlySet<WindowId> Before, WindowId? Within);

/// <summary>
/// Act results by the key of the invocation they are of, kept <see cref="ActRules.ReplayKeepMs"/> (physical-vocabulary.yaml act.replay): the
/// same invocation run again returns its stored result and sends nothing. Keys outlive their results, so a repeat whose
/// result has gone, or that broke off before it had one, is told so (replay_unknown) instead of running again.
/// </summary>
internal sealed class ReplayStore
{
    private readonly Dictionary<string, (DateTimeOffset At, ActResult Result)> _results = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly object _gate = new();

    /// <summary>Keys remembered after their results are gone; past this the oldest are forgotten.</summary>
    public int SeenCapacity { get; init; } = 16_384;

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public ReplayLookup Find(string key, out ActResult? result)
    {
        lock (_gate)
        {
            Evict();
            if (_results.TryGetValue(key, out var kept)) { result = kept.Result; return ReplayLookup.Stored; }
            result = null;
            return _seen.Contains(key) ? ReplayLookup.Evicted : ReplayLookup.New;
        }
    }

    /// <summary>The call is about to send input: from here a repeat does not run it again, even when it ends without a result.</summary>
    public void Begin(string key)
    {
        lock (_gate) Remember(key);
    }

    public void Keep(string key, ActResult result)
    {
        lock (_gate)
        {
            _results[key] = (Clock(), result);
            Remember(key);
        }
    }

    private void Remember(string key)
    {
        if (!_seen.Add(key)) return;
        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > SeenCapacity) _seen.Remove(_seenOrder.Dequeue());
    }

    private void Evict()
    {
        var cutoff = Clock() - TimeSpan.FromMilliseconds(ActRules.ReplayKeepMs);
        foreach (var key in _results.Where(r => r.Value.At < cutoff).Select(r => r.Key).ToList()) _results.Remove(key);
    }
}

internal enum ReplayLookup { New, Stored, Evicted }
