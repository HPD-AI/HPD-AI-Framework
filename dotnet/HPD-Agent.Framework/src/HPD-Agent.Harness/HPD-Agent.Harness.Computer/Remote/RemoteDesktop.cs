using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Remote;

/// <summary>An element held by the helper: its handle there, and its identity to resolve it again if the handle expired.</summary>
public sealed class RemoteElement : LiveElement
{
    internal RemoteElement(ElementIdentity identity, long handle) : base(identity) => Handle = handle;

    internal long Handle { get; }
}

/// <summary>
/// The agent side of the bridge: one connection to a helper (<see cref="RemoteDesktopServer"/>) and the backends it
/// offers, as the same interfaces the in-process backends implement. A helper that dies or does not answer makes results
/// Unknown (or an outcome whose delivery is uncertain), never a false "no".
/// </summary>
public sealed class RemoteDesktop : IAsyncDisposable
{
    /// <summary>Added to a call's own deadline before it is given up as unanswered.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    private readonly Stream _read, _write;
    private readonly Process? _process;
    private readonly IAsyncDisposable? _owner;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<(bool Ok, byte[] Body)>> _pending = new();
    private readonly ConcurrentDictionary<uint, ChangeFeed> _feeds = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private uint _nextId;

    private RemoteDesktop(Stream read, Stream write, Process? process, IAsyncDisposable? owner = null)
    {
        _read = read;
        _write = write;
        _process = process;
        _owner = owner;
        _reader = Task.Run(ReadLoopAsync);
        Ended = _reader.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public IAccessibilityBackend? Accessibility { get; private set; }
    public IInputBackend? Input { get; private set; }
    public ICaptureBackend? Capture { get; private set; }
    public IWindowSystem? Windows { get; private set; }

    /// <summary>The files the desktop's apps save, looked for where the helper runs.</summary>
    public IDocumentFiles? Documents { get; private set; }

    /// <summary>Why the connection ended, when it has.</summary>
    public string? Closed { get; private set; }

    /// <summary>
    /// Completes when the connection has ended: the helper closed it or exited (its sandbox unit stopped, say), or this
    /// side disposed it. <see cref="Closed"/> says why. It never faults.
    /// </summary>
    public Task Ended { get; }

    /// <summary>
    /// Connects over an existing stream pair (a sandbox process's stdout and stdin) and asks what the helper offers.
    /// <paramref name="owner"/> (the process handle, say) is disposed with the connection.
    /// </summary>
    public static async Task<RemoteDesktop> ConnectAsync(Stream fromHelper, Stream toHelper, Deadline deadline, CancellationToken ct = default, IAsyncDisposable? owner = null) =>
        await HelloAsync(new RemoteDesktop(fromHelper, toHelper, null, owner), deadline, ct).ConfigureAwait(false);

    /// <summary>Starts a helper process (stdin and stdout redirected; stderr inherited) and connects to it.</summary>
    public static async Task<RemoteDesktop> StartAsync(ProcessStartInfo helper, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        helper.RedirectStandardInput = true;
        helper.RedirectStandardOutput = true;
        helper.UseShellExecute = false;
        var p = Process.Start(helper) ?? throw new InvalidOperationException("the helper did not start");
        return await HelloAsync(new RemoteDesktop(p.StandardOutput.BaseStream, p.StandardInput.BaseStream, p), deadline, ct).ConfigureAwait(false);
    }

    private static async Task<RemoteDesktop> HelloAsync(RemoteDesktop d, Deadline deadline, CancellationToken ct)
    {
        var reply = await d.CallAsync(Op.Hello, [], deadline, ct).ConfigureAwait(false);
        if (reply is null) { await d.DisposeAsync().ConfigureAwait(false); throw new IOException($"the helper did not answer hello ({d.Closed})"); }
        var r = reply;
        var version = (uint)r.Int();
        if (version != Frames.Version) { await d.DisposeAsync().ConfigureAwait(false); throw new IOException($"helper protocol {version}, expected {Frames.Version}"); }
        bool hasA11y = r.Bool(), hasInput = r.Bool(), hasCapture = r.Bool();
        var platform = r.Int();
        var actions = r.List(x => (AccessibleAction)x.Int()).ToHashSet();
        var notes = r.List(x => x.Str()).ToHashSet(StringComparer.Ordinal);
        var inputRoutes = r.List(x => x.Str());
        var captureRoutes = r.List(x => x.Str());
        var events = r.Bool();
        bool hasWindows = r.Bool();
        var system = (WindowSystem)r.Int();
        var requirements = r.List(x => x.Str()).ToHashSet(StringComparer.Ordinal);
        if (r.Bool()) d.Documents = new RemoteDocumentFiles(d);
        if (hasA11y) d.Accessibility = events
            ? new RemoteAccessibilityEventsBackend(d, (AccessibilityPlatform)platform, new BackendCapabilities(actions, notes))
            : new RemoteAccessibilityBackend(d, (AccessibilityPlatform)platform, new BackendCapabilities(actions, notes));
        if (hasInput) d.Input = new RemoteInputBackend(d, Routes(inputRoutes));
        if (hasCapture) d.Capture = new RemoteCaptureBackend(d, Routes(captureRoutes));
        if (hasWindows) d.Windows = new RemoteWindowSystem(d, system, requirements);
        return d;
    }

    private static List<InputRoute> Routes(List<string> ids) => InputRouteCatalog.All.Where(r => ids.Contains(r.Id)).ToList();

    /// <summary>One request; null when the helper did not answer in time or the connection ended. A helper-side error throws.</summary>
    internal async Task<WireIn?> CallAsync(Op op, byte[] payload, Deadline deadline, CancellationToken ct)
    {
        if (Closed is not null) return null;
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<(bool, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await Frames.WriteAsync(_write, _writeGate, FrameKind.Request, id, op, payload, ct).ConfigureAwait(false);
            var wait = deadline.Remaining + Grace;
            var done = await Task.WhenAny(tcs.Task, Task.Delay(wait, ct)).ConfigureAwait(false);
            if (done != tcs.Task) return null;
            var (ok, body) = await tcs.Task.ConfigureAwait(false);
            if (!ok) throw new RemoteDesktopException(new WireIn(body).Str());
            return new WireIn(body);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A closed pipe: the helper is gone. Results become Unknown (callers map null), never an exception.
            Closed ??= e.Message;
            return null;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal void Listen(uint subscription, ChangeFeed feed) => _feeds[subscription] = feed;

    internal void Unlisten(uint subscription) => _feeds.TryRemove(subscription, out _);

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var frame = await Frames.ReadAsync(_read, _stop.Token).ConfigureAwait(false);
                if (frame is null) { Closed ??= (_read as IHelperOutput)?.Ending ?? "the helper closed the connection"; break; }
                var (kind, id, _, payload) = frame.Value;
                if (kind == FrameKind.Response && _pending.TryRemove(id, out var tcs))
                    tcs.TrySetResult((payload.Length > 0 && payload[0] == 0, payload.Length > 0 ? payload[1..] : []));
                else if (kind == FrameKind.Event && _feeds.TryGetValue(id, out var feed))
                {
                    var r = new WireIn(payload);
                    var overflowed = r.Bool();
                    // Stamped on arrival: a guest's clock is not this one, and settle compares against now.
                    foreach (var s in r.List(x => new ChangeSignal((EventKind)x.Int(), x.NInt(), x.Str(), DateTimeOffset.UtcNow) { Text = x.Str() is { Length: > 0 } text ? text : null })) feed.Publish(s);
                    if (overflowed) feed.Publish(new ChangeSignal(EventKind.StructureChanged, null, "remote backlog overflowed", DateTimeOffset.UtcNow));
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            Closed ??= e.Message;
        }
        Closed ??= "the helper connection ended";
        foreach (var t in _pending.Values) t.TrySetResult((false, new WireOut().Str(Closed).ToArray()));
    }

    public async ValueTask DisposeAsync()
    {
        Closed ??= "disposed";
        await _stop.CancelAsync().ConfigureAwait(false);
        try { _write.Dispose(); } catch (IOException) { }
        if (_process is not null)
        {
            try { if (!_process.WaitForExit(2000)) _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            _process.Dispose();
        }
        try { await _reader.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (_owner is not null) await _owner.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}

/// <summary>The helper reported an error for a request (a bug or a missing backend there, not an OS answer).</summary>
public sealed class RemoteDesktopException(string message) : Exception(message);

internal class RemoteAccessibilityBackend(RemoteDesktop d, AccessibilityPlatform platform, BackendCapabilities capabilities) : IAccessibilityBackend
{
    protected RemoteDesktop Desktop { get; } = d;

    public AccessibilityPlatform Platform { get; } = platform;

    public BackendCapabilities Capabilities { get; } = capabilities;

    private const string NoAnswer = "the computer helper did not answer";

    public async ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.ListWindows, new WireOut().Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return new WindowInventory([], false, [NoAnswer]);
        var windows = r.List(x => new WindowInfo(x.Window(), x.Int(), x.Ev(y => y.Str()), x.Ev(y => y.Rect()), x.Ev(y => y.Bool()), x.Ev(y => y.Str())));
        return new WindowInventory(windows, r.Bool(), r.List(x => x.Str()));
    }

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().Window(window).Int(query.MaxNodes).Int(query.MaxDepth).Int(query.MaxManagedChildren).Bool(query.Properties is not null);
        if (query.Properties is { } props) o.List(props.ToArray(), (w, p) => w.Int((int)p));
        o.NIdentity(query.Root).Bool(query.NativeFacts);
        var r = await Desktop.CallAsync(Op.ReadTree, o.Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return new ObservedTree(window, [], false, NoAnswer);
        return new ObservedTree(r.Window(), r.List(x => x.Node()), r.Bool(), r.NStr());
    }

    public async ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.Find, new WireOut().Window(window).Search(search).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.SearchResult() ?? new SearchResult(window, [], 0, false, NoAnswer, "remote");
    }

    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.Focused, new WireOut().Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev(x => x.Node()) ?? Evidence<ObservedNode>.Unknown(NoAnswer);
    }

    public async ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.MenuBar, new WireOut().Window(window).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev(x => x.Node()) ?? Evidence<ObservedNode>.Unknown(NoAnswer);
    }

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.Resolve, new WireOut().Identity(identity).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return Evidence<LiveElement>.Unknown(NoAnswer);
        return r.Ev<LiveElement>(x =>
        {
            var handle = x.Long();
            return new RemoteElement(x.Identity(), handle);
        });
    }

