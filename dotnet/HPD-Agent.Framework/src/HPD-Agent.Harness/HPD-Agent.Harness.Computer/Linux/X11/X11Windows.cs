using System.Globalization;
using System.Text;

namespace HPD.Agent.ToolHarness.Computer.Linux.X11;

/// <summary>The X windows an AT-SPI window id can be (by _NET_WM_PID; <see cref="WindowMatch"/> picks the one), shared by the X11 backends. Callers hold their display's lock.</summary>
internal static class X11Windows
{
    /// <summary>The windows of the id's process: viewable, or managed (WM_STATE) so a minimized one is known too.</summary>
    public static unsafe IReadOnlyList<WindowCandidate<nuint>> Candidates(nint display, WindowId window)
    {
        if (!TryPid(window, out var pid)) return [];
        var pidAtom = Xlib.XInternAtom(display, "_NET_WM_PID", 0);
        var state = Xlib.XInternAtom(display, "WM_STATE", 0);
        var attrs = stackalloc byte[Xlib.AttributesSize];
        nuint focus;
        int revert;
        Xlib.XGetInputFocus(display, &focus, &revert);
        var focused = Ancestry(display, focus);
        var found = new List<WindowCandidate<nuint>>();
        foreach (var w in TopLevels(display).Distinct())
        {
            if (WindowPid(display, w, pidAtom) != pid || Xlib.XGetWindowAttributes(display, w, attrs) == 0) continue;
            var visible = *(int*)(attrs + Xlib.MapStateOffset) == Xlib.IsViewable;
            var popup = *(int*)(attrs + Xlib.OverrideRedirectOffset) != 0;
            if (!visible && !HasProperty(display, w, state)) continue;
            var rects = new List<Rect>();
            if (TryBounds(display, Frame(display, w), out var frame)) rects.Add(frame);
            if (TryBounds(display, w, out var client)) rects.Add(client);
            found.Add(new(w, Title(display, w), rects, focused.Contains(w), visible, popup));
        }
        return found;
    }

    /// <summary>
    /// Every application window: one a window manager manages (WM_STATE), or, where none runs, a viewable window that is not
    /// override-redirect. Only windows whose process is known.
    /// </summary>
    public static unsafe IReadOnlyList<DisplayWindow> Managed(nint display)
    {
        var pidAtom = Xlib.XInternAtom(display, "_NET_WM_PID", 0);
        var state = Xlib.XInternAtom(display, "WM_STATE", 0);
        var attrs = stackalloc byte[Xlib.AttributesSize];
        nuint focus;
        int revert;
        Xlib.XGetInputFocus(display, &focus, &revert);
        var focused = Ancestry(display, focus);
        var found = new List<(DisplayWindow Window, bool Managed)>();
        foreach (var w in TopLevels(display).Distinct())
        {
            if (WindowPid(display, w, pidAtom) is not (> 0 and <= int.MaxValue and var pid) || Xlib.XGetWindowAttributes(display, w, attrs) == 0) continue;
            var visible = *(int*)(attrs + Xlib.MapStateOffset) == Xlib.IsViewable;
            var popup = *(int*)(attrs + Xlib.OverrideRedirectOffset) != 0;
            var managed = HasProperty(display, w, state);
            if (popup || !(visible || managed) || !TryBounds(display, Frame(display, w), out var frame)) continue;
            found.Add((new DisplayWindow("0x" + ((ulong)w).ToString("x", CultureInfo.InvariantCulture), (int)pid, Title(display, w), frame, focused.Contains(w)), managed));
        }
        var any = found.Any(f => f.Managed);
        return [.. found.Where(f => f.Managed || !any).Select(f => f.Window)];
    }

    /// <summary>A window and its ancestors below the root (the focus is often a child of the client window).</summary>
    private static unsafe HashSet<nuint> Ancestry(nint display, nuint window)
    {
        var chain = new HashSet<nuint>();
        var rootWindow = Xlib.XDefaultRootWindow(display);
        for (var w = window; chain.Count < 16 && w > Xlib.PointerRoot && w != rootWindow;)
        {
            chain.Add(w);
            nuint root, parent;
            nuint* kids;
            uint n;
            if (Xlib.XQueryTree(display, w, &root, &parent, &kids, &n) == 0) break;
            if (kids != null) Xlib.XFree(kids);
            w = parent;
        }
        return chain;
    }

