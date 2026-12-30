using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Remote;

/// <summary>
/// Serves backends over a stream pair (a helper's stdin and stdout): each request runs concurrently and its response is
/// written when it completes; change events from subscriptions are pushed as event frames. Live elements stay here, in a
/// bounded handle table; the agent side holds handles and identities. Nothing but frames is written to the output
/// stream, so a helper must log to stderr.
/// </summary>
internal sealed class RemoteDesktopServer
{
    private const int HandleCapacity = 4096;

    private readonly IAccessibilityBackend? _a11y;
    private readonly IInputBackend? _input;
    private readonly ICaptureBackend? _capture;
    private readonly IWindowSystem? _windows;
    private readonly IDocumentFiles? _documents;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<long, LiveElement> _handles = [];
    private readonly Queue<long> _handleOrder = new();
    private readonly Dictionary<uint, IChangeSubscription> _subscriptions = [];
    private readonly List<Task> _pumps = [];
    private long _nextHandle;
    private uint _nextSubscription;

    public RemoteDesktopServer(IAccessibilityBackend? accessibility, IInputBackend? input, ICaptureBackend? capture, IWindowSystem? windows = null, IDocumentFiles? documents = null)
    {
        _documents = documents;
        _windows = windows;
        _a11y = accessibility;
        _input = input;
        _capture = capture;
    }

