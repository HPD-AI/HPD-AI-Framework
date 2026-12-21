using System.Runtime.InteropServices;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The X11 window system (window-vocabulary.yaml, <c>linux_x11</c>): EWMH and ICCCM client messages to a window manager
/// when one runs (<c>ewmh_window_manager</c>), core requests when none does. A window is the AT-SPI window id; it maps to
/// the X client window of its process (_NET_WM_PID), and when the process has several, the one whose title is the
/// accessible window's name. Every request is read back by the shared executor (<see cref="WindowOperations"/>).
/// </summary>
public sealed class X11WindowSystem : IWindowSystem
{
    // ClientMessage (X.h) and the XClientMessageEvent layout (LP64): type 0, serial 8, send_event 16, display 24,
    // window 32, message_type 40, format 48, data.l[5] 56.
    private const int ClientMessage = 33;
    private const nint SubstructureNotifyMask = 1 << 19, SubstructureRedirectMask = 1 << 20;
    private const long SourcePager = 2, IconicState = 3, NormalState = 1, StateRemove = 0, StateAdd = 1;

    private readonly nint _display;
    private readonly nuint _root;
    private readonly object _gate = new();
    private readonly IAccessibilityBackend? _a11y;
    private readonly HashSet<nuint> _supported = [];
    private readonly Dictionary<string, nuint> _atoms = new(StringComparer.Ordinal);
    private bool _disposed;

    private X11WindowSystem(nint display, IAccessibilityBackend? a11y)
    {
        Xlib.IgnoreErrors();
        _display = display;
        _root = Xlib.XDefaultRootWindow(display);
        _a11y = a11y;
        var requirements = new HashSet<string>(StringComparer.Ordinal);
        if (WindowManagerRuns())
        {
            requirements.Add(WindowRequirements.EwmhWindowManager);
            foreach (var a in Atoms(_root, Atom("_NET_SUPPORTED"))) _supported.Add(a);
        }
        _clipboard = X11Clipboard.TryOpen();
        if (_clipboard is not null) requirements.Add(WindowRequirements.OwnWindow);
        Requirements = requirements;
    }

    private readonly X11Clipboard? _clipboard;

