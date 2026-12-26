using System.Text;
using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using W = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Physical input on wlroots compositors (spec routes <c>wl_virtual_keyboard</c>, <c>wl_virtual_pointer</c>):
/// zwp_virtual_keyboard_v1 with a keymap built for each request, so any character types whatever the user's layout,
/// and zwlr_virtual_pointer_v1 in absolute layout coordinates. Keyboard focus is proven through the compositor's IPC
/// (sway); without it keys are refused, since a virtual keyboard types into whatever has focus.
/// </summary>
internal sealed class WaylandInputBackend : IInputBackend
{
    private const string Platform = "linux_wayland";
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(8), TextGap = TimeSpan.FromMilliseconds(TypingRules.WaylandPaceMs);
    private const int ChunkKeysyms = XkbKeymap.Capacity;

    private readonly object _gate = new();
    private readonly WaylandClient _c;
    private readonly uint _keyboard, _pointer;
    private readonly CaptureLedger? _ledger;
    private bool _disposed;

    private readonly IAccessibleWindows? _a11y;

    private WaylandInputBackend(WaylandClient c, uint keyboard, uint pointer, CaptureLedger? ledger, IAccessibleWindows? a11y)
    {
        _a11y = a11y;
        _c = c;
        _keyboard = keyboard;
        _pointer = pointer;
        _ledger = ledger;
        AvailableRoutes = InputRouteCatalog.All.Where(r => (r.Id == InputRouteIds.WlVirtualKeyboard && keyboard != 0) || (r.Id == InputRouteIds.WlVirtualPointer && pointer != 0)).ToList();
    }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; }

    /// <summary>Connects to $WAYLAND_DISPLAY; null without a compositor or when it offers neither virtual device.</summary>
    /// <param name="a11y">Tells a process's windows apart; without it a process that has several is refused.</param>
    public static WaylandInputBackend? TryOpen(CaptureLedger? ledger = null, IAccessibleWindows? a11y = null)
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        var seat = c.Bind(W.WlSeat.Name, 1);
        var kbm = c.Bind(W.ZwpVirtualKeyboardManagerV1.Name, 1);
        var ptm = c.Bind(W.ZwlrVirtualPointerManagerV1.Name, 1);
        uint kb = 0, pt = 0;
        if (seat != 0 && kbm != 0) { kb = c.NewId(); c.Send(kbm, W.ZwpVirtualKeyboardManagerV1.Request.CreateVirtualKeyboard, new WireWriter().Object(seat).Uint(kb)); }
        if (seat != 0 && ptm != 0) { pt = c.NewId(); c.Send(ptm, W.ZwlrVirtualPointerManagerV1.Request.CreateVirtualPointer, new WireWriter().Object(seat).Uint(pt)); }
        if ((kb == 0 && pt == 0) || !c.Roundtrip(TimeSpan.FromSeconds(3))) { c.Dispose(); return null; }
        return new WaylandInputBackend(c, kb, pt, ledger, a11y);
    }

    /// <summary>The display server knows windows, not fields: which field has a window's keyboard is the accessibility tree's to say.</summary>
    public ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken cancellationToken = default) =>
        new(Evidence<bool>.Unknown("the display server does not know fields"));

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var kind = InputPlanner.KindOf(request);
        var where = $"{Platform}.{kind.ToString().ToLowerInvariant()}";
        request = InputPlanner.Resolved("linux", request);
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("linux", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, where);
        if (target is null || !X11Windows.TryPid(target.Value, out _)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, where, "input needs an AT-SPI window id");
        var id = target.Value;
        long container = 0;
        if (SwayIpc.Available)
        {
            var (match, whyNot) = await WindowMatch.FindAsync(_a11y, id, () => SwayIpc.Candidates(id), deadline, cancellationToken, placed: false).ConfigureAwait(false);
            if (match is null) return whyNot is null ? Outcome.Refused(RefusalCode.StaleElement, where, "the compositor lists no window for the target's process") : Outcome.Refused(RefusalCode.AmbiguousTarget, where, $"Nothing was sent: {whyNot}.");
            container = match.Id;
        }
        return await InputPlanner.RunAsync(Platform, kind, allowed, AvailableRoutes, r => new ValueTask<Outcome>(Task.Run(() =>
        {
            lock (_gate)
                return r.Id == InputRouteIds.WlVirtualPointer ? Pointer(request, id, container, r.Id, allowed) : Keys(request, id, container, r.Id, allowed, deadline);
        }, cancellationToken))).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- keyboard

    private Outcome Keys(InputRequest request, WindowId target, long container, string route, Effect allowed, Deadline deadline)
    {
        if (!SwayIpc.Available) return InputPlanner.Skip("keyboard focus cannot be proven without compositor IPC (sway)");
        var w = SwayIpc.Window(target, container);
        if (w is null) return Outcome.Refused(RefusalCode.StaleElement, route, "the compositor lists no window for the target's process");
        if (!w.Value.Focused)
        {
            if ((allowed & Effect.FocusSteal) == 0) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the target window does not have keyboard focus; focus_steal is not allowed");
            SwayIpc.Focus(container);
            var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(750);
            while (SwayIpc.Window(target, container) is not { Focused: true } && DateTime.UtcNow < until) System.Threading.Thread.Sleep(25);
            if (SwayIpc.Window(target, container) is not { Focused: true }) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the window did not take keyboard focus");
        }
        switch (request)
        {
            case KeyChordInput chord:
            {
                foreach (var m in chord.Modifiers)
                    if (NativeKeyCodes.Evdev(m) is null) return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no key for {m}");
                // A named key on its evdev keycode in the pc+us map; a key without one as an extra keysym.
                var map = new XkbKeymap();
                int code;
                if (NativeKeyCodes.Evdev(chord.Key) is { } evdev) code = evdev + 8;
                else if (NativeKeyCodes.X11Keysym(chord.Key) is { } sym) code = map.Keycode(sym);
                else return Outcome.Refused(RefusalCode.UnsupportedKey, route);
                Upload(map);
                var mods = chord.Modifiers.Select(ModifierOf).Distinct().ToList();
                var mask = 0u;
                foreach (var m in mods) { Key(m.Keycode, true); mask |= m.Mask; Modifiers(mask); }
                for (var i = 0; i < chord.Taps && !deadline.Expired; i++) { Key(code, true); Key(code, false); }
                for (var i = mods.Count - 1; i >= 0; i--) { Key(mods[i].Keycode, false); mask &= ~mods[i].Mask; Modifiers(mask); }
                return _c.Roundtrip(TimeSpan.FromSeconds(2))
                    ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target")
                    : Outcome.Refused(RefusalCode.InputBusy, route, _c.Error ?? "the compositor did not answer");
            }
            case TextInput text:
            {
                var runes = text.Text.EnumerateRunes().ToList();
                var sent = 0;
                while (sent < runes.Count)
                {
                    if (deadline.Expired) break;
                    // One keymap per chunk of at most ChunkKeysyms distinct characters (spec keys.wayland_rules).
                    var map = new XkbKeymap();
                    var codes = new List<int>();
                    for (var i = sent; i < runes.Count; i++)
                    {
                        // Enter, Tab and BackSpace as characters are their real keys (evdev 28, 15, 14).
                        var k = runes[i].Value switch { '\n' or '\r' => 36, '\t' => 23, '\b' => 22, _ => map.Keycode(Keysym(runes[i])) };
                        if (k < 0) break;
                        codes.Add(k);
                    }
                    Upload(map);
                    foreach (var k in codes)
                    {
                        // Enter, Tab and BackSpace can move the keyboard or open something (text.pace).
                        var gap = k is 36 or 23 or 22 ? KeyGap : TextGap;
                        Key(k, true, gap);
                        Key(k, false, gap);
                    }
                    if (!_c.Roundtrip(TimeSpan.FromSeconds(2))) break;
                    sent += codes.Count;
                }
                return sent == runes.Count
                    ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)")
                    : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"{sent} of {runes.Count} code points sent");
            }
            default:
                return InputPlanner.Skip("the virtual keyboard carries keys and text");
        }
    }

    private static (int Keycode, uint Mask) ModifierOf(Modifier m)
    {
        int mask = m switch
        {
            Modifier.Shift or Modifier.LeftShift or Modifier.RightShift => XkbKeymap.Shift,
            Modifier.Ctrl or Modifier.LeftCtrl or Modifier.RightCtrl => XkbKeymap.Control,
            Modifier.Alt or Modifier.LeftAlt or Modifier.RightAlt => XkbKeymap.Mod1,
            _ => XkbKeymap.Mod4,
        };
        return (XkbKeymap.ModifierKeycode(mask), (uint)mask);
    }

    private static uint Keysym(Rune r) => r.Value switch
    {
        '\n' or '\r' => 0xff0d, // Return
        '\t' => 0xff09,         // Tab
        '\b' => 0xff08,         // BackSpace
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => (uint)r.Value,
        _ => 0x01000000u | (uint)r.Value,
    };

    /// <summary>zwp_virtual_keyboard_v1.keymap(XKB_V1, fd, size): the text in a memfd, NUL-terminated.</summary>
    private unsafe void Upload(XkbKeymap map)
    {
        var bytes = Encoding.UTF8.GetBytes(map.Text() + "\0");
        var fd = Libc.memfd_create("hpd-keymap", Libc.MfdCloexec);
        if (fd < 0) throw new IOException($"memfd_create failed (errno {Libc.Errno})");
        try
        {
            fixed (byte* b = bytes)
                for (var off = 0; off < bytes.Length;)
                {
                    var n = Libc.write(fd, b + off, (nuint)(bytes.Length - off));
                    if (n <= 0) throw new IOException($"write failed (errno {Libc.Errno})");
                    off += (int)n;
                }
            _c.Send(_keyboard, W.ZwpVirtualKeyboardV1.Request.Keymap, new WireWriter().Uint(W.WlKeyboard.KeymapFormat.XkbV1).Fd(fd).Uint((uint)bytes.Length));
            _c.Roundtrip(TimeSpan.FromSeconds(2));
        }
        finally { Libc.close(fd); }
    }

    private void Key(int xkbKeycode, bool down, TimeSpan? gap = null)
    {
        _c.Send(_keyboard, W.ZwpVirtualKeyboardV1.Request.Key, new WireWriter().Uint(Now()).Uint((uint)(xkbKeycode - 8)).Uint(down ? W.WlKeyboard.KeyState.Pressed : W.WlKeyboard.KeyState.Released)); // time, evdev key, state
        System.Threading.Thread.Sleep(gap ?? KeyGap);
    }

    private void Modifiers(uint depressed) => _c.Send(_keyboard, W.ZwpVirtualKeyboardV1.Request.Modifiers, new WireWriter().Uint(depressed).Uint(0).Uint(0).Uint(0));

    private static uint Now() => unchecked((uint)System.Environment.TickCount64);

    // ---------------------------------------------------------------- pointer

    private static uint Button(PointerButton b) => b switch
    {
        PointerButton.Left => 0x110, PointerButton.Right => 0x111, PointerButton.Middle => 0x112, PointerButton.Back => 0x113, _ => 0x114, // BTN_*
    };

    private Outcome Pointer(InputRequest request, WindowId target, long container, string route, Effect allowed)
    {
        if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
        if (SwayIpc.Layout() is not { } layout) return InputPlanner.Skip("the output layout cannot be read without compositor IPC (sway)");
        var points = request switch { ClickInput c => [c.Point], ScrollInput s => [s.Point], DragInput d => d.Path, HoverInput h => [h.Point], _ => (IReadOnlyList<ScreenPoint>)[] };
        var (mapped, refusal) = PointerPlan.Map(_ledger, points, route, w => w == target ? SwayIpc.Window(target, container)?.Content : null);
        if (refusal is not null) return refusal;
        if (PointerPlan.Covered(mapped!, route, p => SwayIpc.Cover(container, p), (allowed & Effect.FocusSteal) == 0 ? null : () => SwayIpc.Focus(container)) is { } covered) return covered;
        void Move((double X, double Y) p) =>
            _c.Send(_pointer, W.ZwlrVirtualPointerV1.Request.MotionAbsolute, new WireWriter().Uint(Now()).Uint((uint)Math.Round(p.X - layout.X)).Uint((uint)Math.Round(p.Y - layout.Y)).Uint((uint)layout.Width).Uint((uint)layout.Height)); // motion_absolute
        void Frame() => _c.Send(_pointer, W.ZwlrVirtualPointerV1.Request.Frame, new WireWriter());
        void Press(uint button, bool down) { _c.Send(_pointer, W.ZwlrVirtualPointerV1.Request.Button, new WireWriter().Uint(Now()).Uint(button).Uint(down ? W.WlPointer.ButtonState.Pressed : W.WlPointer.ButtonState.Released)); Frame(); }
        if (PointerPlan.Held(request).Count > 0) return InputPlanner.Skip("the virtual pointer cannot hold modifiers (spec refusal modified_pointer_unavailable)");
        var at = mapped![0];
        switch (request)
        {
            case ClickInput c:
            {
                if (c.Count is < 1 or > 3) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "click count is 1 to 3");
                Move(at); Frame();
                _c.Roundtrip(TimeSpan.FromSeconds(2)); // the motion lands before the press (spec pointer.multi_click.linux_wayland)
                for (var i = 0; i < c.Count; i++)
                {
                    Press(Button(c.Button), true);
                    System.Threading.Thread.Sleep(10);
                    Press(Button(c.Button), false);
                    if (i + 1 < c.Count) System.Threading.Thread.Sleep(50);
                }
                return Delivered(route, $"clicked {c.Count}x at {at.X:0.#},{at.Y:0.#}");
            }
            case ScrollInput s:
            {
                if (Math.Abs(s.NotchesX) > PointerPlan.MaxNotches || Math.Abs(s.NotchesY) > PointerPlan.MaxNotches) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "1 to 50 notches");
                Move(at); Frame();
                // axis_source(wheel) then axis_discrete(time, axis, value, discrete): 15 units a notch, as libinput reports.
                foreach (var (axis, notches) in new[] { (W.WlPointer.Axis.VerticalScroll, s.NotchesY), (W.WlPointer.Axis.HorizontalScroll, s.NotchesX) })
                {
                    if (notches == 0) continue;
                    _c.Send(_pointer, W.ZwlrVirtualPointerV1.Request.AxisSource, new WireWriter().Uint(W.WlPointer.AxisSource.Wheel));
                    _c.Send(_pointer, W.ZwlrVirtualPointerV1.Request.AxisDiscrete, new WireWriter().Uint(Now()).Uint(axis).Fixed(15.0 * notches).Int(notches));
                    Frame();
                }
                return Delivered(route, $"scrolled {s.NotchesX},{s.NotchesY} notches at {at.X:0.#},{at.Y:0.#}");
            }
            case HoverInput:
                Move(at); Frame();
                _c.Roundtrip(TimeSpan.FromSeconds(2));
                return PointerPlan.Hovered(route, at);
            case DragInput d:
            {
                var path = PointerPlan.Interpolate(mapped, d.Duration, out var step);
                Move(path[0]); Frame();
                _c.Roundtrip(TimeSpan.FromSeconds(2));
                Press(Button(d.Button), true);
                try
                {
                    System.Threading.Thread.Sleep(PointerPlan.PickupMs);
                    foreach (var p in path.Skip(1)) { Move(p); Frame(); System.Threading.Thread.Sleep(step); }
                    System.Threading.Thread.Sleep(150);
                }
                finally { Press(Button(d.Button), false); }
                return Delivered(route, $"dragged through {mapped.Count} points in {path.Count - 1} steps");
            }
            default:
                return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        }
    }

    private Outcome Delivered(string route, string what) =>
        _c.Roundtrip(TimeSpan.FromSeconds(2))
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"{what}; pointer input has no generic proof: read the target")
            : Outcome.Refused(RefusalCode.InputBusy, route, _c.Error ?? "the compositor did not answer");

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _disposed = true; _c.Dispose(); }
        }
        return ValueTask.CompletedTask;
    }
}