    private static string? Title(nint display, nuint w) =>
        Text(display, w, Xlib.XInternAtom(display, "_NET_WM_NAME", 0), Xlib.XInternAtom(display, "UTF8_STRING", 0))
        ?? Text(display, w, Xlib.XInternAtom(display, "WM_NAME", 0), Xlib.AnyPropertyType);

    private static unsafe string? Text(nint display, nuint w, nuint property, nuint type)
    {
        nuint actual, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(display, w, property, 0, 4096, 0, type, &actual, &format, &items, &after, &prop) != 0 || prop == null) return null;
        try { return format == 8 && items > 0 ? Encoding.UTF8.GetString(prop, (int)items) : null; }
        finally { Xlib.XFree(prop); }
    }

    private static unsafe bool HasProperty(nint display, nuint w, nuint property)
    {
        nuint actual, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(display, w, property, 0, 1, 0, Xlib.AnyPropertyType, &actual, &format, &items, &after, &prop) != 0) return false;
        if (prop != null) Xlib.XFree(prop);
        return format != 0;
    }

    /// <summary>Every viewable top-level client window of the process <paramref name="pid"/>.</summary>
    public static unsafe List<nuint> FindAll(nint _display, int pid)
    {
        var found = new List<nuint>();
        var atom = Xlib.XInternAtom(_display, "_NET_WM_PID", 0);
        var attrs = stackalloc byte[Xlib.AttributesSize];
        foreach (var w in TopLevels(_display))
        {
            if (WindowPid(_display, w, atom) != pid) continue;
            if (Xlib.XGetWindowAttributes(_display, w, attrs) == 0) continue;
            if (*(int*)(attrs + Xlib.MapStateOffset) != Xlib.IsViewable) continue;
            found.Add(w);
        }
        return found;
    }

    /// <summary>
    /// Where the process's managed windows begin, inside the shadow an app draws itself (_GTK_FRAME_EXTENTS: left, right, top,
    /// bottom). Its menus and tooltips, windows of their own, are none of them.
    /// </summary>
    public static unsafe IReadOnlyList<WindowOrigin> Origins(nint display, int pid)
    {
        var origins = new List<WindowOrigin>();
        var attrs = stackalloc byte[Xlib.AttributesSize];
        var extents = Xlib.XInternAtom(display, "_GTK_FRAME_EXTENTS", 1);
        foreach (var w in FindAll(display, pid))
        {
            if (Xlib.XGetWindowAttributes(display, w, attrs) == 0 || *(int*)(attrs + Xlib.OverrideRedirectOffset) != 0 || !TryBounds(display, w, out var at)) continue;
            double left = 0, top = 0;
            nuint type, items, after;
            int format;
            byte* prop;
            if (extents != 0 && Xlib.XGetWindowProperty(display, w, extents, 0, 4, 0, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) == 0 && prop != null)
            {
                if (format == 32 && items == 4) (left, top) = (((nint*)prop)[0], ((nint*)prop)[2]); // 32-bit items come as longs
                Xlib.XFree(prop);
            }
            origins.Add(new WindowOrigin(Title(display, w), at.X + left, at.Y + top));
        }
        return origins;
    }

    /// <summary>
    /// The window manager's frame around <paramref name="client"/>: its ancestor that is a child of the root. Without
    /// a reparenting window manager that is the client itself.
    /// </summary>
    public static unsafe nuint Frame(nint display, nuint client)
    {
        var rootWindow = Xlib.XDefaultRootWindow(display);
        var w = client;
        for (var depth = 0; depth < 16; depth++)
        {
            nuint root, parent;
            nuint* kids;
            uint n;
            if (Xlib.XQueryTree(display, w, &root, &parent, &kids, &n) == 0) return client;
            if (kids != null) Xlib.XFree(kids);
            if (parent == rootWindow || parent == 0) return w;
            w = parent;
        }
        return client;
    }

    /// <summary>
    /// What takes the pointer at a root point instead of <paramref name="client"/>: the topmost window whose input region holds
    /// it. Null for the client's own frame, for a popup of its application (a capture of the window shows it), and where no
    /// window is.
    /// </summary>
    public static unsafe string? Cover(nint display, nuint client, int pid, (double X, double Y) at)
    {
        var root = Xlib.XDefaultRootWindow(display);
        int x, y;
        nuint top;
        if (Xlib.XTranslateCoordinates(display, root, root, (int)Math.Round(at.X), (int)Math.Round(at.Y), &x, &y, &top) == 0 || top == 0 || top == Frame(display, client)) return null;
        var attrs = stackalloc byte[Xlib.AttributesSize];
        if (Xlib.XGetWindowAttributes(display, top, attrs) == 0) return null;
        var pidAtom = Xlib.XInternAtom(display, "_NET_WM_PID", 1);
        // A popup may not name its process; ids of one X client differ only in their low bits.
        if (*(int*)(attrs + Xlib.OverrideRedirectOffset) != 0 && ((top ^ client) >> 21 == 0 || (pidAtom != 0 && WindowPid(display, top, pidAtom) == pid))) return null;
        var title = Title(display, top) ?? Children(display, top).Select(c => Title(display, c)).FirstOrDefault(t => t is not null);
        return title is null ? "another window" : $"the window \"{title}\"";
    }

    /// <summary>The decoration around <paramref name="client"/>: its frame's rectangle minus its own.</summary>
    public static bool TryInsets(nint display, nuint client, out Rect frame, out FrameInsets insets)
    {
        insets = FrameInsets.None;
        frame = default;
        if (!TryBounds(display, client, out var inner) || !TryBounds(display, Frame(display, client), out frame)) return false;
        if (FrameInsets.Between(frame, inner) is not { } found) return false; // not a frame around it
        insets = found;
        return true;
    }

    /// <summary>The root's children and their children (a reparenting window manager puts the client one level down).</summary>
    private static unsafe List<nuint> TopLevels(nint _display)
    {
        var list = new List<nuint>();
        foreach (var w in Children(_display, Xlib.XDefaultRootWindow(_display)))
        {
            list.Add(w);
            list.AddRange(Children(_display, w));
        }
        return list;
    }

    public static unsafe List<nuint> Children(nint _display, nuint w)
    {
        nuint root, parent;
        nuint* kids;
        uint n;
        var list = new List<nuint>();
        if (Xlib.XQueryTree(_display, w, &root, &parent, &kids, &n) == 0) return list;
        for (var i = 0; i < n; i++) list.Add(kids[i]);
        if (kids != null) Xlib.XFree(kids);
        return list;
    }

    private static unsafe long WindowPid(nint _display, nuint w, nuint atom)
    {
        nuint type, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, w, atom, 0, 1, 0, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) != 0 || prop == null) return OwnerPid(_display, w);
        try { return items == 1 && format == 32 ? (long)*(nuint*)prop : OwnerPid(_display, w); } // format 32 data is an array of C long
        finally { Xlib.XFree(prop); }
    }

    /// <summary>
    /// The process whose connection made an application's window that does not name one, asked of the X server (X-Resource);
    /// -1 when it does not say. Only windows with a WM_CLASS, which an application sets: a frame is the window manager's.
    /// </summary>
    private static unsafe long OwnerPid(nint display, nuint w)
    {
        if (!HasProperty(display, w, Xlib.XInternAtom(display, "WM_CLASS", 0))) return -1;
        var spec = new Xlib.ClientIdSpec { Client = w, Mask = Xlib.LocalClientPid };
        nint count;
        Xlib.ClientIdValue* ids = null;
        try { if (Xlib.XResQueryClientIds(display, 1, &spec, &count, &ids) != 0 || ids == null) return -1; }
        catch (DllNotFoundException) { return -1; }
        try
        {
            for (nint i = 0; i < count; i++)
                if (Xlib.XResGetClientPid(ids + i) is > 0 and var pid) return pid;
            return -1;
        }
        finally { Xlib.XResClientIdsDestroy(count, ids); }
    }

    public static bool TryPid(WindowId id, out int pid)
    {
        pid = 0;
        var p = id.Value.Split('|');
        return p.Length == 5 && p[0] == "atspi" && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
    }


    /// <summary>A window's rectangle in root coordinates; false when it is gone.</summary>
    public static unsafe bool TryBounds(nint display, nuint window, out Rect bounds)
    {
        bounds = default;
        var attrs = stackalloc byte[Xlib.AttributesSize];
        if (Xlib.XGetWindowAttributes(display, window, attrs) == 0) return false;
        int x, y;
        nuint child;
        if (Xlib.XTranslateCoordinates(display, window, Xlib.XDefaultRootWindow(display), 0, 0, &x, &y, &child) == 0) return false;
        bounds = new Rect(x, y, *(int*)(attrs + Xlib.WidthOffset), *(int*)(attrs + Xlib.HeightOffset));
        return true;
    }
}