    /// <param name="a11y">The accessibility backend, to tell a process's windows apart by the accessible window's name.</param>
    public static X11WindowSystem? TryOpen(IAccessibilityBackend? a11y = null)
    {
        if (string.IsNullOrEmpty(global::System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        return d == 0 ? null : new X11WindowSystem(d, a11y);
    }

    public WindowSystem System => WindowSystem.LinuxX11;

    public IReadOnlySet<string> Requirements { get; }

    /// <summary>The spec routes this backend runs; a unit test checks them against the generated ladders.</summary>
    internal static readonly IReadOnlySet<string> Built = new HashSet<string>(StringComparer.Ordinal)
    {
        WindowRouteIds.EwmhActiveWindow, WindowRouteIds.X11CoreFocus, WindowRouteIds.EwmhClose, WindowRouteIds.IcccmDelete, WindowRouteIds.IcccmIconify,
        WindowRouteIds.EwmhMaximize, WindowRouteIds.EwmhRestore, WindowRouteIds.EwmhMoveresize, WindowRouteIds.X11Configure,
        WindowRouteIds.X11SelectionRead, WindowRouteIds.X11SelectionOwn,
    };

    // ---------------------------------------------------------------- routes

    public async ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var title = await TitleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var client = Client(window, title);
            if (client == 0) return WindowAttempt.NotApplicable("no X window for it");
            var managed = Requirements.Contains(WindowRequirements.EwmhWindowManager);
            switch (route)
            {
                case WindowRouteIds.EwmhActiveWindow when managed && Supports("_NET_ACTIVE_WINDOW"):
                    Message(client, "_NET_ACTIVE_WINDOW", SourcePager, 0, 0);
                    return WindowAttempt.Sent("_NET_ACTIVE_WINDOW");
                case WindowRouteIds.X11CoreFocus when !managed:
                    Xlib.XMapRaised(_display, client);
                    Xlib.XSetInputFocus(_display, client, Xlib.RevertToParent, 0);
                    Xlib.XSync(_display, 0);
                    return WindowAttempt.Sent("raised and focused");
                case WindowRouteIds.EwmhClose when managed && Supports("_NET_CLOSE_WINDOW"):
                    Message(client, "_NET_CLOSE_WINDOW", 0, SourcePager);
                    return WindowAttempt.Sent("_NET_CLOSE_WINDOW");
                case WindowRouteIds.IcccmDelete:
                {
                    // Only a window that lists WM_DELETE_WINDOW can be asked; it is never killed instead (rules.never_destroy).
                    var delete = Atom("WM_DELETE_WINDOW");
                    if (!Atoms(client, Atom("WM_PROTOCOLS")).Contains(delete)) return WindowAttempt.Refuse(RefusalCode.CloseUnsupported, "the window does not list WM_DELETE_WINDOW");
                    Message(client, "WM_PROTOCOLS", (long)delete, 0, target: client, mask: 0);
                    return WindowAttempt.Sent("WM_DELETE_WINDOW");
                }
                case WindowRouteIds.IcccmIconify when managed:
                    Message(client, "WM_CHANGE_STATE", IconicState);
                    return WindowAttempt.Sent("WM_CHANGE_STATE IconicState");
                case WindowRouteIds.EwmhMaximize when managed && Supports("_NET_WM_STATE_MAXIMIZED_VERT"):
                    Message(client, "_NET_WM_STATE", StateAdd, (long)Atom("_NET_WM_STATE_MAXIMIZED_VERT"), (long)Atom("_NET_WM_STATE_MAXIMIZED_HORZ"), SourcePager);
                    return WindowAttempt.Sent("_NET_WM_STATE add maximized");
                case WindowRouteIds.EwmhRestore when managed:
                {
                    // Un-maximize, and bring an iconified window back by activating it (EWMH: a pager maps it).
                    Message(client, "_NET_WM_STATE", StateRemove, (long)Atom("_NET_WM_STATE_MAXIMIZED_VERT"), (long)Atom("_NET_WM_STATE_MAXIMIZED_HORZ"), SourcePager);
                    if (Iconic(client) is true) Message(client, "_NET_ACTIVE_WINDOW", SourcePager, 0, 0);
                    return WindowAttempt.Sent("_NET_WM_STATE remove maximized");
                }
                case WindowRouteIds.EwmhMoveresize when managed && Supports("_NET_MOVERESIZE_WINDOW") && request.Placement is { } frame:
                {
                    // The request places the frame's top-left (NorthWest gravity) and sizes the client: take the
                    // decorations (_NET_FRAME_EXTENTS) off the requested frame.
                    (long l, long r, long t, long b) ext = Cardinals(client, Atom("_NET_FRAME_EXTENTS"), 4) is [var el, var er, var et, var eb] ? (el, er, et, eb) : (0, 0, 0, 0);
                    const long northWest = 1, xywh = 0xF << 8;
                    Message(client, "_NET_MOVERESIZE_WINDOW", northWest | xywh | (SourcePager << 12),
                        (long)Math.Round(frame.X), (long)Math.Round(frame.Y),
                        Math.Max(1, (long)Math.Round(frame.Width) - ext.l - ext.r), Math.Max(1, (long)Math.Round(frame.Height) - ext.t - ext.b));
                    return WindowAttempt.Sent("_NET_MOVERESIZE_WINDOW");
                }
                case WindowRouteIds.X11Configure when !managed && request.Placement is { } p:
                    Xlib.XMoveResizeWindow(_display, client, (int)Math.Round(p.X), (int)Math.Round(p.Y), (uint)Math.Max(1, Math.Round(p.Width)), (uint)Math.Max(1, Math.Round(p.Height)));
                    Xlib.XSync(_display, 0);
                    return WindowAttempt.Sent("ConfigureWindow");
                default:
                    return WindowAttempt.NotApplicable();
            }
        }
    }

    // ---------------------------------------------------------------- clipboard

