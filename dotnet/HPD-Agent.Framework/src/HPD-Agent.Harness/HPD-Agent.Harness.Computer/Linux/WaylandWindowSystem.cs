using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using W = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol;
using H = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol.ZwlrForeignToplevelHandleV1;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The Wayland window system through zwlr_foreign_toplevel_manager_v1 (window-vocabulary.yaml, <c>linux_wayland</c>,
/// requirement <c>wlr_foreign_toplevel</c>): the compositor announces every toplevel with its title, app id and state,
/// and takes activate, close, minimize and maximize requests on it. A toplevel carries no process id, so the AT-SPI
/// window maps to the one toplevel whose title is the accessible window's name; when none or several have it, the
/// route does not apply (never a guess). Wayland gives clients no window geometry: the frame comes from sway's IPC
/// where it runs, and is Unknown otherwise.
/// </summary>
internal sealed class WaylandWindowSystem : IWindowSystem
{
    private const string Manager = W.ZwlrForeignToplevelManagerV1.Name;

    private readonly WaylandClient _c;
    private readonly IAccessibleWindows? _a11y;
    private readonly object _gate = new();
    private readonly uint _seat;
    private readonly Dictionary<uint, Toplevel> _toplevels = [];
    private bool _disposed;

    private sealed class Toplevel
    {
        public string? Title, AppId;
        public HashSet<uint> State = [];
        public bool Closed;
        // Pending values until the next done event (the protocol's double buffering).
        public string? PendingTitle, PendingAppId;
        public HashSet<uint>? PendingState;
    }

    private WaylandWindowSystem(WaylandClient c, IAccessibleWindows? a11y)
    {
        _c = c;
        _a11y = a11y;
        _seat = c.Bind(W.WlSeat.Name, 1);
        var manager = c.Bind(Manager, 3);
        c.On(manager, OnManager);
        c.Roundtrip(TimeSpan.FromSeconds(2));
        c.Roundtrip(TimeSpan.FromSeconds(2)); // the toplevels' first done events
        _clipboard = WaylandClipboard.TryOpen();
        Requirements = _clipboard is null
            ? new HashSet<string>(StringComparer.Ordinal) { WindowRequirements.WlrForeignToplevel }
            : new HashSet<string>(StringComparer.Ordinal) { WindowRequirements.WlrForeignToplevel, WindowRequirements.DataControl };
    }

    /// <summary>Null when there is no compositor or it does not offer foreign toplevel management.</summary>
    public static WaylandWindowSystem? TryOpen(IAccessibleWindows? a11y = null)
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        if (!c.Has(Manager)) { c.Dispose(); return null; }
        return new WaylandWindowSystem(c, a11y);
    }

    private readonly WaylandClipboard? _clipboard;

    public WindowSystem System => WindowSystem.LinuxWayland;

    public async ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.DataControlRead || _clipboard is null) return ClipboardRead.Not(WindowAttempt.NotApplicable());
        var budget = TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) < deadline.Remaining ? TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) : deadline.Remaining;
        var text = await _clipboard.ReadAsync(budget, cancellationToken).ConfigureAwait(false);
        return new ClipboardRead(WindowAttempt.Sent("data control receive"), text, Evidence<long>.Absent("Wayland keeps no change counter"));
    }

    public async ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.DataControlWrite || _clipboard is null) return WindowAttempt.NotApplicable();
        return await _clipboard.WriteAsync(text, cancellationToken).ConfigureAwait(false)
            ? WindowAttempt.Sent("data control set_selection")
            : WindowAttempt.Uncertain("the compositor ended the connection");
    }

    public IReadOnlySet<string> Requirements { get; }

    /// <summary>The spec routes this backend runs; a unit test checks them against the generated ladders.</summary>
    internal static readonly IReadOnlySet<string> Built = new HashSet<string>(StringComparer.Ordinal)
    {
        WindowRouteIds.WlrActivate, WindowRouteIds.WlrClose, WindowRouteIds.WlrMinimize, WindowRouteIds.WlrMaximize, WindowRouteIds.WlrRestore,
        WindowRouteIds.DataControlRead, WindowRouteIds.DataControlWrite,
    };

    /// <summary>Spec routes not built yet, and why: KWin's protocol has no compositor in CI to prove it on.</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotBuilt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [WindowRouteIds.PlasmaActivate] = "KWin only; unproven", [WindowRouteIds.PlasmaClose] = "KWin only; unproven",
        [WindowRouteIds.PlasmaMinimize] = "KWin only; unproven", [WindowRouteIds.PlasmaMaximize] = "KWin only; unproven",
        [WindowRouteIds.PlasmaRestore] = "KWin only; unproven",
        [WindowRouteIds.PortalClipboardRead] = "GNOME's portal clipboard: needs a granted RemoteDesktop session",
        [WindowRouteIds.PortalClipboardWrite] = "GNOME's portal clipboard: needs a granted RemoteDesktop session",
    };

    public async ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (found, why) = await HandleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (found is not { } handle) return why is null ? WindowAttempt.NotApplicable("no toplevel for it") : WindowAttempt.Refuse(RefusalCode.AmbiguousTarget, why);
            var top = _toplevels[handle];
            switch (route)
            {
                case WindowRouteIds.WlrActivate:
                    if (_seat == 0) return WindowAttempt.NotApplicable("no wl_seat");
                    _c.Send(handle, H.Request.Activate, new WireWriter().Object(_seat));
                    break;
                case WindowRouteIds.WlrClose:
                    _c.Send(handle, H.Request.Close, new WireWriter());
                    break;
                case WindowRouteIds.WlrMinimize:
                    _c.Send(handle, H.Request.SetMinimized, new WireWriter());
                    break;
                case WindowRouteIds.WlrMaximize:
                    _c.Send(handle, H.Request.SetMaximized, new WireWriter());
                    break;
                case WindowRouteIds.WlrRestore:
                    if (top.State.Contains(H.State.Minimized)) _c.Send(handle, H.Request.UnsetMinimized, new WireWriter());
                    if (top.State.Contains(H.State.Maximized)) _c.Send(handle, H.Request.UnsetMaximized, new WireWriter());
                    break;
                default:
                    return WindowAttempt.NotApplicable();
            }
            return _c.Roundtrip(TimeSpan.FromSeconds(1)) ? WindowAttempt.Sent(route) : WindowAttempt.Uncertain(_c.Error ?? "the compositor did not answer");
        }
    }

    public async ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        var (found, why) = await HandleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        var (sway, _) = await WindowMatch.FindAsync(_a11y, window, () => SwayIpc.Candidates(window), deadline, cancellationToken, placed: false).ConfigureAwait(false);
        lock (_gate)
        {
            if (found is not { } handle) return why is null ? WindowState.Gone("no toplevel for it") : WindowState.Unreadable(why);
            var s = _toplevels[handle].State;
            var frame = sway is not null
                ? Evidence<Rect>.Known(sway.Rects[0])
                : Evidence<Rect>.Unknown("Wayland gives clients no window geometry");
            return new WindowState(Evidence.True, Evidence<bool>.Known(s.Contains(H.State.Minimized)), Evidence<bool>.Known(s.Contains(H.State.Maximized)), frame,
                Evidence<bool>.Known(s.Contains(H.State.Activated)));
        }
    }

    /// <summary>
    /// The toplevel the id is (<see cref="WindowMatch"/>). The protocol gives a toplevel no process or place, only a title and
    /// whether it is activated, so every toplevel is a candidate and only its title or activity can single one out.
    /// </summary>
    private async ValueTask<(uint? Handle, string? Why)> HandleAsync(WindowId window, Deadline deadline, CancellationToken ct)
    {
        if (_a11y is null) return (null, "no accessibility backend to read its name from");
        var (match, why) = await WindowMatch.FindAsync(_a11y, window, () =>
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _c.Roundtrip(TimeSpan.FromMilliseconds(500));
                return _toplevels.Where(t => !t.Value.Closed).Select(t => new WindowCandidate<uint>(t.Key, t.Value.Title, [], t.Value.State.Contains(H.State.Activated))).ToList();
            }
        }, deadline, ct, placed: false).ConfigureAwait(false);
        // Titles of other applications count here, so only an exact title is accepted.
        return match is not null && match.Title == (await _a11y.ReadWindowAsync(window, deadline, ct).ConfigureAwait(false))?.Title ? (match.Id, null) : (null, match is null ? why : "no toplevel has the window's title");
    }

    // ---------------------------------------------------------------- events (on the dispatching thread, under _gate)

    private void OnManager(ushort opcode, ref WireReader r)
    {
        if (opcode != W.ZwlrForeignToplevelManagerV1.Event.Toplevel) return;
        var id = r.Uint();
        _toplevels[id] = new Toplevel();
        _c.On(id, (ushort op, ref WireReader a) => OnHandle(id, op, ref a));
    }

    private void OnHandle(uint id, ushort opcode, ref WireReader r)
    {
        if (!_toplevels.TryGetValue(id, out var t)) return;
        switch (opcode)
        {
            case H.Event.Title: t.PendingTitle = r.String(); break;
            case H.Event.AppId: t.PendingAppId = r.String(); break;
            case H.Event.State:
            {
                var bytes = r.Array();
                var state = new HashSet<uint>();
                for (var i = 0; i + 4 <= bytes.Length; i += 4) state.Add(BitConverter.ToUInt32(bytes, i));
                t.PendingState = state;
                break;
            }
            case H.Event.Done: // apply what was pending
                if (t.PendingTitle is not null) t.Title = t.PendingTitle;
                if (t.PendingAppId is not null) t.AppId = t.PendingAppId;
                if (t.PendingState is not null) t.State = t.PendingState;
                t.PendingTitle = t.PendingAppId = null;
                t.PendingState = null;
                break;
            case H.Event.Closed: t.Closed = true; break;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _clipboard?.Dispose(); _c.Dispose(); _disposed = true; }
        }
        return ValueTask.CompletedTask;
    }
}
