using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Linux.X11;

/// <summary>Finding the X window of an AT-SPI window id (by _NET_WM_PID), shared by the X11 input and capture backends. Callers hold their display's lock.</summary>
internal static class X11Windows
{
    /// <summary>The largest viewable top-level window whose _NET_WM_PID is <paramref name="pid"/>.</summary>
    public static unsafe nuint Find(nint _display, int pid)
    {
        var atom = Xlib.XInternAtom(_display, "_NET_WM_PID", 1);
        if (atom == 0) return 0;
        nuint best = 0;
        long bestArea = -1;
        var attrs = stackalloc byte[Xlib.AttributesSize];
        foreach (var w in TopLevels(_display))
        {
            if (WindowPid(_display, w, atom) != pid) continue;
            if (Xlib.XGetWindowAttributes(_display, w, attrs) == 0) continue;
            if (*(int*)(attrs + Xlib.MapStateOffset) != Xlib.IsViewable) continue;
            var area = (long)*(int*)(attrs + Xlib.WidthOffset) * *(int*)(attrs + Xlib.HeightOffset);
            if (area > bestArea) { best = w; bestArea = area; }
        }
        return best;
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
        if (Xlib.XGetWindowProperty(_display, w, atom, 0, 1, 0, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) != 0 || prop == null) return -1;
        try { return items == 1 && format == 32 ? (long)*(nuint*)prop : -1; } // format 32 data is an array of C long
        finally { Xlib.XFree(prop); }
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