    private static WireOut Element(LiveElement element) =>
        element is RemoteElement e ? new WireOut().Long(e.Handle).Identity(e.Identity) : throw new ArgumentException("Not a remote element.", nameof(element));

    public async ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default)
    {
        var o = Element(element).Int((int)request.Action).NStr(request.Value).Deadline(deadline);
        var r = await Desktop.CallAsync(Op.Perform, o.ToArray(), deadline, ct).ConfigureAwait(false);
        // Sent but unanswered: the action may have happened. Uncertain, never "not delivered" and never "delivered".
        return r?.Outcome() ?? Outcome.Uncertain("remote.perform", NoAnswer);
    }

    public async ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default)
    {
        var o = Element(element).List(properties, (w, p) => w.Int((int)p)).Deadline(deadline);
        var r = await Desktop.CallAsync(Op.ReadProperties, o.ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Properties() ?? properties.Distinct().ToDictionary(p => p, _ => Evidence<string>.Unknown(NoAnswer));
    }

    public async ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default)
    {
        var o = Element(table).Int((int)operation).Int(cell.Row).Int(cell.Column).Deadline(deadline);
        var r = await Desktop.CallAsync(Op.ReadTable, o.ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev<IReadOnlyList<string>>(x => x.List(y => y.Str())) ?? Evidence<IReadOnlyList<string>>.Unknown(NoAnswer);
    }

    public async ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default)
    {
        var r = await Desktop.CallAsync(Op.Cell, Element(table).Int(cell.Row).Int(cell.Column).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev(x => x.Node()) ?? Evidence<ObservedNode>.Unknown(NoAnswer);
    }

    public async ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default)
    {
        var o = Element(element).Int((int)operation).Int(target.Start).Int(target.Length).NStr(target.Substring).Double(target.X).Double(target.Y).Deadline(deadline);
        var r = await Desktop.CallAsync(Op.Text, o.ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev(x =>
        {
            var text = x.NStr();
            var start = x.Int();
            var length = x.Int();
            var route = x.NStr();
            Rect? bounds = x.Bool() ? x.Rect() : null;
            var pieces = x.Bool() ? x.List(p => new TextPiece(p.Int(), p.Int(), p.Str(), p.Bool() ? p.Rect() : null, p.Bool() ? p.List(f => f.Str()) : null)) : null;
            return new TextAnswer(text, start, length, route, bounds) { Pieces = pieces };
        }) ?? Evidence<TextAnswer>.Unknown(NoAnswer);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask; // the connection is RemoteDesktop's
}

/// <summary>A remote accessibility backend whose helper also offers change events.</summary>
internal sealed class RemoteAccessibilityEventsBackend(RemoteDesktop d, AccessibilityPlatform platform, BackendCapabilities capabilities)
    : RemoteAccessibilityBackend(d, platform, capabilities), IAccessibilityEvents
{
    public async ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().NWindow(window).List(kinds.ToArray(), (w, k) => w.Int((int)k)).Deadline(deadline);
        var r = await Desktop.CallAsync(Op.Subscribe, o.ToArray(), deadline, ct).ConfigureAwait(false)
            ?? throw new RemoteDesktopException("the computer helper did not answer the subscription");
        var id = (uint)r.Int();
        var sub = new RemoteSubscription(Desktop, id, r.List(x => (EventKind)x.Int()).ToHashSet());
        Desktop.Listen(id, sub.Feed);
        return sub;
    }

    private sealed class RemoteSubscription(RemoteDesktop d, uint id, IReadOnlySet<EventKind> listening) : IChangeSubscription
    {
        public ChangeFeed Feed { get; } = new();

        public IReadOnlySet<EventKind> Listening { get; } = listening;

        public async ValueTask DisposeAsync()
        {
            d.Unlisten(id);
            await d.CallAsync(Op.Unsubscribe, new WireOut().Int((int)id).ToArray(), Deadline.After(TimeSpan.FromSeconds(2)), default).ConfigureAwait(false);
        }
    }
}