    public async ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.X11SelectionRead || _clipboard is null) return ClipboardRead.Not(WindowAttempt.NotApplicable());
        var budget = TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) < deadline.Remaining ? TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) : deadline.Remaining;
        var text = await _clipboard.ReadAsync(budget, cancellationToken).ConfigureAwait(false);
        return new ClipboardRead(WindowAttempt.Sent("ConvertSelection CLIPBOARD UTF8_STRING"), text, Evidence<long>.Absent("X11 keeps no change counter"));
    }

    public async ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.X11SelectionOwn || _clipboard is null) return WindowAttempt.NotApplicable();
        return await _clipboard.WriteAsync(text, cancellationToken).ConfigureAwait(false)
            ? WindowAttempt.Sent("SetSelectionOwner CLIPBOARD")
            : WindowAttempt.Refuse(RefusalCode.ClipboardBusy, "The X server did not make the helper the clipboard's owner.");
    }

    // ---------------------------------------------------------------- read-back

    public async ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        var title = await TitleAsync(window, deadline, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var client = Client(window, title);
            if (client == 0) return WindowState.Gone("no X window for it");
            var managed = Requirements.Contains(WindowRequirements.EwmhWindowManager);
            var noWm = Evidence<bool>.Absent("no window manager: windows have no such state");
            var states = managed ? Atoms(client, Atom("_NET_WM_STATE")) : [];
            var minimized = managed
                ? Evidence<bool>.Known(Iconic(client) is true || states.Contains(Atom("_NET_WM_STATE_HIDDEN")))
                : noWm;
            var maximized = managed
                ? Evidence<bool>.Known(states.Contains(Atom("_NET_WM_STATE_MAXIMIZED_VERT")) && states.Contains(Atom("_NET_WM_STATE_MAXIMIZED_HORZ")))
                : noWm;
            var frame = X11Windows.TryBounds(_display, X11Windows.Frame(_display, client), out var r) ? Evidence<Rect>.Known(r) : Evidence<Rect>.Unknown("the frame is unreadable");
            return new WindowState(Evidence.True, minimized, maximized, frame, Evidence<bool>.Known(Active() is { } a && (a == client || X11Windows.Frame(_display, a) == X11Windows.Frame(_display, client))));
        }
    }

    /// <summary>The active window: _NET_ACTIVE_WINDOW with a window manager, the input focus otherwise.</summary>
    private unsafe nuint? Active()
    {
        if (Requirements.Contains(WindowRequirements.EwmhWindowManager))
            return Atoms(_root, Atom("_NET_ACTIVE_WINDOW")) is [var a and not 0, ..] ? a : null;
        nuint focus;
        int revert;
        Xlib.XGetInputFocus(_display, &focus, &revert);
        return focus is 0 or Xlib.PointerRoot ? null : focus;
    }

    private bool? Iconic(nuint client) =>
        Cardinals(client, Atom("WM_STATE"), 1, Atom("WM_STATE")) is [var state] ? state == IconicState : null;

    // ---------------------------------------------------------------- the window of an AT-SPI id

    /// <summary>The accessible window's name, to tell a process's windows apart.</summary>
    private async ValueTask<string?> TitleAsync(WindowId window, Deadline deadline, CancellationToken ct)
    {
        if (_a11y is null) return null;
        var inv = await _a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
        return inv.Windows.FirstOrDefault(w => w.Id == window)?.Title.ValueOr(null);
    }

    /// <summary>
    /// The client window of the id's process: managed (WM_STATE) or viewable, so an iconified window is found too. With
    /// several, the one titled as the accessible window; none when that does not single one out.
    /// </summary>
    private unsafe nuint Client(WindowId window, string? title)
    {
        if (!X11Windows.TryPid(window, out var pid)) return 0;
        var pidAtom = Atom("_NET_WM_PID");
        var wmState = Atom("WM_STATE");
        var attrs = stackalloc byte[Xlib.AttributesSize];
        var candidates = new List<nuint>();
        foreach (var top in X11Windows.Children(_display, _root))
            foreach (var w in X11Windows.Children(_display, top).Prepend(top))
            {
                if (Cardinals(w, pidAtom, 1) is not [var p] || p != pid) continue;
                var viewable = Xlib.XGetWindowAttributes(_display, w, attrs) != 0 && *(int*)(attrs + Xlib.MapStateOffset) == Xlib.IsViewable;
                if (viewable || Cardinals(w, wmState, 1, wmState) is [_]) candidates.Add(w);
            }
        candidates = candidates.Distinct().ToList();
        if (candidates.Count <= 1) return candidates.FirstOrDefault();
        var titled = title is null ? [] : candidates.Where(w => Title(w) == title).ToList();
        return titled.Count == 1 ? titled[0] : 0;
    }

    private string? Title(nuint w) =>
        Text(w, Atom("_NET_WM_NAME"), Atom("UTF8_STRING")) ?? Text(w, Atom("WM_NAME"), Xlib.AnyPropertyType);

    // ---------------------------------------------------------------- X helpers (callers hold _gate)

    private nuint Atom(string name)
    {
        if (!_atoms.TryGetValue(name, out var a)) _atoms[name] = a = Xlib.XInternAtom(_display, name, 0);
        return a;
    }

    private bool Supports(string atom) => _supported.Contains(Atom(atom));

    /// <summary>An EWMH window manager runs: _NET_SUPPORTING_WM_CHECK names a window that names itself.</summary>
    private bool WindowManagerRuns()
    {
        var check = Atom("_NET_SUPPORTING_WM_CHECK");
        return Atoms(_root, check) is [var w] && Atoms(w, check) is [var self] && self == w;
    }

    private unsafe void Message(nuint window, string type, long l0 = 0, long l1 = 0, long l2 = 0, long l3 = 0, long l4 = 0, nuint target = 0, nint mask = SubstructureRedirectMask | SubstructureNotifyMask)
    {
        var ev = stackalloc byte[Xlib.EventSize];
        new Span<byte>(ev, Xlib.EventSize).Clear();
        *(int*)ev = ClientMessage;
        *(int*)(ev + 16) = 1;
        *(nint*)(ev + 24) = _display;
        *(nuint*)(ev + 32) = window;
        *(nuint*)(ev + 40) = Atom(type);
        *(int*)(ev + 48) = 32;
        var data = (long*)(ev + 56);
        data[0] = l0; data[1] = l1; data[2] = l2; data[3] = l3; data[4] = l4;
        Xlib.XSendEvent(_display, target == 0 ? _root : target, 0, mask, ev);
        Xlib.XSync(_display, 0);
    }

    /// <summary>A format-32 property as C longs: atoms, windows or cardinals.</summary>
    private unsafe List<nuint> Atoms(nuint w, nuint property)
    {
        var list = new List<nuint>();
        nuint type, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, w, property, 0, 1024, 0, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) != 0 || prop == null) return list;
        try
        {
            if (format == 32) for (nuint i = 0; i < items; i++) list.Add(((nuint*)prop)[i]);
        }
        finally { Xlib.XFree(prop); }
        return list;
    }

    private unsafe long[] Cardinals(nuint w, nuint property, int count, nuint type = 0)
    {
        nuint actual, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, w, property, 0, count, 0, type == 0 ? Xlib.AnyPropertyType : type, &actual, &format, &items, &after, &prop) != 0 || prop == null) return [];
        try
        {
            if (format != 32) return [];
            var values = new long[(int)items];
            for (var i = 0; i < values.Length; i++) values[i] = ((nint*)prop)[i];
            return values;
        }
        finally { Xlib.XFree(prop); }
    }

    private unsafe string? Text(nuint w, nuint property, nuint type)
    {
        nuint actual, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, w, property, 0, 4096, 0, type, &actual, &format, &items, &after, &prop) != 0 || prop == null) return null;
        try { return format == 8 && items > 0 ? Encoding.UTF8.GetString(prop, (int)items) : null; }
        finally { Xlib.XFree(prop); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _clipboard?.Dispose(); Xlib.XCloseDisplay(_display); _disposed = true; }
        }
        return ValueTask.CompletedTask;
    }
}
