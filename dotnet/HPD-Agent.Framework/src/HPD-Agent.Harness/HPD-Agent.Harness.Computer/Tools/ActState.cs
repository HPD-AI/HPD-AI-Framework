using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What Act keeps for one sandbox session, beside the refs: the input lock, the replay store, when input was last sent
/// (a settle wait's baseline), and the change feed waits re-read on.
/// </summary>
internal sealed class ActState
{
    private readonly Func<CancellationToken, ValueTask<ChangeFeed?>>? _subscribe;
    private Task<ChangeFeed?>? _feed;
    private readonly object _gate = new();
    private long _lastInputTicks = DateTimeOffset.MinValue.UtcTicks;

    /// <param name="subscribe">Starts the session's change subscription (every app, every kind), or null when the desktop has no events.</param>
    /// <param name="replay">The replay store, when it outlives this state (its own by default).</param>
    public ActState(Func<CancellationToken, ValueTask<ChangeFeed?>>? subscribe = null, ReplayStore? replay = null)
    {
        _subscribe = subscribe;
        Replay = replay ?? new ReplayStore();
    }

    /// <summary>Held for the whole of one Act call: a batch runs without another call's input in between.</summary>
    public SemaphoreSlim Input { get; } = new(1, 1);

    public ReplayStore Replay { get; }

    /// <summary>When the last input of this session was sent: what a settle wait counts changes from.</summary>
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

    /// <summary>A save its app asked something about, until it is answered.</summary>
    public SaveQuestion? SaveAsked { get; set; }

    /// <summary>Called with each app Act opened: it stops with the session.</summary>
    public Action<IProcessInvocationHandle>? Opened { get; init; }

    /// <summary>The session's change feed, started on first use; null when the desktop offers no change events.</summary>
    public async ValueTask<ChangeFeed?> FeedAsync(CancellationToken ct)
    {
        if (_subscribe is null) return null;
        Task<ChangeFeed?> feed;
        lock (_gate)
        {
            // A subscription that failed is tried again by the next wait.
            if (_feed is null || _feed.IsFaulted || _feed.IsCanceled) _feed = Start();
            feed = _feed;
        }
        try { return await feed.WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    private async Task<ChangeFeed?> Start() => await _subscribe!(CancellationToken.None).ConfigureAwait(false);
}

/// <param name="Before">The windows that were there before it asked: the question is in one that was not.</param>
/// <param name="Within">Or in this one, when the question is a part of the document's window.</param>
internal sealed record SaveQuestion(int ProcessId, IReadOnlySet<WindowId> Before, WindowId? Within);

/// <summary>
/// Act results by function call id, kept <see cref="ActRules.ReplayKeepMs"/> (physical-vocabulary.yaml act.replay): the
/// same call delivered again returns its stored result and sends nothing. Ids outlive their results, so a repeat whose
/// result has gone is told so (replay_unknown) instead of running again.
/// </summary>
internal sealed class ReplayStore
{
    private readonly Dictionary<string, (DateTimeOffset At, ActResult Result)> _results = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly object _gate = new();

    /// <summary>Ids remembered after their results are gone; past this the oldest are forgotten.</summary>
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

    public void Keep(string key, ActResult result)
    {
        lock (_gate)
        {
            _results[key] = (Clock(), result);
            if (_seen.Add(key))
            {
                _seenOrder.Enqueue(key);
                while (_seenOrder.Count > SeenCapacity) _seen.Remove(_seenOrder.Dequeue());
            }
        }
    }

    private void Evict()
    {
        var cutoff = Clock() - TimeSpan.FromMilliseconds(ActRules.ReplayKeepMs);
        foreach (var key in _results.Where(r => r.Value.At < cutoff).Select(r => r.Key).ToList()) _results.Remove(key);
    }
}

internal enum ReplayLookup { New, Stored, Evicted }