internal sealed class RemoteInputBackend(RemoteDesktop d, IReadOnlyList<InputRoute> routes) : IInputBackend
{
    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = routes;

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().Input(request).NWindow(target).Int((int)allowed).Deadline(deadline);
        var r = await d.CallAsync(Op.SendInput, o.ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Outcome() ?? Outcome.Uncertain("remote.input", "the computer helper did not answer");
    }

    public async ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken ct = default)
    {
        var r = await d.CallAsync(Op.Reaches, new WireOut().Identity(field).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r?.Ev(x => x.Bool()) ?? Evidence<bool>.Unknown("the computer helper did not answer");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class RemoteCaptureBackend(RemoteDesktop d, IReadOnlyList<InputRoute> routes) : ICaptureBackend
{
    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = routes;

    /// <summary>A mirror of the helper's ledger: captures keep the helper's ids, and pointer input is mapped there.</summary>
    public CaptureLedger Ledger { get; } = new();

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().Int((int)target.Kind).NWindow(target.Window).Bool(target.Region.HasValue);
        if (target.Region is { } region) o.Rect(region);
        o.NStr(target.DisplayId).Bool(target.Crop.HasValue);
        if (target.Crop is { } crop) o.Rect(crop);
        o.Ms(settle).Deadline(deadline);
        var r = await d.CallAsync(Op.Capture, o.ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the computer helper did not answer");
        if (!r.Bool()) return CaptureShot.Refused((RefusalCode)r.Int(), r.NStr());
        var c = new CapturedImage(r.Str(), r.Str(), r.Bytes(), r.Int(), r.Int(), r.Rect(), r.Double(), r.Double(), r.Bool(), r.NStr());
        var window = r.NWindow();
        var windowRect = r.Rect();
        Ledger.Adopt(c.CaptureId, c.Width, c.Height, c.NativeBounds, window, windowRect);
        return CaptureShot.Taken(c);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class RemoteDocumentFiles(RemoteDesktop d) : IDocumentFiles
{
    public async ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().Int(processId).List(titles, (w, t) => w.Str(t)).Ms(since).Deadline(deadline);
        var r = await d.CallAsync(Op.DocumentsWritten, o.ToArray(), deadline, ct).ConfigureAwait(false);
        return r is null ? new([], false, "the computer helper did not answer") : new(r.List(x => new DocumentWrite(x.Str(), x.Ms())), r.Bool(), r.NStr(), r.Bool());
    }
}

internal sealed class RemoteWindowSystem(RemoteDesktop d, WindowSystem system, IReadOnlySet<string> requirements) : IWindowSystem
{
    public WindowSystem System { get; } = system;
    public IReadOnlySet<string> Requirements { get; } = requirements;

    public async ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken ct = default)
    {
        var o = new WireOut().Str(route).Window(window).Int((int)request.Operation).Bool(request.Placement.HasValue);
        if (request.Placement is { } p) o.Rect(p);
        var r = await d.CallAsync(Op.WindowRun, o.Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return WindowAttempt.Uncertain("the computer helper did not answer");
        var kind = (WindowAttemptKind)r.Int();
        var detail = r.NStr();
        RefusalCode? code = r.Bool() ? (RefusalCode)r.Int() : null;
        return new WindowAttempt(kind, detail, code);
    }

    public async ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken ct = default)
    {
        var r = await d.CallAsync(Op.ClipboardRead, new WireOut().Str(route).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null) return ClipboardRead.Not(WindowAttempt.Uncertain("the computer helper did not answer"));
        var attempt = Attempt(r);
        return new ClipboardRead(attempt, r.Ev(x => x.Str()), r.Ev(x => x.Long()));
    }

    public async ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken ct = default)
    {
        var r = await d.CallAsync(Op.ClipboardWrite, new WireOut().Str(route).Str(text).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        return r is null ? WindowAttempt.Uncertain("the computer helper did not answer") : Attempt(r);
    }

    private static WindowAttempt Attempt(WireIn r)
    {
        var kind = (WindowAttemptKind)r.Int();
        var detail = r.NStr();
        RefusalCode? code = r.Bool() ? (RefusalCode)r.Int() : null;
        return new WindowAttempt(kind, detail, code);
    }

    public async ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken ct = default)
    {
        var r = await d.CallAsync(Op.WindowRead, new WireOut().Window(window).Deadline(deadline).ToArray(), deadline, ct).ConfigureAwait(false);
        if (r is null)
        {
            var u = "the computer helper did not answer";
            return new WindowState(Evidence<bool>.Unknown(u), Evidence<bool>.Unknown(u), Evidence<bool>.Unknown(u), Evidence<Rect>.Unknown(u), Evidence<bool>.Unknown(u));
        }
        return r.WindowState();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A helper's output that can say why it ended.</summary>
internal interface IHelperOutput
{
    /// <summary>Why the output ended, with the last the helper wrote to its diagnostics.</summary>
    string Ending { get; }
}
