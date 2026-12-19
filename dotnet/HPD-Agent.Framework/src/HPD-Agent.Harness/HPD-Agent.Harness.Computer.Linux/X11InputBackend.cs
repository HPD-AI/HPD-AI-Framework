using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Physical keyboard and text input on X11 through XTest (spec routes <c>x11_xtest</c>, <c>x11_xtest_keymap</c>).
/// The route comes from the generated ladder via <see cref="InputPlanner"/>; both routes need the target window
/// to hold the X input focus (it is given focus only when the policy allows <see cref="Effect.FocusSteal"/>).
/// A character the keymap lacks borrows a spare keycode, which is restored afterwards (spec keys.linux_rules).
/// Pointer input waits for capture (a coordinate names the capture it was planned on).
/// </summary>
public sealed class X11InputBackend : IInputBackend
{
    private const string Platform = "linux_x11";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { "x11_xtest", "x11_xtest_keymap" };
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(10); // spec timing.key_gap_ms, CUA_x11

    private readonly object _gate = new();
    private readonly nint _display;
    private bool _disposed;

    static X11InputBackend() => Xlib.XInitThreads();

    private X11InputBackend(nint display, IReadOnlyList<InputRoute> routes)
    {
        _display = display;
        AvailableRoutes = routes;
    }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; }

    /// <summary>Opens the X display (DISPLAY); null when there is none or XTest is missing.</summary>
    public static unsafe X11InputBackend? TryOpen()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        if (d == 0) return null;
        int eb, erb, maj, min;
        bool xtest;
        try { xtest = Xlib.XTestQueryExtension(d, &eb, &erb, &maj, &min) != 0; }
        catch (DllNotFoundException) { xtest = false; }
        if (!xtest) { Xlib.XCloseDisplay(d); return null; }
        var routes = InputRouteCatalog.All.Where(r => Implemented.Contains(r.Id)).ToList();
        return new X11InputBackend(d, routes);
    }

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var kind = InputPlanner.KindOf(request);
        var plan = InputPlanner.Choose(Platform, kind, allowed, AvailableRoutes);
        if (!plan.Chosen) return Outcome.Refused(plan.Refusal!.Value, $"{Platform}.{kind.ToString().ToLowerInvariant()}", plan.Detail);
        var route = plan.Route!.Id;
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("linux", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, route);
        if (request is not (KeyChordInput or TextInput)) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "pointer input needs a capture (not built yet)");
        if (target is null) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "a global route needs the target window");
        if (!TryPid(target.Value, out var pid)) return Outcome.Refused(RefusalCode.StaleElement, route, "not an AT-SPI window id");
        return await Task.Run(() => Send(request, pid, route, allowed, deadline), cancellationToken).WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
    }

    private Outcome Send(InputRequest request, int pid, string route, Effect allowed, Deadline deadline)
    {
        lock (_gate)
        {
            var window = FindWindow(pid);
            if (window == 0) return Outcome.Refused(RefusalCode.StaleElement, route, $"no viewable X window for pid {pid}");
            if (!HasFocus(window))
            {
                if ((allowed & Effect.FocusSteal) == 0) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the target window does not have the input focus; focus_steal is not allowed");
                Xlib.XRaiseWindow(_display, window);
                Xlib.XSetInputFocus(_display, window, Xlib.RevertToParent, 0);
                Xlib.XSync(_display, 0);
                var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(750); // spec timing.foreground_activation_ms total
                while (!HasFocus(window) && DateTime.UtcNow < until) Thread.Sleep(25);
                if (!HasFocus(window)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the window did not take the input focus");
            }
            switch (request)
            {
                case KeyChordInput chord:
                {
                    var mods = new List<byte>();
                    foreach (var m in chord.Modifiers)
                    {
                        if (NativeKeyCodes.X11Keysym(m) is not { } ms || Xlib.XKeysymToKeycode(_display, ms) is var mc && mc == 0)
                            return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no keycode for {m}");
                        mods.Add(mc);
                    }
                    if (NativeKeyCodes.X11Keysym(chord.Key) is not { } sym) return Outcome.Refused(RefusalCode.UnsupportedKey, route);
                    var (code, shift, borrowed) = Keycode(sym);
                    if (code == 0) return Outcome.Refused(RefusalCode.UnsupportedKey, route, "no keycode emits this key");
                    try
                    {
                        foreach (var mc in mods) Key(mc, true);
                        Tap(code, shift && mods.Count == 0);
                        for (var i = mods.Count - 1; i >= 0; i--) Key(mods[i], false);
                    }
                    finally { Restore(borrowed); }
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target");
                }
                case TextInput text:
                {
                    var sent = 0;
                    foreach (var rune in text.Text.EnumerateRunes())
                    {
                        if (deadline.Expired) break;
                        var sym = Keysym(rune);
                        var (code, shift, borrowed) = Keycode(sym);
                        if (code == 0) return Partial(route, sent, text.Text, $"no keycode for U+{rune.Value:X4}");
                        try { Tap(code, shift); }
                        finally { Restore(borrowed); }
                        sent++;
                    }
                    return sent == TextUnits.CodePoints(text.Text)
                        ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)")
                        : Partial(route, sent, text.Text, "deadline");
                }
                default:
                    return Outcome.Refused(RefusalCode.ActionUnsupported, route);
            }
        }
    }

    private static Outcome Partial(string route, int sent, string text, string why) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"{sent} of {TextUnits.CodePoints(text)} code points sent ({why})");

    /// <summary>The X keysym of a character: Latin-1 directly, controls by name, the rest as 0x01000000 + code point.</summary>
    private static nuint Keysym(System.Text.Rune r) => r.Value switch
    {
        '\n' or '\r' => 0xff0d, // XK_Return
        '\t' => 0xff09,         // XK_Tab
        '\b' => 0xff08,         // XK_BackSpace
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => (nuint)r.Value,
        _ => (nuint)(0x01000000 | r.Value),
    };

    /// <summary>The keycode that emits a keysym and whether it needs Shift; borrows a spare keycode when none does.</summary>
    private unsafe (byte Code, bool Shift, byte Borrowed) Keycode(nuint sym)
    {
        var code = Xlib.XKeysymToKeycode(_display, sym);
        if (code != 0)
        {
            int per;
            var map = Xlib.XGetKeyboardMapping(_display, code, 1, &per);
            var shift = map != null && per > 1 && map[0] != sym && map[1] == sym;
            if (map != null) Xlib.XFree(map);
            return (code, shift, 0);
        }
        int min, max;
        Xlib.XDisplayKeycodes(_display, &min, &max);
        for (var c = max; c >= min; c--)
        {
            int per;
            var map = Xlib.XGetKeyboardMapping(_display, (byte)c, 1, &per);
            var empty = true;
            for (var i = 0; map != null && i < per; i++) if (map[i] != 0) empty = false;
            if (map != null) Xlib.XFree(map);
            if (!empty) continue;
            var syms = stackalloc nuint[2] { sym, sym };
            Xlib.XChangeKeyboardMapping(_display, c, 2, syms, 1);
            Xlib.XSync(_display, 0);
            Thread.Sleep(20); // let clients see the MappingNotify before the key (spec: remap, settle, restore)
            return ((byte)c, false, (byte)c);
        }
        return (0, false, 0);
    }

    private unsafe void Restore(byte borrowed)
    {
        if (borrowed == 0) return;
        Thread.Sleep(20);
        var none = stackalloc nuint[2] { 0, 0 };
        Xlib.XChangeKeyboardMapping(_display, borrowed, 2, none, 1);
        Xlib.XSync(_display, 0);
    }

    private void Tap(byte code, bool shift)
    {
        byte shiftCode = 0;
        if (shift) { shiftCode = Xlib.XKeysymToKeycode(_display, 0xffe1); Key(shiftCode, true); } // XK_Shift_L
        Key(code, true);
        Key(code, false);
        if (shift) Key(shiftCode, false);
    }

    private void Key(byte code, bool down)
    {
        Xlib.XTestFakeKeyEvent(_display, code, down ? 1 : 0, 0);
        Xlib.XSync(_display, 0);
        Thread.Sleep(KeyGap);
    }

    /// <summary>The largest viewable top-level window whose _NET_WM_PID is <paramref name="pid"/>.</summary>
    private unsafe nuint FindWindow(int pid)
    {
        var atom = Xlib.XInternAtom(_display, "_NET_WM_PID", 1);
        if (atom == 0) return 0;
        nuint best = 0;
        long bestArea = -1;
        var attrs = stackalloc byte[Xlib.AttributesSize];
        foreach (var w in TopLevels())
        {
            if (WindowPid(w, atom) != pid) continue;
            if (Xlib.XGetWindowAttributes(_display, w, attrs) == 0) continue;
            if (*(int*)(attrs + Xlib.MapStateOffset) != Xlib.IsViewable) continue;
            var area = (long)*(int*)(attrs + Xlib.WidthOffset) * *(int*)(attrs + Xlib.HeightOffset);
            if (area > bestArea) { best = w; bestArea = area; }
        }
        return best;
    }

    /// <summary>The root's children and their children (a reparenting window manager puts the client one level down).</summary>
    private unsafe List<nuint> TopLevels()
    {
        var list = new List<nuint>();
        foreach (var w in Children(Xlib.XDefaultRootWindow(_display)))
        {
            list.Add(w);
            list.AddRange(Children(w));
        }
        return list;
    }

    private unsafe List<nuint> Children(nuint w)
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

    private unsafe long WindowPid(nuint w, nuint atom)
    {
        nuint type, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, w, atom, 0, 1, 0, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) != 0 || prop == null) return -1;
        try { return items == 1 && format == 32 ? (long)*(nuint*)prop : -1; } // format 32 data is an array of C long
        finally { Xlib.XFree(prop); }
    }

    /// <summary>Whether the X input focus is the window or inside it.</summary>
    private unsafe bool HasFocus(nuint window)
    {
        nuint focus;
        int revert;
        Xlib.XGetInputFocus(_display, &focus, &revert);
        var rootWindow = Xlib.XDefaultRootWindow(_display);
        for (var i = 0; i < 16 && focus > Xlib.PointerRoot && focus != rootWindow; i++)
        {
            if (focus == window) return true;
            nuint root, parent;
            nuint* kids;
            uint n;
            if (Xlib.XQueryTree(_display, focus, &root, &parent, &kids, &n) == 0) return false;
            if (kids != null) Xlib.XFree(kids);
            focus = parent;
        }
        return false;
    }

    private static bool TryPid(WindowId id, out int pid)
    {
        pid = 0;
        var p = id.Value.Split('|');
        return p.Length == 5 && p[0] == "atspi" && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _disposed = true; Xlib.XCloseDisplay(_display); }
        }
        return ValueTask.CompletedTask;
    }
}
