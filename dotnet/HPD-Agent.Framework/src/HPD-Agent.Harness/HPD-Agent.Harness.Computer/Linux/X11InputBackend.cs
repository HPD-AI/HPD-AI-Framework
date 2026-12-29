using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Physical keyboard and text input on X11 through XTest (spec routes <c>x11_xtest</c>, <c>x11_xtest_keymap</c>).
/// The route comes from the generated ladder via <see cref="InputPlanner"/>; both routes need the target window
/// to hold the X input focus (it is given focus only when the policy allows <see cref="Effect.FocusSteal"/>).
/// A character the keymap lacks is lent a spare keycode, which is taken back later (spec keys.linux_rules, text.pace).
/// Pointer points are mapped through the <see cref="CaptureLedger"/> of the capture they name (spec coordinates),
/// and refused with layout_changed when the captured window has moved since.
/// </summary>
internal sealed class X11InputBackend : IInputBackend
{
    private const string Platform = "linux_x11";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { InputRouteIds.X11Xtest, InputRouteIds.X11XtestKeymap, InputRouteIds.X11Xsendevent };
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(10); // spec timing.key_gap_ms
    private static readonly TimeSpan TextGap = TimeSpan.FromMilliseconds(TypingRules.X11PaceMs);

    private readonly object _gate = new();
    private readonly nint _display;
    private bool _disposed;

    static X11InputBackend() => Xlib.XInitThreads();

    private readonly CaptureLedger? _ledger;

    private readonly IAccessibleWindows? _a11y;

