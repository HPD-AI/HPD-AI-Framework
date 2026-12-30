using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// Physical keyboard and text input on Windows through SendInput (spec routes <c>win_sendinput</c>,
/// <c>win_sendinput_unicode</c>), chosen from the generated ladders by <see cref="InputPlanner"/>. Before
/// anything is sent: the target's token integrity must not be higher than ours (UIPI drops such input
/// silently), and the target window must be foreground (made so only when focus_steal is allowed).
/// Pointer points are mapped through the <see cref="CaptureLedger"/> of the capture they name, as absolute
/// virtual-desktop coordinates (MOUSEEVENTF_VIRTUALDESK, spec coordinates.rules).
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal sealed class Win32InputBackend : IInputBackend
{
    private const string Platform = "windows";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { InputRouteIds.WinSendinput, InputRouteIds.WinSendinputUnicode, InputRouteIds.WinWmCharEdit, InputRouteIds.WinPostmessage };
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(4); // spec timing.key_gap_ms, CUA_windows
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CaptureLedger? _ledger;

    /// <param name="ledger">The capture backend's ledger; without it pointer input is refused.</param>
    public Win32InputBackend(CaptureLedger? ledger = null) => _ledger = ledger;

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => Implemented.Contains(r.Id)).ToList();

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = InputPlanner.KindOf(request);
        var where = $"{Platform}.{kind.ToString().ToLowerInvariant()}";
        request = InputPlanner.Resolved("windows", request);
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("windows", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, where);
        if (target is null || !TryHwnd(target.Value, out var pid, out var hwnd)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, where, "input needs a UIA window id");
        // UIPI drops input and posted messages from a lower integrity level alike: check before any rung.
        if (Integrity(pid) is var theirs && theirs < 0) return Outcome.Refused(RefusalCode.UipiBlocked, where, "the target's integrity level cannot be read");
        if (theirs > Integrity(System.Environment.ProcessId)) return Outcome.Refused(RefusalCode.UipiBlocked, where);
        if (request is not (ScrollInput or HoverInput) && DialogOver(hwnd) is { } dialog) return Readback.DialogOpen(where, dialog);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await InputPlanner.RunAsync(Platform, kind, allowed, AvailableRoutes, async r => r.Id switch
            {
                InputRouteIds.WinWmCharEdit => request is TextInput t ? WmChar(hwnd, t.Text, t.Field, r.Id, deadline) : InputPlanner.Skip("text only"),
                InputRouteIds.WinPostmessage => await PostAsync(hwnd, request, r.Id, allowed, cancellationToken).ConfigureAwait(false),
                _ => await GlobalAsync(request, hwnd, r.Id, allowed, deadline, cancellationToken).ConfigureAwait(false),
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<Outcome> GlobalAsync(InputRequest request, nint hwnd, string route, Effect allowed, Deadline deadline, CancellationToken cancellationToken)
    {
        {
            // A window that cannot come to the foreground (focus-steal prevention, or a desktop that is never shown) is
            // a rung that does not apply: the ladder goes on to a background route the policy allows.
            if (!await ForegroundAsync(hwnd, allowed, deadline, cancellationToken).ConfigureAwait(false))
                return InputPlanner.Skip((allowed & Effect.FocusSteal) == 0 ? "the target is not foreground; focus_steal is not allowed" : "the window did not come to the foreground");
            return request switch
            {
                ClickInput or ScrollInput or DragInput or HoverInput => await PointerAsync(request, hwnd, route, cancellationToken).ConfigureAwait(false),
                KeyChordInput c => await ChordAsync(c, route, cancellationToken).ConfigureAwait(false),
                TextInput t => await TextAsync(t, hwnd, route, deadline, cancellationToken).ConfigureAwait(false),
                _ => Outcome.Refused(RefusalCode.ActionUnsupported, route),
            };
        }
    }

    // ---------------------------------------------------------------- background: window messages

    /// <summary>Window classes whose input does not come from posted messages (spec win_postmessage notes).</summary>
    private static readonly string[] MessageDeaf = ["Chrome_WidgetWin_", "CefBrowser", "HwndWrapper", "TkTopLevel", "TkChild", "gdkWindow", "TApplication", "TForm"];

    /// <summary>
    /// The title of the dialog a window waits for, "" when it cannot be told; null when the window takes input. The system
    /// keeps a person's input from a disabled window, but not a posted message, nor keys once a control in it is given focus.
    /// </summary>
    internal static unsafe string? DialogOver(nint hwnd)
    {
        var root = PInvoke.GetAncestor(new HWND(hwnd), GET_ANCESTOR_FLAGS.GA_ROOT);
        if (root.IsNull || PInvoke.IsWindowEnabled(root)) return null;
        var text = stackalloc char[256];
        var seen = 0;
        for (var w = PInvoke.GetTopWindow(default); !w.IsNull && seen < 5000; w = PInvoke.GetWindow(w, GET_WINDOW_CMD.GW_HWNDNEXT), seen++)
        {
            if (PInvoke.GetWindow(w, GET_WINDOW_CMD.GW_OWNER) != root || !PInvoke.IsWindowVisible(w) || !PInvoke.IsWindowEnabled(w)) continue;
            if (PInvoke.GetWindowText(w, text, 256) is > 0 and var n) return new string(text, 0, n);
        }
        return "";
    }

    internal static unsafe string ClassOf(HWND h)
    {
        var buf = stackalloc char[256];
        var n = PInvoke.GetClassName(h, buf, 256);
        return new string(buf, 0, Math.Max(0, n));
    }

    /// <summary>
    /// The control that takes the keys: the one holding keyboard focus in the target window's thread (even while the
    /// window is in the background), else the field the caller named, if it is a control of the same window. On a
    /// desktop that is never shown nothing holds focus, and focus cannot be set there, so the field is the only target.
    /// </summary>
    private static unsafe HWND FocusOf(nint hwnd, ElementIdentity? field)
    {
        var root = PInvoke.GetAncestor(new HWND(hwnd), GET_ANCESTOR_FLAGS.GA_ROOT);
        var thread = PInvoke.GetWindowThreadProcessId(new HWND(hwnd), null);
        var info = new GUITHREADINFO { cbSize = (uint)sizeof(GUITHREADINFO) };
        if (PInvoke.GetGUIThreadInfo(thread, ref info) && !info.hwndFocus.IsNull &&
            PInvoke.GetAncestor(info.hwndFocus, GET_ANCESTOR_FLAGS.GA_ROOT) == root)
            return info.hwndFocus;
        return OwnControl(hwnd, field);
    }

    /// <summary>
    /// The window's thread says which control has its keyboard, also behind other windows. Something drawn without a control
    /// of its own (a page, WPF) is not known to it. Where nothing has it, <see cref="FocusOf"/> posts to the field itself.
    /// </summary>
    public unsafe ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!TryHwnd(field.Window, out _, out var hwnd)) return new(Evidence<bool>.Unknown("not a UIA window id"));
        var own = OwnControl(hwnd, field);
        if (own.IsNull) return new(Evidence<bool>.Unknown("the element has no control of its own"));
        var focus = FocusOf(hwnd, field);
        return new(Evidence<bool>.Known(focus == own || PInvoke.IsChild(own, focus)));
    }

    /// <summary>The control a field is, in the given window; null for one drawn without its own.</summary>
    private static HWND OwnControl(nint hwnd, ElementIdentity? field) =>
        field?.Fields.TryGetValue("native_window", out var hex) == true &&
        long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value) &&
        new HWND((nint)value) is var control && PInvoke.IsWindow(control) &&
        PInvoke.GetAncestor(control, GET_ANCESTOR_FLAGS.GA_ROOT) == PInvoke.GetAncestor(new HWND(hwnd), GET_ANCESTOR_FLAGS.GA_ROOT) ? control : HWND.Null;

    /// <summary>Text into a native Edit/RichEdit control as WM_CHAR, one UTF-16 unit each (spec win_wm_char_edit).</summary>
    private static unsafe Outcome WmChar(nint hwnd, string text, ElementIdentity? field, string route, Deadline deadline)
    {
        var focus = FocusOf(hwnd, field);
        if (focus.IsNull) return InputPlanner.Skip("no focused control in the target window, and no field named");
        var cls = ClassOf(focus);
        if (!cls.Contains("EDIT", StringComparison.OrdinalIgnoreCase)) return InputPlanner.Skip($"the focused control ({cls}) is not a native edit control");
        var sent = 0;
        foreach (var unit in text.Replace('\n', '\r')) // Enter's character is a carriage return
        {
            if (deadline.Expired) break;
            nuint result;
            if (PInvoke.SendMessageTimeout(focus, PInvoke.WM_CHAR, unit, 1, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 1000, &result) == 0)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"the control stopped answering after {sent} UTF-16 units");
            sent++;
        }
        return sent == text.Length
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed as WM_CHAR; read the field back (route evidence field_readback)")
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, "deadline");
    }

    /// <summary>
    /// Keys and plain clicks as posted messages to a classic Win32 window (spec win_postmessage): no modifier state can be
    /// carried, and toolkits that read input elsewhere (Chromium, WPF, Tk, GTK) are skipped.
    /// </summary>
    private async Task<Outcome> PostAsync(nint hwnd, InputRequest request, string route, Effect allowed, CancellationToken ct)
    {
        var root = new HWND(hwnd);
        var rootClass = ClassOf(root);
        if (MessageDeaf.Any(p => rootClass.StartsWith(p, StringComparison.Ordinal))) return InputPlanner.Skip($"{rootClass} windows do not take input from posted messages");
        switch (request)
        {
            case KeyChordInput k:
            {
                // A posted key can be ignored without a sign. The window in front takes real ones, and nothing is disturbed by them.
                if ((allowed & Effect.FocusSteal) != 0 && PInvoke.GetForegroundWindow() == PInvoke.GetAncestor(root, GET_ANCESTOR_FLAGS.GA_ROOT)) return InputPlanner.Skip("the window is in front: it takes real keys");
                if (k.Modifiers.Count > 0 || k.Taps > 1) return InputPlanner.Skip("posted messages cannot carry modifier state");
                if (NativeKeyCodes.WindowsVirtualKey(k.Key) is not { } vk) return Outcome.Refused(RefusalCode.UnsupportedKey, route);
                var focus = FocusOf(hwnd, k.Field);
                if (focus.IsNull) return InputPlanner.Skip("no focused control in the target window, and no field named");
                var scan = PInvoke.MapVirtualKey(vk, MAP_VIRTUAL_KEY_TYPE.MAPVK_VK_TO_VSC);
                var ext = NativeKeyCodes.WindowsExtended(k.Key) ? 1u << 24 : 0;
                PInvoke.PostMessage(focus, PInvoke.WM_KEYDOWN, vk, (nint)(1 | (scan << 16) | ext));
                await Task.Delay(KeyGap, ct).ConfigureAwait(false);
                PInvoke.PostMessage(focus, PInvoke.WM_KEYUP, vk, (nint)(1 | (scan << 16) | ext | (1u << 30) | (1u << 31)));
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "posted WM_KEYDOWN/WM_KEYUP; read the target");
            }
            case ClickInput c:
            {
                if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
                if ((c.Modifiers ?? []).Count > 0) return InputPlanner.Skip("posted messages cannot carry modifier state");
                if (c.Button is PointerButton.Back or PointerButton.Forward) return InputPlanner.Skip("posted messages carry left, right and middle clicks");
                var (mapped, refusal) = PointerPlan.Map(_ledger, [c.Point], route, w => TryHwnd(w, out _, out var h) && PInvoke.GetWindowRect(new HWND(h), out var r) ? new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top) : null);
                if (refusal is not null) return refusal;
                var (child, cx, cy) = ChildAt(root, mapped![0]);
                var childClass = ClassOf(child);
                if (MessageDeaf.Any(p => childClass.StartsWith(p, StringComparison.Ordinal))) return InputPlanner.Skip($"{childClass} does not take input from posted messages");
                // A WinForms button asks which window is at the pointer's point when it is released, and drops the click where another is.
                var hidden = PInvoke.WindowFromPoint(new System.Drawing.Point((int)Math.Round(mapped[0].X), (int)Math.Round(mapped[0].Y))) != child;
                if (hidden && childClass.StartsWith("WindowsForms10.BUTTON", StringComparison.OrdinalIgnoreCase)) return InputPlanner.Skip($"{childClass} drops a posted click where another window covers it");
                var (down, up, mk) = c.Button switch
                {
                    // MK_RBUTTON 0x2, MK_MBUTTON 0x10, MK_LBUTTON 0x1 (WinUser.h)
                    PointerButton.Right => (PInvoke.WM_RBUTTONDOWN, PInvoke.WM_RBUTTONUP, 0x2u),
                    PointerButton.Middle => (PInvoke.WM_MBUTTONDOWN, PInvoke.WM_MBUTTONUP, 0x10u),
                    _ => (PInvoke.WM_LBUTTONDOWN, PInvoke.WM_LBUTTONUP, 0x1u),
                };
                var lp = (nint)((cy << 16) | (cx & 0xFFFF));
                for (var i = 0; i < c.Count; i++)
                {
                    PInvoke.PostMessage(child, PInvoke.WM_MOUSEMOVE, 0, lp);
                    PInvoke.PostMessage(child, down, (nuint)mk, lp);
                    await Task.Delay(10, ct).ConfigureAwait(false);
                    PInvoke.PostMessage(child, up, 0, lp);
                    if (i + 1 < c.Count) await Task.Delay(20, ct).ConfigureAwait(false);
                }
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"posted a click to {childClass} at {cx},{cy}{(hidden ? ", which another window covers: some apps drop such a click" : "")}; read the target");
            }
            default:
                return InputPlanner.Skip("posted messages carry keys and clicks, not scrolls or drags");
        }
    }

    /// <summary>The deepest child window at a screen point, and the point in its client coordinates.</summary>
    private static (HWND Window, int X, int Y) ChildAt(HWND root, (double X, double Y) screen)
    {
        var current = root;
        for (var depth = 0; depth < 32; depth++)
        {
            var p = new System.Drawing.Point((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
            PInvoke.ScreenToClient(current, ref p);
            var next = PInvoke.RealChildWindowFromPoint(current, p);
            if (next.IsNull || next == current) return (current, p.X, p.Y);
            current = next;
        }
        var q = new System.Drawing.Point((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        PInvoke.ScreenToClient(current, ref q);
        return (current, q.X, q.Y);
    }

    // ---------------------------------------------------------------- pointer

    /// <summary>What takes the pointer at a screen point instead of the window; null for the window itself, and for its popups when they count as it.</summary>
    private static unsafe string? Cover(nint hwnd, (double X, double Y) at, bool popups)
    {
        var target = PInvoke.GetAncestor(new HWND(hwnd), GET_ANCESTOR_FLAGS.GA_ROOT);
        // The system passes a disabled window over when it looks for the one at a point.
        if (!PInvoke.IsWindowEnabled(target)) return "a dialog of the app that must be answered first";
        var top = PInvoke.GetAncestor(PInvoke.WindowFromPoint(new System.Drawing.Point((int)Math.Round(at.X), (int)Math.Round(at.Y))), GET_ANCESTOR_FLAGS.GA_ROOT);
        if (top.IsNull || top == target) return null;
        if (popups)
            for (var owner = PInvoke.GetWindow(top, GET_WINDOW_CMD.GW_OWNER); !owner.IsNull; owner = PInvoke.GetWindow(owner, GET_WINDOW_CMD.GW_OWNER))
                if (owner == target) return null;
        var text = stackalloc char[256];
        var n = PInvoke.GetWindowText(top, text, 256);
        return n > 0 ? $"the window \"{new string(text, 0, n)}\"" : $"a window of class {ClassOf(top)}";
    }

    private async Task<Outcome> PointerAsync(InputRequest request, nint hwnd, string route, CancellationToken ct)
    {
        if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
        var points = request switch { ClickInput c => [c.Point], ScrollInput s => [s.Point], DragInput d => d.Path, HoverInput h => [h.Point], _ => (IReadOnlyList<ScreenPoint>)[] };
        var (mapped, refusal) = PointerPlan.Map(_ledger, points, route, w => TryHwnd(w, out _, out var h) && PInvoke.GetWindowRect(new HWND(h), out var r) ? new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top) : null);
        if (refusal is not null) return refusal;
        // The capture of a window does not show the popups over it; one of the display does.
        var popups = _ledger.TryGet(points[0].CaptureId, out _, out _, out _, out var captured, out _) && captured is null;
        if (PointerPlan.Covered(mapped!, route, p => Cover(hwnd, p, popups)) is { } covered) return covered;
        var at = mapped[0];
        var mods = new List<(ushort Vk, bool Ext)>();
        foreach (var m in PointerPlan.Held(request))
            if (NativeKeyCodes.WindowsVirtualKey(m) is { } vk) mods.Add((vk, NativeKeyCodes.WindowsExtended(m)));
            else return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no virtual key for {m}");
        switch (request)
        {
            case ClickInput c:
            {
                if (c.Count is < 1 or > 3) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "click count is 1 to 3");
                Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                Hold(mods, down: true);
                var (down, up, data) = Buttons(c.Button);
                try
                {
                    for (var i = 0; i < c.Count; i++)
                    {
                        Mouse(at, down, data);
                        await Task.Delay(10, CancellationToken.None).ConfigureAwait(false); // spec timing.click_hold_ms; a button that went down comes up
                        Mouse(at, up, data);
                        if (i + 1 < c.Count) await Task.Delay(20, ct).ConfigureAwait(false); // spec timing.multi_click_gap_ms
                    }
                }
                finally { Hold(mods, down: false); }
                return Delivered(route, $"clicked {c.Count}x at {at.X:0.#},{at.Y:0.#}");
            }
            case HoverInput:
                Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                return PointerPlan.Hovered(route, at);
            case ScrollInput s:
            {
                if (Math.Abs(s.NotchesX) > PointerPlan.MaxNotches || Math.Abs(s.NotchesY) > PointerPlan.MaxNotches) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "1 to 50 notches");
                Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                Hold(mods, down: true);
                // WHEEL_DELTA 120 per notch (spec pointer.scroll.windows); a positive wheel scrolls up, so down is negative.
                if (s.NotchesY != 0) Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_WHEEL, unchecked((uint)(-s.NotchesY * 120)));
                if (s.NotchesX != 0) Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_HWHEEL, unchecked((uint)(s.NotchesX * 120)));
                Hold(mods, down: false);
                return Delivered(route, $"scrolled {s.NotchesX},{s.NotchesY} notches at {at.X:0.#},{at.Y:0.#}");
            }
            case DragInput d:
            {
                var path = PointerPlan.Interpolate(mapped, d.Duration, out var step);
                var (down, up, data) = Buttons(d.Button);
                Mouse(path[0], MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                Hold(mods, down: true);
                Mouse(path[0], down, data);
                try
                {
                    await Task.Delay(PointerPlan.PickupMs, ct).ConfigureAwait(false);
                    foreach (var p in path.Skip(1)) { Mouse(p, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE); await Task.Delay(step, ct).ConfigureAwait(false); }
                    await Task.Delay(500, ct).ConfigureAwait(false); // spec pointer.drag.params.drop_dwell_ms
                }
                finally
                {
                    Mouse(path[^1], up, data);
                    Hold(mods, down: false); // after the release: an app reads there whether to copy or move
                }
                return Delivered(route, $"dragged through {mapped.Count} points in {path.Count - 1} steps");
            }
            default:
                return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        }
    }

    /// <summary>Presses the modifiers in order, or releases them in reverse.</summary>
    private static void Hold(List<(ushort Vk, bool Ext)> modifiers, bool down)
    {
        for (var i = 0; i < modifiers.Count; i++)
        {
            var (vk, ext) = modifiers[down ? i : modifiers.Count - 1 - i];
            Key(vk, ext, down);
        }
    }

    private static (MOUSE_EVENT_FLAGS Down, MOUSE_EVENT_FLAGS Up, uint Data) Buttons(PointerButton b) => b switch
    {
        PointerButton.Left => (MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTDOWN, MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP, 0),
        PointerButton.Right => (MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTDOWN, MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTUP, 0),
        PointerButton.Middle => (MOUSE_EVENT_FLAGS.MOUSEEVENTF_MIDDLEDOWN, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MIDDLEUP, 0),
        PointerButton.Back => (MOUSE_EVENT_FLAGS.MOUSEEVENTF_XDOWN, MOUSE_EVENT_FLAGS.MOUSEEVENTF_XUP, 1),  // XBUTTON1
        _ => (MOUSE_EVENT_FLAGS.MOUSEEVENTF_XDOWN, MOUSE_EVENT_FLAGS.MOUSEEVENTF_XUP, 2),                     // XBUTTON2
    };

    /// <summary>One mouse event at a virtual-desktop pixel, as SendInput's normalized absolute coordinates over the virtual desktop.</summary>
    private static unsafe void Mouse((double X, double Y) p, MOUSE_EVENT_FLAGS flags, uint data = 0)
    {
        double vx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN), vy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        double vw = Math.Max(2, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN)), vh = Math.Max(2, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN));
        var input = new INPUT { type = INPUT_TYPE.INPUT_MOUSE };
        input.Anonymous.mi = new MOUSEINPUT
        {
            dx = (int)Math.Round((p.X - vx) * 65535 / (vw - 1)),
            dy = (int)Math.Round((p.Y - vy) * 65535 / (vh - 1)),
            mouseData = data,
            dwFlags = flags | MOUSE_EVENT_FLAGS.MOUSEEVENTF_ABSOLUTE | MOUSE_EVENT_FLAGS.MOUSEEVENTF_VIRTUALDESK,
        };
        PInvoke.SendInput(1, &input, sizeof(INPUT));
    }

    private static Outcome Delivered(string route, string what) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"{what}; pointer input has no generic proof: read the target");

    private static async Task<Outcome> ChordAsync(KeyChordInput chord, string route, CancellationToken ct)
    {
        var mods = new List<(ushort Vk, bool Ext)>();
        foreach (var m in chord.Modifiers)
        {
            if (NativeKeyCodes.WindowsVirtualKey(m) is not { } vk) return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no virtual key for {m}");
            mods.Add((vk, NativeKeyCodes.WindowsExtended(m)));
        }
        if (NativeKeyCodes.WindowsVirtualKey(chord.Key) is not { } key) return Outcome.Refused(RefusalCode.UnsupportedKey, route);
        var ext = NativeKeyCodes.WindowsExtended(chord.Key);
        var sent = 0;
        foreach (var (vk, e) in mods) { sent += Key(vk, e, down: true); await Task.Delay(KeyGap, ct).ConfigureAwait(false); }
        for (var i = 0; i < chord.Taps; i++)
        {
            if (i > 0) await Task.Delay(KeyGap, ct).ConfigureAwait(false);
            sent += Key(key, ext, down: true);
            await Task.Delay(KeyGap, CancellationToken.None).ConfigureAwait(false);
            sent += Key(key, ext, down: false);
        }
        for (var i = mods.Count - 1; i >= 0; i--) { await Task.Delay(KeyGap, ct).ConfigureAwait(false); sent += Key(mods[i].Vk, mods[i].Ext, down: false); }
        var expected = 2 * chord.Taps + 2 * mods.Count;
        return sent == expected
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target")
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], Hint: $"SendInput accepted {sent} of {expected} events (blocked by another input source?)");
    }

    /// <summary>
    /// Text goes in groups, for the app to read when it gets to it: its queue keeps them in order (spec text.pace). The queue
    /// has an end, and what comes after that is lost, so a long text is held back to what the slowest app can follow.
    /// </summary>
    private async Task<Outcome> TextAsync(TextInput input, nint hwnd, string route, Deadline deadline, CancellationToken ct)
    {
        var text = input.Text;
        if (input.CaughtUp) _readBy = 0;
        // KEYEVENTF_UNICODE carries one UTF-16 unit; a surrogate pair is two down/up events (spec text.per_os.windows).
        var single = TypingRules.OneAtATime.Contains(ClassOf(FocusOf(hwnd, null)));
        var ahead = TypingRules.WindowsAhead * TypingRules.WindowsThenMs;
        var units = 0;
        while (units < text.Length)
        {
            if (deadline.Expired) return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, "deadline");
            var now = System.Environment.TickCount64;
            if (_readBy - now > ahead)
            {
                await Task.Delay((int)Math.Min(_readBy - now - ahead, 100), ct).ConfigureAwait(false);
                continue;
            }
            // A line break, tab or backspace as a character is dropped or drawn as a box by many apps: it is its key.
            var control = text[units] switch { '\n' => VIRTUAL_KEY.VK_RETURN, '\t' => VIRTUAL_KEY.VK_TAB, '\b' => VIRTUAL_KEY.VK_BACK, _ => default };
            var group = control != default ? 1 : GroupAt(text, units, single ? 1 : TypingRules.WindowsGroup);
            var sent = control != default
                ? (Key((ushort)control, false, down: true) + Key((ushort)control, false, down: false)) / 2
                : Unicode(text.AsSpan(units, group));
            units += sent;
            if (sent != group)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"SendInput stopped after {TextUnits.CodePoints(text[..units])} code points");
            _readBy = Math.Max(_readBy, now) + group * TypingRules.WindowsThenMs;
            if (units < text.Length || control != default)
                await Task.Delay(single || control != default ? KeyGap : TimeSpan.FromMilliseconds(TypingRules.WindowsGapMs), ct).ConfigureAwait(false);
        }
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)");
    }

    /// <summary>When the slowest app has read all text sent so far, in ticks.</summary>
    private long _readBy;

    /// <summary>How many units go at once from there: up to the next key of its own, and never half of a pair.</summary>
    internal static int GroupAt(string text, int start, int most)
    {
        var length = Math.Min(most, text.Length - start);
        if (text.AsSpan(start, length).IndexOfAny('\n', '\t', '\b') is >= 0 and var key) return key;
        if (!char.IsHighSurrogate(text[start + length - 1]) || start + length == text.Length || !char.IsLowSurrogate(text[start + length])) return length;
        return length > 1 ? length - 1 : 2;
    }

    private static unsafe int Key(ushort vk, bool extended, bool down)
    {
        var flags = (extended ? KEYBD_EVENT_FLAGS.KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP);
        var input = new INPUT { type = INPUT_TYPE.INPUT_KEYBOARD };
        input.Anonymous.ki = new KEYBDINPUT { wVk = (VIRTUAL_KEY)vk, dwFlags = flags };
        return (int)PInvoke.SendInput(1, &input, sizeof(INPUT));
    }

    /// <summary>Sends the units in one call, so that nothing gets between them; how many of them went.</summary>
    private static unsafe int Unicode(ReadOnlySpan<char> units)
    {
        var inputs = stackalloc INPUT[2 * units.Length];
        for (var i = 0; i < 2 * units.Length; i++)
        {
            inputs[i] = new INPUT { type = INPUT_TYPE.INPUT_KEYBOARD };
            inputs[i].Anonymous.ki = new KEYBDINPUT { wScan = units[i / 2], dwFlags = KEYBD_EVENT_FLAGS.KEYEVENTF_UNICODE | (i % 2 == 0 ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP) };
        }
        return (int)PInvoke.SendInput((uint)(2 * units.Length), inputs, sizeof(INPUT)) / 2;
    }

    /// <summary>Foreground already, or made so (SetForegroundWindow, then the AttachThreadInput fallback) when allowed.</summary>
    private static async Task<bool> ForegroundAsync(nint hwnd, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        var target = new HWND(hwnd);
        bool IsForeground() => PInvoke.GetAncestor(PInvoke.GetForegroundWindow(), GET_ANCESTOR_FLAGS.GA_ROOT) == PInvoke.GetAncestor(target, GET_ANCESTOR_FLAGS.GA_ROOT);
        if (IsForeground()) return true;
        if ((allowed & Effect.FocusSteal) == 0) return false;
        PInvoke.SetForegroundWindow(target);
        // spec timing.foreground_activation_ms: 250 direct, 750 total, polled every 25.
        if (await PollAsync(IsForeground, TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false)) return true;
        unsafe
        {
            var mine = PInvoke.GetCurrentThreadId();
            var theirs = PInvoke.GetWindowThreadProcessId(PInvoke.GetForegroundWindow(), null);
            PInvoke.AttachThreadInput(mine, theirs, true);
            PInvoke.BringWindowToTop(target);
            PInvoke.SetForegroundWindow(target);
            PInvoke.AttachThreadInput(mine, theirs, false);
        }
        return !deadline.Expired && await PollAsync(IsForeground, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
    }

    private static async Task<bool> PollAsync(Func<bool> ok, TimeSpan budget, CancellationToken ct)
    {
        var until = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < until)
        {
            if (ok()) return true;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        return ok();
    }

    /// <summary>The process token's mandatory integrity RID (low 0x1000, medium 0x2000, high 0x3000, system 0x4000); -1 unreadable.</summary>
    internal static unsafe long Integrity(int pid)
    {
        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (process.IsNull) return -1;
        try
        {
            HANDLE token;
            if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, &token)) return -1;
            try
            {
                uint size;
                PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, &size);
                var buf = stackalloc byte[(int)Math.Max(size, 64)];
                if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, buf, size, &size)) return -1;
                var label = (TOKEN_MANDATORY_LABEL*)buf;
                var sid = label->Label.Sid;
                var count = *PInvoke.GetSidSubAuthorityCount(sid);
                return *PInvoke.GetSidSubAuthority(sid, (uint)(count - 1));
            }
            finally { PInvoke.CloseHandle(token); }
        }
        finally { PInvoke.CloseHandle(process); }
    }

    private static bool TryHwnd(WindowId id, out int pid, out nint hwnd)
    {
        pid = 0; hwnd = 0;
        var p = id.Value.Split('|');
        if (p.Length != 4 || p[0] != "uia" || !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return false;
        if (!long.TryParse(p[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) return false;
        hwnd = (nint)h;
        return true;
    }

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