    /// <summary>Serves until the input stream ends or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var frame = await Frames.ReadAsync(input, stop.Token).ConfigureAwait(false);
                if (frame is null) break;
                var (kind, id, op, payload) = frame.Value;
                if (kind != FrameKind.Request) continue;
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(() => HandleAsync(output, id, op, payload, stop.Token), stop.Token));
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var tasks in (List<Task>[])[running, _pumps]) // a request still running may start a pump
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            foreach (var s in _subscriptions.Values) await s.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(Stream output, uint id, Op op, WireIn payload, CancellationToken ct)
    {
        WireOut reply;
        try
        {
            reply = await DispatchAsync(output, op, payload, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            reply = new WireOut().Byte(1).Str($"{e.GetType().Name}: {e.Message}");
        }
        await Frames.WriteAsync(output, _writeGate, FrameKind.Response, id, op, reply, ct).ConfigureAwait(false);
    }

    private async Task<WireOut> DispatchAsync(Stream output, Op op, WireIn r, CancellationToken ct)
    {
        var o = new WireOut().Byte(0);
        switch (op)
        {
            case Op.Hello:
                o.Int((int)Frames.Version).Bool(_a11y is not null).Bool(_input is not null).Bool(_capture is not null);
                o.Int(_a11y is null ? -1 : (int)_a11y.Platform);
                o.List(_a11y?.Capabilities.Actions, (w, a) => w.Int((int)a));
                o.List(_a11y?.Capabilities.Notes, (w, n) => w.Str(n));
                o.List(_input?.AvailableRoutes, (w, x) => w.Str(x.Id));
                o.List(_capture?.AvailableRoutes, (w, x) => w.Str(x.Id));
                o.Bool(_a11y is IAccessibilityEvents);
                o.Bool(_windows is not null).Int((int)(_windows?.System ?? 0)).List(_windows?.Requirements, (w, x) => w.Str(x));
                o.Bool(_documents is not null);
                break;
            case Op.DocumentsWritten:
            {
                if (_documents is null) throw new NotSupportedException("no document files");
                var processId = r.Int();
                var titles = r.List(x => x.Str());
                var since = r.Ms();
                var written = await _documents.WrittenAsync(processId, titles, since, r.Deadline(), ct).ConfigureAwait(false);
                o.List(written.Files, (w, f) => w.Str(f.Path).Ms(f.Age)).Bool(written.Complete).NStr(written.Reason).Bool(written.Asking);
                break;
            }
            case Op.WindowRun:
            {
                if (_windows is null) throw new NotSupportedException("no window system");
                var routeId = r.Str();
                var window = r.Window();
                var request = new WindowRequest((WindowSubject)r.Int(), r.Bool() ? r.Rect() : null);
                var attempt = await _windows.RunAsync(routeId, window, request, r.Deadline(), ct).ConfigureAwait(false);
                o.Int((int)attempt.Kind).NStr(attempt.Detail).Bool(attempt.Refusal.HasValue);
                if (attempt.Refusal is { } code) o.Int((int)code);
                break;
            }
            case Op.ClipboardRead:
            {
                if (_windows is null) throw new NotSupportedException("no window system");
                var routeId = r.Str();
                var read = await _windows.ReadClipboardAsync(routeId, r.Deadline(), ct).ConfigureAwait(false);
                o.Int((int)read.Attempt.Kind).NStr(read.Attempt.Detail).Bool(read.Attempt.Refusal.HasValue);
                if (read.Attempt.Refusal is { } code) o.Int((int)code);
                o.Ev(read.Text, (w, v) => w.Str(v)).Ev(read.ChangeCount, (w, v) => w.Long(v));
                break;
            }
            case Op.ClipboardWrite:
            {
                if (_windows is null) throw new NotSupportedException("no window system");
                var routeId = r.Str();
                var text = r.Str();
                var attempt = await _windows.WriteClipboardAsync(routeId, text, r.Deadline(), ct).ConfigureAwait(false);
                o.Int((int)attempt.Kind).NStr(attempt.Detail).Bool(attempt.Refusal.HasValue);
                if (attempt.Refusal is { } code) o.Int((int)code);
                break;
            }
            case Op.WindowRead:
            {
                if (_windows is null) throw new NotSupportedException("no window system");
                var window = r.Window();
                o.WindowState(await _windows.ReadAsync(window, r.Deadline(), ct).ConfigureAwait(false));
                break;
            }
            case Op.ListWindows:
            {
                var inv = await A11y.ListWindowsAsync(r.Deadline(), ct).ConfigureAwait(false);
                o.List(inv.Windows, (w, x) => w.Window(x.Id).Int(x.ProcessId).Ev(x.Title, (w2, v) => w2.Str(v)).Ev(x.Bounds, (w2, v) => w2.Rect(v)).Ev(x.Focused, (w2, v) => w2.Bool(v)).Ev(x.App, (w2, v) => w2.Str(v)).Bool(x.Silent));
                o.Bool(inv.Complete).List(inv.Issues, (w, s) => w.Str(s));
                break;
            }
            case Op.ReadTree:
            {
                var window = r.Window();
                var (maxNodes, maxDepth, maxManaged) = (r.Int(), r.Int(), r.Int());
                var props = r.Bool() ? r.List(x => (Property)x.Int()).ToHashSet() : null;
                var query = new TreeQuery(maxNodes, maxDepth, maxManaged, props, r.NIdentity(), r.Bool(), r.Bool());
                var tree = await A11y.ReadTreeAsync(window, query, r.Deadline(), ct).ConfigureAwait(false);
                o.Window(tree.Window).List(tree.Nodes, (w, n) => w.Node(n)).Bool(tree.Complete).NStr(tree.IncompleteReason);
                break;
            }
            case Op.Find:
            {
                var window = r.Window();
                var search = r.Search();
                o.SearchResult(await A11y.FindAsync(window, search, r.Deadline(), ct).ConfigureAwait(false));
                break;
            }
            case Op.Focused:
                o.Ev(await A11y.FocusedAsync(r.Deadline(), ct).ConfigureAwait(false), (w, n) => w.Node(n));
                break;
            case Op.MenuBar:
            {
                var window = r.Window();
                o.Ev(await A11y.MenuBarAsync(window, r.Deadline(), ct).ConfigureAwait(false), (w, n) => w.Node(n));
                break;
            }
            case Op.Resolve:
            {
                var identity = r.Identity();
                var live = await A11y.ResolveAsync(identity, r.Deadline(), ct).ConfigureAwait(false);
                o.Ev(live, (w, el) => w.Long(Remember(el)).Identity(el.Identity));
                break;
            }
            case Op.Perform:
            {
                var el = await ElementAsync(r, ct).ConfigureAwait(false);
                var request = new AccessibleActionRequest((AccessibleAction)r.Int(), r.NStr());
                var deadline = r.Deadline();
                o.Outcome(el.IsKnown ? await A11y.PerformAsync(el.Value!, request, deadline, ct).ConfigureAwait(false) : Stale(el, "perform"));
                break;
            }
            case Op.ReadProperties:
            {
                var el = await ElementAsync(r, ct).ConfigureAwait(false);
                var props = r.List(x => (Property)x.Int());
                var deadline = r.Deadline();
                o.Properties(el.IsKnown
                    ? await A11y.ReadPropertiesAsync(el.Value!, props, deadline, ct).ConfigureAwait(false)
                    : props.Distinct().ToDictionary(p => p, _ => el.IsAbsent ? Evidence<string>.Absent(el.Reason) : Evidence<string>.Unknown(el.Reason)));
                break;
            }
            case Op.ReadTable:
            {
                var el = await ElementAsync(r, ct).ConfigureAwait(false);
                var operation = (TableOperation)r.Int();
                var cell = new TableCellAddress(r.Int(), r.Int());
                var deadline = r.Deadline();
                var result = el.IsKnown ? await A11y.ReadTableAsync(el.Value!, operation, cell, deadline, ct).ConfigureAwait(false) : Fail<IReadOnlyList<string>>(el);
                o.Ev(result, (w, l) => w.List(l, (w2, s) => w2.Str(s)));
                break;
            }
            case Op.Cell:
            {
                var el = await ElementAsync(r, ct).ConfigureAwait(false);
                var cell = new TableCellAddress(r.Int(), r.Int());
                var deadline = r.Deadline();
                o.Ev(el.IsKnown ? await A11y.CellAsync(el.Value!, cell, deadline, ct).ConfigureAwait(false) : Fail<ObservedNode>(el), (w, n) => w.Node(n));
                break;
            }
            case Op.Text:
            {
                var el = await ElementAsync(r, ct).ConfigureAwait(false);
                var operation = (TextOperation)r.Int();
                var target = new TextTarget(r.Int(), r.Int(), r.NStr() ?? "", r.Double(), r.Double());
                var deadline = r.Deadline();
                var result = el.IsKnown ? await A11y.TextAsync(el.Value!, operation, target, deadline, ct).ConfigureAwait(false) : Fail<TextAnswer>(el);
                o.Ev(result, (w, a) =>
                {
                    w.NStr(a.Text).Int(a.Start).Int(a.Length).NStr(a.Route).Bool(a.Bounds.HasValue);
                    if (a.Bounds is { } b) w.Rect(b);
                    w.Bool(a.Pieces is not null);
                    if (a.Pieces is null) return;
                    w.List(a.Pieces, (o2, p) =>
                    {
                        o2.Int(p.Start).Int(p.Length).Str(p.Text).Bool(p.Bounds.HasValue);
                        if (p.Bounds is { } at) o2.Rect(at);
                        o2.Bool(p.Format is not null);
                        if (p.Format is { } format) o2.List(format, (o3, f) => o3.Str(f));
                        o2.Bool(p.ParagraphUnknown);
                    });
                });
                break;
            }
            case Op.Subscribe:
            {
                if (_a11y is not IAccessibilityEvents events) throw new NotSupportedException("the backend offers no change events");
                var window = r.NWindow();
                var kinds = r.List(x => (EventKind)x.Int()).ToHashSet();
                var sub = await events.SubscribeAsync(window, kinds, r.Deadline(), ct).ConfigureAwait(false);
                uint subId;
                lock (_gate)
                {
                    subId = ++_nextSubscription;
                    _subscriptions[subId] = sub;
                    _pumps.RemoveAll(t => t.IsCompleted);
                    _pumps.Add(PumpEventsAsync(output, subId, sub.Feed, ct));
                }
                o.Int((int)subId).List(sub.Listening, (w, k) => w.Int((int)k));
                break;
            }
            case Op.Unsubscribe:
            {
                var subId = (uint)r.Int();
                IChangeSubscription? sub;
                lock (_gate) { if (_subscriptions.Remove(subId, out sub)) { } }
                if (sub is not null) await sub.DisposeAsync().ConfigureAwait(false);
                break;
            }
            case Op.Reaches:
            {
                if (_input is null) throw new NotSupportedException("no input backend");
                var field = r.Identity();
                o.Ev(await _input.ReachesAsync(field, r.Deadline(), ct).ConfigureAwait(false), (w, v) => w.Bool(v));
                break;
            }
            case Op.SendInput:
            {
                if (_input is null) throw new NotSupportedException("no input backend");
                var request = r.Input();
                var target = r.NWindow();
                var allowed = (Effect)r.Int();
                o.Outcome(await _input.SendAsync(request, target, allowed, r.Deadline(), ct).ConfigureAwait(false));
                break;
            }
            case Op.Capture:
            {
                if (_capture is null) throw new NotSupportedException("no capture backend");
                var target = new CaptureTarget((CaptureTargetKind)r.Int(), r.NWindow(), r.Bool() ? r.Rect() : null, r.NStr(), r.Bool() ? r.Rect() : null);
                var settle = r.Ms();
                var shot = await _capture.CaptureAsync(target, settle, r.Deadline(), ct).ConfigureAwait(false);
                // A shot: Bool(taken), then the image and its ledger entry, or the refusal code and its detail.
                o.Bool(shot.Ok);
                if (shot.Image is { } c)
                {
                    o.Str(c.CaptureId).Str(c.MediaType).Bytes(c.Bytes.Span).Int(c.Width).Int(c.Height).Rect(c.NativeBounds)
                     .Double(c.ScaleX).Double(c.ScaleY).Bool(c.Quiescent).NStr(c.Route).Bool(c.Changed is not null);
                    if (c.Changed is { } changed) o.List(changed, (w, x) => w.Rect(x));
                    // The ledger entry, so the agent side can mirror it (the window rect may differ from the pixels' bounds).
                    var has = _capture.Ledger.TryGet(c.CaptureId, out _, out _, out _, out var window, out var windowRect);
                    o.NWindow(has ? window : null).Rect(has ? windowRect : c.NativeBounds);
                }
                else o.Int((int)shot.Refusal!.Value).NStr(shot.Detail);
                break;
            }
            default:
                throw new NotSupportedException($"unknown operation {op}");
        }
        return o;
    }

    private IAccessibilityBackend A11y => _a11y ?? throw new NotSupportedException("no accessibility backend");

    /// <summary>The element a request names: its handle if still held, else resolved again from its identity.</summary>
    private async Task<Evidence<LiveElement>> ElementAsync(WireIn r, CancellationToken ct)
    {
        var handle = r.Long();
        var identity = r.Identity();
        lock (_gate)
            if (_handles.TryGetValue(handle, out var held)) return Evidence<LiveElement>.Known(held);
        var again = await A11y.ResolveAsync(identity, Deadline.After(TimeSpan.FromSeconds(5)), ct).ConfigureAwait(false);
        if (again.IsKnown) Remember(again.Value!, handle);
        return again;
    }

    private long Remember(LiveElement el, long? handle = null)
    {
        lock (_gate)
        {
            var h = handle ?? ++_nextHandle;
            if (!_handles.ContainsKey(h)) _handleOrder.Enqueue(h);
            _handles[h] = el;
            while (_handleOrder.Count > HandleCapacity) _handles.Remove(_handleOrder.Dequeue());
            return h;
        }
    }

    private static Outcome Stale(Evidence<LiveElement> el, string what) =>
        Outcome.Refused(RefusalCode.StaleElement, $"remote.{what}", el.Reason);

    private static Evidence<T> Fail<T>(Evidence<LiveElement> el) =>
        el.IsAbsent ? Evidence<T>.Absent(el.Reason) : Evidence<T>.Unknown(el.Reason);

    /// <summary>Pushes a subscription's signals as event frames when they come, together those of the same 5 ms, until it is ended.</summary>
    private async Task PumpEventsAsync(Stream output, uint id, ChangeFeed feed, CancellationToken ct)
    {
        while (true)
        {
            var next = feed.NextAsync(TimeSpan.FromSeconds(1), ct); // before the drain, so a signal in between is not slept through
            var signals = feed.Drain(out var overflowed);
            lock (_gate) if (!_subscriptions.ContainsKey(id)) return;
            if (signals.Count > 0 || overflowed)
            {
                var payload = new WireOut().Bool(overflowed).List(signals, (w, s) => w.Int((int)s.Kind).NInt(s.ProcessId).Str(s.Native).Str(s.Text ?? ""));
                await Frames.WriteAsync(output, _writeGate, FrameKind.Event, id, Op.Subscribe, payload, ct).ConfigureAwait(false);
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
            await next.ConfigureAwait(false);
        }
    }
}