    private X11InputBackend(nint display, IReadOnlyList<InputRoute> routes, CaptureLedger? ledger, IAccessibleWindows? a11y)
    {
        _a11y = a11y;
        _display = display;
        AvailableRoutes = routes;
        _ledger = ledger;
    }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; }

    /// <summary>Opens the X display (DISPLAY); null when there is none or XTest is missing.</summary>
    /// <param name="ledger">The capture backend's ledger; without it pointer input is refused.</param>
    /// <param name="a11y">Tells a process's windows apart; without it input to a process that has several is refused.</param>
    public static unsafe X11InputBackend? TryOpen(CaptureLedger? ledger = null, IAccessibleWindows? a11y = null)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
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
        return new X11InputBackend(d, routes, ledger, a11y);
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
        if (target is null) return Outcome.Refused(RefusalCode.ForegroundUnavailable, where, "input needs the target window");
        if (!X11Windows.TryPid(target.Value, out var pid)) return Outcome.Refused(RefusalCode.StaleElement, where, "not an AT-SPI window id");
        var id = target.Value;
        var (match, whyNot) = await WindowMatch.FindAsync(_a11y, id, () => { lock (_gate) return X11Windows.Candidates(_display, id); }, deadline, cancellationToken).ConfigureAwait(false);
        if (match is null) return whyNot is null ? Outcome.Refused(RefusalCode.StaleElement, where, "no X window for the target") : Outcome.Refused(RefusalCode.AmbiguousTarget, where, $"Nothing was sent: {whyNot}.");
        if (!match.Visible) return Outcome.Refused(RefusalCode.ForegroundUnavailable, where, "the window is minimized; restore it first");
        return await InputPlanner.RunAsync(Platform, kind, allowed, AvailableRoutes, async route =>
        {
            try
            {
                return await Task.Run(() => route.Id == InputRouteIds.X11Xsendevent ? SendEvent(request, pid, id, match.Id, route.Id) : Send(request, id, match.Id, route.Id, allowed, deadline), cancellationToken)
                    .WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) { return Outcome.Uncertain(route.Id, "the time for the step ran out while it was being sent"); }
        }).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- x11_xsendevent (background)

    /// <summary>
    /// Toolkits that drop synthetic (send_event) input (spec x11_xsendevent notes: GTK 3/4, Chromium, Electron, CEF),
    /// recognized by the libraries the target process has mapped.
    /// </summary>
    internal static string? DropsSendEvent(int pid)
    {
        const string unknown = "the target's libraries cannot be read, so its toolkit is unknown";
        if (ProcessFiles.Folder(pid) is not { } process) return unknown;
        string maps;
        try { maps = File.ReadAllText($"{process}/maps"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return unknown; }
        foreach (var (lib, name) in new[] { ("libgtk-3", "GTK 3"), ("libgtk-4", "GTK 4"), ("libcef", "CEF"), ("libelectron", "Electron"), ("/chrome", "Chromium"), ("libQt6WebEngine", "Chromium (QtWebEngine)"), ("libQt5WebEngine", "Chromium (QtWebEngine)") })
            if (maps.Contains(lib, StringComparison.Ordinal)) return $"{name} drops synthetic send_event input";
        return null;
    }

    private unsafe Outcome SendEvent(InputRequest request, int pid, WindowId target, nuint window, string route)
    {
        if (DropsSendEvent(pid) is { } why) return InputPlanner.Skip(why);
        lock (_gate)
        {
            var ev = stackalloc byte[Xlib.EventSize];
            switch (request)
            {
                case KeyChordInput chord:
                {
                    foreach (var m in chord.Modifiers)
                        if (NativeKeyCodes.X11Keysym(m) is null) return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no key for {m}");
                    uint state = 0;
                    foreach (var m in chord.Modifiers) state |= m switch
                    {
                        Modifier.Shift or Modifier.LeftShift or Modifier.RightShift => 1u,      // ShiftMask
                        Modifier.Ctrl or Modifier.LeftCtrl or Modifier.RightCtrl => 4u,         // ControlMask
                        Modifier.Alt or Modifier.LeftAlt or Modifier.RightAlt => 8u,            // Mod1Mask
                        _ => 64u,                                                                // Mod4Mask (Super)
                    };
                    if (NativeKeyCodes.X11Keysym(chord.Key) is not { } sym || Xlib.XKeysymToKeycode(_display, sym) is var code && code == 0)
                        return InputPlanner.Skip("no keycode emits this key on the live keymap");
                    var focus = FocusWithin(window);
                    foreach (var press in new[] { true, false })
                    {
                        Xlib.FillKey(ev, press, _display, focus, Xlib.XDefaultRootWindow(_display), state, code);
                        if (Xlib.XSendEvent(_display, focus, 1, press ? Xlib.KeyPressMask : Xlib.KeyReleaseMask, ev) == 0) return Outcome.Refused(RefusalCode.BackgroundUnavailable, route, "XSendEvent failed");
                    }
                    Xlib.XSync(_display, 0);
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a synthetic key (send_event); some toolkits ignore it: read the target");
                }
                case ClickInput c when _ledger is not null && c.Count == 1 && (c.Modifiers ?? []).Count == 0:
                {
                    // The moved check compares frames, as captures record them (O47); event coordinates are the client's.
                    var (mapped, refusal) = PointerPlan.Map(_ledger, [c.Point], route, w => w == target && X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out var b) ? b : null);
                    if (refusal is not null) return refusal;
                    if (!X11Windows.TryBounds(_display, window, out var wb)) return Outcome.Refused(RefusalCode.StaleElement, route, "the window is gone");
                    var (x, y) = mapped![0];
                    foreach (var press in new[] { true, false })
                    {
                        Xlib.FillButton(ev, press, _display, window, Xlib.XDefaultRootWindow(_display), (int)(x - wb.X), (int)(y - wb.Y), (int)x, (int)y, Button(c.Button));
                        Xlib.XSendEvent(_display, window, 1, press ? Xlib.ButtonPressMask : Xlib.ButtonReleaseMask, ev);
                    }
                    Xlib.XSync(_display, 0);
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a synthetic click (send_event); read the target");
                }
                default:
                    return InputPlanner.Skip("send_event carries single keys and single plain clicks only");
            }
        }
    }

    /// <summary>The X focus window if it lies inside the target, else the target itself.</summary>
    private unsafe nuint FocusWithin(nuint window)
    {
        nuint focus;
        int revert;
        Xlib.XGetInputFocus(_display, &focus, &revert);
        return focus > Xlib.PointerRoot && HasFocus(window) ? focus : window;
    }

    private Outcome Send(InputRequest request, WindowId target, nuint window, string route, Effect allowed, Deadline deadline)
    {
        lock (_gate)
        {
            if (!HasFocus(window))
            {
                if ((allowed & Effect.FocusSteal) == 0) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the target window does not have the input focus; focus_steal is not allowed");
                Xlib.XRaiseWindow(_display, window);
                Xlib.XSetInputFocus(_display, window, Xlib.RevertToParent, 0);
                Xlib.XSync(_display, 0);
                var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(750); // spec timing.foreground_activation_ms total
                while (!HasFocus(window) && DateTime.UtcNow < until) System.Threading.Thread.Sleep(25);
                if (!HasFocus(window)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "the window did not take the input focus");
            }
            switch (request)
            {
                case ClickInput or ScrollInput or DragInput or HoverInput:
                    return Pointer(request, target, window, route, allowed);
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
                    // With modifiers it is the key that counts: apps read a shortcut from the key's Latin letter, whatever the active layout.
                    var key = OnLayout(sym);
                    if (key.Code == 0 && mods.Count == 0) { LendAll([sym], pairs: false); key = Lent(sym); }
                    if (key.Code == 0 && mods.Count > 0) key = new(Xlib.XKeysymToKeycode(_display, sym));
                    if (key.Code == 0) return Outcome.Refused(RefusalCode.UnsupportedKey, route, "no keycode emits this key");
                    if (_lentNew) Settle();
                    try
                    {
                        foreach (var mc in mods) Key(mc, true);
                        for (var i = 0; i < chord.Taps && !deadline.Expired; i++) Tap(mods.Count == 0 ? key : key with { Shift = false });
                        for (var i = mods.Count - 1; i >= 0; i--) Key(mods[i], false);
                    }
                    finally { KeepLent(); }
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target");
                }
                case TextInput text:
                {
                    var sent = 0;
                    var caps = CapsLockOff();
                    try
                    {
                        // The characters no key gives are lent spare ones before the first key goes out: for all of the text, or for as
                        // much of it as there are keys for, and then for the next part.
                        var runes = text.Text.EnumerateRunes().ToArray();
                        var keys = new Dictionary<System.Text.Rune, KeyPlan>();
                        foreach (var rune in runes) if (!keys.ContainsKey(rune)) keys[rune] = OnLayout(Keysym(rune));
                        var missing = keys.Where(k => k.Value.Code == 0).Select(k => k.Key).ToHashSet();
                        for (var (i, until) = (0, 0); i < runes.Length && !deadline.Expired; i++)
                        {
                            var rune = runes[i];
                            if (missing.Count > 0 && i == until) until = LendFor(runes, i, missing);
                            var key = missing.Contains(rune) ? Lent(Keysym(rune)) : keys[rune];
                            if (key.Code == 0) return Partial(route, sent, text.Text, $"no keycode for U+{rune.Value:X4}");
                            if (_lentNew) Settle();
                            Tap(key, TextGap);
                            if (rune.IsAscii && TypingRules.PauseAfter.Contains((char)rune.Value)) System.Threading.Thread.Sleep(KeyGap);
                            sent++;
                        }
                    }
                    finally { if (caps) LockCaps(true); KeepLent(); }
                    return sent == TextUnits.CodePoints(text.Text)
                        ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)")
                        : Partial(route, sent, text.Text, "deadline");
                }
                default:
                    return Outcome.Refused(RefusalCode.ActionUnsupported, route);
            }
        }
    }

    // ---------------------------------------------------------------- pointer

    private static uint Button(PointerButton b) => b switch
    {
        PointerButton.Left => 1, PointerButton.Middle => 2, PointerButton.Right => 3, PointerButton.Back => 8, _ => 9, // spec pointer.buttons keysym_button
    };

    private Outcome Pointer(InputRequest request, WindowId target, nuint window, string route, Effect allowed)
    {
        if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
        var points = request switch { ClickInput c => [c.Point], ScrollInput s => [s.Point], DragInput d => d.Path, HoverInput h => [h.Point], _ => (IReadOnlyList<ScreenPoint>)[] };
        var (mapped, refusal) = PointerPlan.Map(_ledger, points, route, w => w == target && X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out var b) ? b : null);
        if (refusal is not null) return refusal;
        X11Windows.TryPid(target, out var pid);
        if (PointerPlan.Covered(mapped!, route, p => X11Windows.Cover(_display, window, pid, p), (allowed & Effect.FocusSteal) == 0 ? null : () => { Xlib.XRaiseWindow(_display, window); Xlib.XSync(_display, 0); }) is { } covered) return covered;
        var at = mapped[0];
        var mods = new List<byte>();
        foreach (var m in PointerPlan.Held(request))
            if (NativeKeyCodes.X11Keysym(m) is { } ms && Xlib.XKeysymToKeycode(_display, ms) is var mc && mc != 0) mods.Add(mc);
            else return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no keycode for {m}");
        switch (request)
        {
            case ClickInput c:
            {
                if (c.Count is < 1 or > 3) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "click count is 1 to 3");
                Move(at);
                Hold(mods, true);
                for (var i = 0; i < c.Count; i++)
                {
                    Press(Button(c.Button), true);
                    System.Threading.Thread.Sleep(10); // spec timing.click_hold_ms
                    Press(Button(c.Button), false);
                    if (i + 1 < c.Count) System.Threading.Thread.Sleep(50); // press-to-press well under 300 ms (spec pointer.multi_click.linux_x11)
                }
                Hold(mods, false);
                return Delivered(route, $"clicked {c.Count}x at {at.X:0.#},{at.Y:0.#}");
            }
            case ScrollInput s:
            {
                if (Math.Abs(s.NotchesX) > PointerPlan.MaxNotches || Math.Abs(s.NotchesY) > PointerPlan.MaxNotches) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "1 to 50 notches");
                Move(at);
                Hold(mods, true);
                // One button click per notch (spec pointer.scroll.linux_x11): 4 up, 5 down, 6 left, 7 right.
                for (var i = 0; i < Math.Abs(s.NotchesY); i++) Click(s.NotchesY > 0 ? 5u : 4u);
                for (var i = 0; i < Math.Abs(s.NotchesX); i++) Click(s.NotchesX > 0 ? 7u : 6u);
                Hold(mods, false);
                return Delivered(route, $"scrolled {s.NotchesX},{s.NotchesY} notches at {at.X:0.#},{at.Y:0.#}");
            }
            case HoverInput:
                Move(at);
                return PointerPlan.Hovered(route, at);
            case DragInput d:
            {
                var path = PointerPlan.Interpolate(mapped, d.Duration, out var step);
                Move(path[0]);
                Hold(mods, true);
                Press(Button(d.Button), true);
                System.Threading.Thread.Sleep(PointerPlan.PickupMs);
                try { foreach (var p in path.Skip(1)) { Move(p); System.Threading.Thread.Sleep(step); } }
                finally
                {
                    System.Threading.Thread.Sleep(150); // spec pointer.drag.params.drop_dwell_ms, linux
                    Press(Button(d.Button), false);
                    Hold(mods, false); // after the release: an app reads there whether to copy or move
                }
                return Delivered(route, $"dragged through {mapped.Count} points in {path.Count - 1} steps");
            }
            default:
                return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        }
    }

    private void Move((double X, double Y) p)
    {
        Xlib.XTestFakeMotionEvent(_display, -1, (int)Math.Round(p.X), (int)Math.Round(p.Y), 0);
        Xlib.XSync(_display, 0);
        System.Threading.Thread.Sleep(KeyGap);
    }

    /// <summary>Presses the modifiers in order, or releases them in reverse.</summary>
    private void Hold(List<byte> modifiers, bool down)
    {
        for (var i = 0; i < modifiers.Count; i++) Key(modifiers[down ? i : modifiers.Count - 1 - i], down);
    }

    private void Press(uint button, bool down)
    {
        Xlib.XTestFakeButtonEvent(_display, button, down ? 1 : 0, 0);
        Xlib.XSync(_display, 0);
    }

    private void Click(uint button)
    {
        Press(button, true);
        Press(button, false);
        System.Threading.Thread.Sleep(KeyGap);
    }

    private static Outcome Delivered(string route, string what) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"{what}; pointer input has no generic proof: read the target");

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

    /// <summary>A key and what is held with it to emit a character.</summary>
    private readonly record struct KeyPlan(byte Code, bool Shift = false, bool Level3 = false);

    private const nuint ShiftKeysym = 0xffe1, Level3Keysym = 0xfe03; // XK_Shift_L, XK_ISO_Level3_Shift (AltGr)
    private const int RemapSettleMs = 35; // spec timing.non_ascii_char_ms_x11_keymap; at 20 ms characters have been lost

    /// <summary>
    /// The key that emits a keysym in the active layout, asked of the live keymap for the key alone, with Shift, with AltGr
    /// and with both. None for a character no key gives there (another layout's, a dead key's).
    /// </summary>
    private unsafe KeyPlan OnLayout(nuint sym)
    {
        int min, max;
        Xlib.XDisplayKeycodes(_display, &min, &max);
        var state = stackalloc byte[Xlib.XkbStateSize];
        var known = Xlib.XkbGetState(_display, Xlib.XkbUseCoreKbd, state) == 0;
        var held = known ? (uint)state[Xlib.XkbLockedModsOffset] & ~Xlib.LockMask | (uint)state[Xlib.XkbGroupOffset] << 13 : 0; // a core state: modifiers, then the group
        var altGr = Xlib.XKeysymToKeycode(_display, Level3Keysym) != 0 ? Xlib.XkbKeysymToModifiers(_display, Level3Keysym) : 0;
        foreach (var level3 in altGr != 0 ? new[] { false, true } : [false])
            foreach (var shift in new[] { false, true })
                for (var c = min; c <= max; c++)
                {
                    uint consumed;
                    nuint got;
                    if (Xlib.XkbLookupKeySym(_display, (byte)c, held | (shift ? Xlib.ShiftMask : 0) | (level3 ? altGr : 0), &consumed, &got) != 0 && got == sym)
                        return new((byte)c, shift, level3);
                }
        return default;
    }

    /// <summary>A spare key that stands for a character now, or for two: alone and with Shift.</summary>
    private sealed class LentKey(byte code, nuint plain, nuint shifted)
    {
        public byte Code => code;
        public nuint Plain => plain;
        /// <summary>When the app can be taken to have read its last use.</summary>
        public long ReadBy { get; set; }
        public bool Has(nuint sym) => plain == sym || shifted == sym;
    }

    // An app looks up what a key means when it gets to it, which can be long after the key was sent, and nothing says when: lent
    // keys are taken back some time after their last use, in the background, and change hands only once the app had time for it.
    private readonly List<LentKey> _lent = [];
    private bool _lentNew;
    private long _readBy;
    private Timer? _takeBack;

    /// <summary>The spare key lent to a character.</summary>
    private KeyPlan Lent(nuint sym)
    {
        if (_lent.Find(l => l.Has(sym)) is not { } key) return default;
        return new(key.Code, Shift: key.Plain != sym);
    }

    /// <summary>
    /// Lends spare keys to the characters of a text from a place on, as far as they reach. The end of that part.
    /// </summary>
    private int LendFor(System.Text.Rune[] runes, int from, HashSet<System.Text.Rune> missing)
    {
        foreach (var gone in _lent.Where(l => !Stands(l)).ToList()) _lent.Remove(gone);
        var room = _lent.Count + Spare().Count;
        // One character a key while that is enough: with two, Shift goes up and down between letters.
        var pairs = missing.Count > room;
        var (kept, wanted, end) = (new HashSet<LentKey>(), new List<nuint>(), from);
        for (; end < runes.Length; end++)
        {
            if (!missing.Contains(runes[end])) continue;
            var sym = Keysym(runes[end]);
            if (wanted.Contains(sym)) continue;
            var had = _lent.Find(l => l.Has(sym));
            if (had is not null && kept.Contains(had)) continue;
            var more = had is null ? wanted.Count + 1 : wanted.Count;
            if (kept.Count + (had is null ? 0 : 1) + (pairs ? (more + 1) / 2 : more) > room) break;
            if (had is null) wanted.Add(sym); else kept.Add(had);
        }
        LendAll(wanted, pairs, kept);
        return Math.Max(end, from + 1);
    }

    private void LendAll(IReadOnlyList<nuint> syms, bool pairs, HashSet<LentKey>? kept = null)
    {
        if (syms.Count == 0) return;
        var groups = syms.Where(s => !_lent.Any(l => l.Has(s) && Stands(l))).Chunk(pairs ? 2 : 1).ToList();
        var free = new Queue<byte>(Spare());
        // Too few: the ones whose last use is longest ago change hands.
        var recycled = _lent.Where(l => kept?.Contains(l) != true).OrderBy(l => l.ReadBy).Take(Math.Max(0, groups.Count - free.Count)).ToList();
        if (recycled.Count > 0 && recycled[^1].ReadBy + RemapSettleMs - System.Environment.TickCount64 is > 0 and var wait) System.Threading.Thread.Sleep((int)wait);
        foreach (var key in recycled) { _lent.Remove(key); free.Enqueue(key.Code); }
        foreach (var group in groups)
        {
            if (!free.TryDequeue(out var code)) return;
            Map(code, group[0], group[^1]);
            _lent.Add(new(code, group[0], group[^1]));
            _lentNew = true;
        }
        Xlib.XSync(_display, 0);
    }

    /// <summary>The keys that stand for nothing.</summary>
    private unsafe List<byte> Spare()
    {
        int min, max, per;
        Xlib.XDisplayKeycodes(_display, &min, &max);
        var map = Xlib.XGetKeyboardMapping(_display, (byte)min, max - min + 1, &per);
        var spare = new List<byte>();
        if (map == null) return spare;
        for (var c = max; c >= min; c--)
            if (!new ReadOnlySpan<nuint>(map + (c - min) * per, per).ContainsAnyExcept((nuint)0)) spare.Add((byte)c);
        Xlib.XFree(map);
        return spare;
    }

    private unsafe void Map(byte code, nuint plain, nuint shifted)
    {
        var syms = stackalloc nuint[2] { plain, shifted };
        Xlib.XChangeKeyboardMapping(_display, code, 2, syms, 1);
    }

    /// <summary>Whether a lent key still has its characters: a change of the layout sets every key anew.</summary>
    private unsafe bool Stands(LentKey key)
    {
        int per;
        var map = Xlib.XGetKeyboardMapping(_display, key.Code, 1, &per);
        if (map == null) return false;
        var stands = per > 0 && map[0] == key.Plain;
        Xlib.XFree(map);
        return stands;
    }

    /// <summary>Lets clients see the MappingNotify before the key.</summary>
    private void Settle()
    {
        System.Threading.Thread.Sleep(RemapSettleMs);
        _lentNew = false;
    }

    /// <summary>After input: the lent keys are taken back once they were not used for a while.</summary>
    private void KeepLent()
    {
        if (_lent.Count > 0) (_takeBack ??= new Timer(_ => TakeBack())).Change(TypingRules.LendMs, Timeout.Infinite);
    }

    private void TakeBack()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var key in _lent) if (Stands(key)) Map(key.Code, 0, 0);
            Xlib.XSync(_display, 0);
            _lent.Clear();
        }
    }

    /// <summary>Turns Caps Lock off while text is typed; true when it was on and is to be turned on again.</summary>
    private unsafe bool CapsLockOff()
    {
        var state = stackalloc byte[Xlib.XkbStateSize];
        if (Xlib.XkbGetState(_display, Xlib.XkbUseCoreKbd, state) != 0 || (state[Xlib.XkbLockedModsOffset] & Xlib.LockMask) == 0) return false;
        LockCaps(false);
        return true;
    }

    private void LockCaps(bool on)
    {
        Xlib.XkbLockModifiers(_display, Xlib.XkbUseCoreKbd, Xlib.LockMask, on ? Xlib.LockMask : 0);
        Xlib.XSync(_display, 0);
    }

    private void Tap(KeyPlan key, TimeSpan? pause = null)
    {
        var held = new List<byte>();
        if (key.Shift) held.Add(Xlib.XKeysymToKeycode(_display, ShiftKeysym));
        if (key.Level3) held.Add(Xlib.XKeysymToKeycode(_display, Level3Keysym));
        foreach (var code in held) Key(code, true, pause);
        _readBy = Math.Max(_readBy, System.Environment.TickCount64) + TypingRules.PerCharMs;
        if (_lent.Find(l => l.Code == key.Code) is { } lent) lent.ReadBy = _readBy;
        Key(key.Code, true, pause);
        Key(key.Code, false, pause);
        for (var i = held.Count - 1; i >= 0; i--) Key(held[i], false, pause);
    }

    private void Key(byte code, bool down, TimeSpan? pause = null)
    {
        Xlib.XTestFakeKeyEvent(_display, code, down ? 1 : 0, 0);
        Xlib.XSync(_display, 0);
        if ((pause ?? KeyGap) is { Ticks: > 0 } gap) System.Threading.Thread.Sleep(gap);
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

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            TakeBack();
            _disposed = true;
            _takeBack?.Dispose();
            Xlib.XCloseDisplay(_display);
        }
        return ValueTask.CompletedTask;
    }
}
