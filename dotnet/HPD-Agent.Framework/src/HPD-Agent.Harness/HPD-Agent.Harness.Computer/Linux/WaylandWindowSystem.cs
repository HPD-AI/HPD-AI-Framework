using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The Wayland window system through zwlr_foreign_toplevel_manager_v1 (window-vocabulary.yaml, <c>linux_wayland</c>,
/// requirement <c>wlr_foreign_toplevel</c>): the compositor announces every toplevel with its title, app id and state,
/// and takes activate, close, minimize and maximize requests on it. A toplevel carries no process id, so the AT-SPI
/// window maps to the one toplevel whose title is the accessible window's name; when none or several have it, the
/// route does not apply (never a guess). Wayland gives clients no window geometry: the frame comes from sway's IPC
/// where it runs, and is Unknown otherwise.
/// </summary>
public sealed class WaylandWindowSystem : IWindowSystem
{
    private const string Manager = "zwlr_foreign_toplevel_manager_v1";
    // zwlr_foreign_toplevel_handle_v1 requests and state values (wlr-foreign-toplevel-management-unstable-v1.xml).
    private const ushort SetMaximized = 0, UnsetMaximized = 1, SetMinimized = 2, UnsetMinimized = 3, Activate = 4, Close = 5;
    private const uint StateMaximized = 0, StateMinimized = 1, StateActivated = 2;

    private readonly WaylandClient _c;
    private readonly IAccessibilityBackend? _a11y;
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

    private WaylandWindowSystem(WaylandClient c, IAccessibilityBackend? a11y)
    {
        _c = c;
        _a11y = a11y;
        _seat = c.Bind("wl_seat", 1);
        var manager = c.Bind(Manager, 3);
        c.On(manager, OnManager);
        c.Roundtrip(TimeSpan.FromSeconds(2));
        c.Roundtrip(TimeSpan.FromSeconds(2)); // the toplevels' first done events
        Requirements = new HashSet<string>(StringComparer.Ordinal) { "wlr_foreign_toplevel" };
    }

    /// <summary>Null when there is no compositor or it does not offer foreign toplevel management.</summary>
    public static WaylandWindowSystem? TryOpen(IAccessibilityBackend? a11y = null)
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        if (!c.Has(Manager)) { c.Dispose(); return null; }
        return new WaylandWindowSystem(c, a11y);
    }

    public WindowSystem System => WindowSystem.LinuxWayland;

    public IReadOnlySet<string> Requirements { get; }

    public async ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var title = await TitleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _c.Roundtrip(TimeSpan.FromMilliseconds(500));
            if (Handle(title) is not { } handle) return WindowAttempt.NotApplicable(title is null ? "the window has no accessible name to find its toplevel by" : "no single toplevel has the window's title");
            var top = _toplevels[handle];
            switch (route)
            {
                case "wlr_activate":
                    if (_seat == 0) return WindowAttempt.NotApplicable("no wl_seat");
                    _c.Send(handle, Activate, new WireWriter().Object(_seat));
                    break;
                case "wlr_close":
                    _c.Send(handle, Close, new WireWriter());
                    break;
                case "wlr_minimize":
                    _c.Send(handle, SetMinimized, new WireWriter());
                    break;
                case "wlr_maximize":
                    _c.Send(handle, SetMaximized, new WireWriter());
                    break;
                case "wlr_restore":
                    if (top.State.Contains(StateMinimized)) _c.Send(handle, UnsetMinimized, new WireWriter());
                    if (top.State.Contains(StateMaximized)) _c.Send(handle, UnsetMaximized, new WireWriter());
                    break;
                default:
                    return WindowAttempt.NotApplicable();
            }
            return _c.Roundtrip(TimeSpan.FromSeconds(1)) ? WindowAttempt.Sent(route) : WindowAttempt.Uncertain(_c.Error ?? "the compositor did not answer");
        }
    }

    public async ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        var title = await TitleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _c.Roundtrip(TimeSpan.FromMilliseconds(500));
            if (Handle(title) is not { } handle)
                return title is null
                    ? new WindowState(Evidence<bool>.Unknown("no accessible name"), Evidence<bool>.Unknown("no accessible name"), Evidence<bool>.Unknown("no accessible name"), Evidence<Rect>.Unknown("no accessible name"), Evidence<bool>.Unknown("no accessible name"))
                    : WindowState.Gone("no toplevel has the window's title");
            var s = _toplevels[handle].State;
            var frame = X11Windows.TryPid(window, out var pid) && SwayIpc.Window(pid) is { } sway
                ? Evidence<Rect>.Known(sway.Content)
                : Evidence<Rect>.Unknown("Wayland gives clients no window geometry");
            return new WindowState(Evidence.True, Evidence<bool>.Known(s.Contains(StateMinimized)), Evidence<bool>.Known(s.Contains(StateMaximized)), frame,
                Evidence<bool>.Known(s.Contains(StateActivated)));
        }
    }

    private readonly Dictionary<WindowId, string> _titles = [];

    /// <summary>
    /// The accessible window's name. The last one seen is kept: a window that just closed is gone from the accessibility
    /// listing too, and its toplevel is found closed by that name.
    /// </summary>
    private async ValueTask<string?> TitleAsync(WindowId window, Deadline deadline, CancellationToken ct)
    {
        if (_a11y is null) return null;
        var inv = await _a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
        var title = inv.Windows.FirstOrDefault(w => w.Id == window)?.Title.ValueOr(null);
        lock (_gate)
        {
            if (title is not null) _titles[window] = title;
            else if (_titles.TryGetValue(window, out var last)) title = last;
        }
        return title;
    }

    private uint? Handle(string? title)
    {
        if (title is null) return null;
        var hits = _toplevels.Where(t => !t.Value.Closed && t.Value.Title == title).Select(t => t.Key).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    // ---------------------------------------------------------------- events (on the dispatching thread, under _gate)

    private void OnManager(ushort opcode, ref WireReader r)
    {
        if (opcode != 0) return; // toplevel(new_id); finished is opcode 1
        var id = r.Uint();
        _toplevels[id] = new Toplevel();
        _c.On(id, (ushort op, ref WireReader a) => OnHandle(id, op, ref a));
    }

    private void OnHandle(uint id, ushort opcode, ref WireReader r)
    {
        if (!_toplevels.TryGetValue(id, out var t)) return;
        switch (opcode)
        {
            case 0: t.PendingTitle = r.String(); break;
            case 1: t.PendingAppId = r.String(); break;
            case 4:
            {
                var bytes = r.Array();
                var state = new HashSet<uint>();
                for (var i = 0; i + 4 <= bytes.Length; i += 4) state.Add(BitConverter.ToUInt32(bytes, i));
                t.PendingState = state;
                break;
            }
            case 5: // done: apply what was pending
                if (t.PendingTitle is not null) t.Title = t.PendingTitle;
                if (t.PendingAppId is not null) t.AppId = t.PendingAppId;
                if (t.PendingState is not null) t.State = t.PendingState;
                t.PendingTitle = t.PendingAppId = null;
                t.PendingState = null;
                break;
            case 6: t.Closed = true; break;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _c.Dispose(); _disposed = true; }
        }
        return ValueTask.CompletedTask;
    }
}
