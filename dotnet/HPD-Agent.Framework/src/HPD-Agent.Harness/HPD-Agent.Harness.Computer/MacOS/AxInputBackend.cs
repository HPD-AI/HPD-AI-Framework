using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Physical keyboard and text input on macOS through CGEvent (spec routes <c>mac_cgevent_hid</c>,
/// <c>mac_cgevent_unicode_pid</c>), chosen from the generated ladders by <see cref="InputPlanner"/>. Keys go to
/// the HID tap (the session's own tap when the session is not on the console) and need the target application frontmost (made so through AXFrontmost only when focus_steal is
/// allowed); text is a Unicode string posted to the target process, which must have a focused element.
/// Both need the Accessibility permission. Pointer points are mapped through the <see cref="CaptureLedger"/> of the
/// capture they name, in global points (spec coordinates.spaces.desktop_points).
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class AxInputBackend : IInputBackend
{
    private const string Platform = "macos";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { InputRouteIds.MacCgeventHid, InputRouteIds.MacCgeventUnicodePid, InputRouteIds.MacCgeventPid };
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(8); // spec timing.key_gap_ms
    private const int ChunkUnits = 64; // spec text.rules
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CaptureLedger? _ledger;

    /// <param name="ledger">The capture backend's ledger; without it pointer input is refused.</param>
    public AxInputBackend(CaptureLedger? ledger = null) => _ledger = ledger;

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } =
        AX.AXIsProcessTrusted() != 0 ? InputRouteCatalog.All.Where(r => Implemented.Contains(r.Id)).ToList() : [];

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = InputPlanner.KindOf(request);
        if (AvailableRoutes.Count == 0) return Outcome.Refused(RefusalCode.PermissionMissing, $"{Platform}.{kind.ToString().ToLowerInvariant()}");
        var where = $"{Platform}.{kind.ToString().ToLowerInvariant()}";
        request = InputPlanner.Resolved("macos", request);
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("macos", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, where);
        if (target is null || !TryPid(target.Value, out var pid)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, where, "needs an AX window id");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await InputPlanner.RunAsync(Platform, kind, allowed, AvailableRoutes, async r =>
            {
                switch (r.Id)
                {
                    case InputRouteIds.MacCgeventHid:
                        if (await NotFrontmostAsync(pid, target.Value, allowed, cancellationToken).ConfigureAwait(false) is { } behind)
                            return Outcome.Refused(RefusalCode.ForegroundUnavailable, r.Id, behind);
                        return request is KeyChordInput k
                            ? await ChordAsync(k, r.Id, cancellationToken).ConfigureAwait(false)
                            : await PointerAsync(request, target.Value, allowed, r.Id, cancellationToken).ConfigureAwait(false);
                    case InputRouteIds.MacCgeventPid:
                    {
                        // Keys only: AppKit ignores public post-to-pid clicks (spec mac_cgevent_pid notes, live run).
                        if (request is not KeyChordInput key) return InputPlanner.Skip("AppKit ignores clicks posted to a process");
                        // The exact window must be the app's key window, or a key can land in a sibling (spec mac_cgevent_pid).
                        if (!IsKeyWindow(target.Value)) return InputPlanner.Skip("the target is not the app's key window");
                        return await ChordAsync(key, r.Id, cancellationToken, pid).ConfigureAwait(false);
                    }
                    default: // mac_cgevent_unicode_pid
                        if (WhyNoFocus(pid, target.Value) is { } why) return Outcome.Refused(RefusalCode.FocusUnproven, r.Id, why);
                        return await TextAsync(pid, ((TextInput)request).Text, r.Id, deadline, cancellationToken).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Whether the window is the app's focused (key) window.</summary>
    private static bool IsKeyWindow(WindowId id)
    {
        if (!AxBackend.TryDecodeWindow(id, out var pid, out _, out _)) return false;
        var w = AxBackend.WindowAt(id);
        if (!w.IsKnown) return false;
        using var window = w.Value!;
        using var app = AxBackend.App(pid);
        var focused = AxCall.Copy(app.Ptr, "AXFocusedWindow");
        if (!focused.IsKnown) return false;
        using var f = focused.Value!;
        return CF.CFEqual(f.Ptr, window.Ptr) != 0;
    }

    // ---------------------------------------------------------------- pointer

    /// <summary>
    /// Brings the pointer to a point by a movement AppKit sees: beside it, then to it (spec timing.pointer_arrive_ms). A move
    /// to where the pointer already is counts as none, and the press after it is tested against stale tracking and lost.
    /// </summary>
    private static async Task ArriveAsync((double X, double Y) at, uint button, ulong flags, int? pid, uint window, CancellationToken ct)
    {
        MouseEvent(CG.MouseMoved, (at.X >= 3 ? at.X - 3 : at.X + 3, at.Y), button, 0, flags, pid, window);
        await Task.Delay(15, ct).ConfigureAwait(false);
        MouseEvent(CG.MouseMoved, at, button, 0, flags, pid, window);
        await Task.Delay(15, ct).ConfigureAwait(false);
    }

    private static void Raise(WindowId target)
    {
        if (AxBackend.WindowAt(target) is not { IsKnown: true } found) return;
        using var window = found.Value!;
        AX.AXUIElementPerformAction(window.Ptr, CF.Str("AXRaise"));
    }

    /// <summary>
    /// What takes the pointer at a global point instead of the window, as the system's own hit test says it. Null for the
    /// window, for what its app shows outside its windows (a menu, a sheet), and when the test does not answer.
    /// </summary>
    private static unsafe string? Cover(WindowId target, (double X, double Y) at)
    {
        if (!TryPid(target, out var pid)) return null;
        using var system = CFRef.Own(AX.AXUIElementCreateSystemWide());
        AX.AXUIElementSetMessagingTimeout(system.Ptr, AxCall.MessagingTimeoutSeconds);
        nint hit;
        if (AX.AXUIElementCopyElementAtPosition(system.Ptr, (float)at.X, (float)at.Y, &hit) != AXError.Success || hit == 0) return null;
        // What another process draws in a window (a page) is an element of that process: its window, else its outermost holder, says whose it is.
        var top = CFRef.Own(hit);
        try
        {
            if (AxCall.Copy(top.Ptr, "AXWindow") is { IsKnown: true } holder) { top.Dispose(); top = holder.Value!; }
            else
                for (var up = 0; up < 60 && AxCall.Copy(top.Ptr, "AXParent") is { IsKnown: true } parent; up++) { top.Dispose(); top = parent.Value!; }
            var asked = AxBackend.WindowAt(target);
            if (!asked.IsKnown) return null;
            using var window = asked.Value!;
            int owner;
            if (CF.CFEqual(top.Ptr, window.Ptr) != 0 || AX.AXUIElementGetPid(top.Ptr, &owner) != AXError.Success) return null;
            using var app = AxBackend.App(owner);
            if (owner != pid) return AxCall.CopyText(app.Ptr, "AXTitle") is { IsKnown: true, Value.Length: > 0 } name ? $"the app {name.Value}" : "another app";
            if (AxBackend.Windows(app) is not { IsKnown: true } windows) return null;
            var other = windows.Value!.Exists(w => CF.CFEqual(w.Ptr, top.Ptr) != 0);
            foreach (var w in windows.Value) w.Dispose();
            return !other ? null : AxCall.CopyText(top.Ptr, "AXTitle") is { IsKnown: true, Value.Length: > 0 } title ? $"the window \"{title.Value}\"" : "another window of the app";
        }
        finally { top.Dispose(); }
    }

    private async Task<Outcome> PointerAsync(InputRequest request, WindowId target, Effect allowed, string route, CancellationToken ct, int? pid = null, uint window = 0)
    {
        if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
        var points = request switch { ClickInput c => [c.Point], ScrollInput s => [s.Point], DragInput d => d.Path, HoverInput h => [h.Point], _ => (IReadOnlyList<ScreenPoint>)[] };
        var (mapped, refusal) = PointerPlan.Map(_ledger, points, route, WindowFrame);
        if (refusal is not null) return refusal;
        if (PointerPlan.Covered(mapped!, route, p => Cover(target, p), (allowed & Effect.FocusSteal) == 0 ? null : () => Raise(target)) is { } covered) return covered;
        var at = mapped[0];
        var flags = PointerPlan.Held(request).Aggregate(0UL, (f, m) => f | FlagOf(m));
        switch (request)
        {
            case ClickInput c:
            {
                if (c.Count is < 1 or > 3) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "click count is 1 to 3");
                if (c.Button is PointerButton.Back or PointerButton.Forward) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "macOS has no back/forward buttons (spec pointer.buttons)");
                var (down, up, button) = Buttons(c.Button);
                await ArriveAsync(at, button, flags, pid, window, ct).ConfigureAwait(false);
                for (var i = 1; i <= c.Count; i++)
                {
                    MouseEvent(down, at, button, i, flags, pid, window); // click state 1..N on each pair (spec pointer.multi_click.macos)
                    await Task.Delay(28, ct).ConfigureAwait(false); // spec timing.click_hold_ms
                    MouseEvent(up, at, button, i, flags, pid, window);
                    if (i < c.Count) await Task.Delay(80, ct).ConfigureAwait(false); // spec timing.multi_click_gap_ms
                }
                return Delivered(route, $"clicked {c.Count}x at {at.X:0.#},{at.Y:0.#}");
            }
            case ScrollInput s:
            {
                if (Math.Abs(s.NotchesX) > PointerPlan.MaxNotches || Math.Abs(s.NotchesY) > PointerPlan.MaxNotches) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "1 to 50 notches");
                await ArriveAsync(at, CG.ButtonLeft, flags, pid, window, ct).ConfigureAwait(false);
                // Line units, one per notch; positive wheel1 scrolls up (spec pointer.scroll.macos, unproven: measure per app).
                using var ev = CFRef.Own(CG.CGEventCreateScrollWheelEvent2(0, CG.ScrollUnitLine, 2, -s.NotchesY, -s.NotchesX, 0));
                if (!ev.IsInvalid) { CG.CGEventSetFlags(ev.Ptr, flags); Post(ev.Ptr, pid); } // always, also when there are none: an inherited shift turns the wheel sideways
                return Delivered(route, $"scrolled {s.NotchesX},{s.NotchesY} notches at {at.X:0.#},{at.Y:0.#}");
            }
            case HoverInput:
                await ArriveAsync(at, CG.ButtonLeft, flags, pid, window, ct).ConfigureAwait(false);
                return PointerPlan.Hovered(route, at);
            case DragInput d:
            {
                if (d.Button is PointerButton.Back or PointerButton.Forward) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "macOS has no back/forward buttons");
                var path = PointerPlan.Interpolate(mapped, d.Duration, out var step);
                var (down, up, button) = Buttons(d.Button);
                var dragged = d.Button switch { PointerButton.Left => CG.LeftDragged, PointerButton.Right => CG.RightDragged, _ => CG.OtherDragged };
                await ArriveAsync(path[0], button, flags, pid, window, ct).ConfigureAwait(false);
                MouseEvent(down, path[0], button, 1, flags, pid, window);
                try
                {
                    await Task.Delay(PointerPlan.PickupMs, ct).ConfigureAwait(false);
                    foreach (var p in path.Skip(1)) { MouseEvent(dragged, p, button, 1, flags, pid, window); await Task.Delay(step, ct).ConfigureAwait(false); }
                    await Task.Delay(500, ct).ConfigureAwait(false); // spec pointer.drag.params.drop_dwell_ms
                }
                finally { MouseEvent(up, path[^1], button, 1, flags, pid, window); }
                return Delivered(route, $"dragged through {mapped.Count} points in {path.Count - 1} steps");
            }
            default:
                return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        }
    }

    private static (uint Down, uint Up, uint Button) Buttons(PointerButton b) => b switch
    {
        PointerButton.Right => (CG.RightDown, CG.RightUp, CG.ButtonRight),
        PointerButton.Middle => (CG.OtherDown, CG.OtherUp, CG.ButtonCenter),
        _ => (CG.LeftDown, CG.LeftUp, CG.ButtonLeft),
    };

    /// <summary>
    /// One mouse event, to the HID tap, or to a process with the window under the pointer named (CGEventField 91/92,
    /// kCGMouseEventWindowUnderMousePointer[ThatCanHandleThisEvent]) so AppKit routes it without the app in front.
    /// </summary>
    private static void MouseEvent(uint type, (double X, double Y) at, uint button, int clickState, ulong flags, int? pid = null, uint window = 0)
    {
        using var ev = CFRef.Own(CG.CGEventCreateMouseEvent(0, type, new CGPoint { X = at.X, Y = at.Y }, button));
        if (ev.IsInvalid) return;
        if (clickState > 0) CG.CGEventSetIntegerValueField(ev.Ptr, CG.MouseEventClickState, clickState);
        if (window != 0)
        {
            CG.CGEventSetIntegerValueField(ev.Ptr, 91, window);
            CG.CGEventSetIntegerValueField(ev.Ptr, 92, window);
        }
        // Always, also when there are none: a new event starts with the modifiers held now, from the keyboard and every other
        // event source (Apple, CGEnableEventStateCombining), and a click that inherits control is a right click.
        CG.CGEventSetFlags(ev.Ptr, flags);
        Post(ev.Ptr, pid);
    }

    private static void Post(nint ev, int? pid)
    {
        if (pid is { } p) CG.CGEventPostToPid(p, ev);
        else CG.CGEventPost(Tap, ev);
    }

    /// <summary>
    /// Where untargeted events go. The HID tap feeds the console session, the screen in front of the user, whichever
    /// session posts; so a process in a session that is not on the console (a second user logged in behind the
    /// console user) posts to its own session's stream instead, and its input never reaches the user's screen.
    /// </summary>
    private static readonly uint Tap = OnConsole() == false ? CG.SessionEventTap : CG.HidEventTap;

    /// <summary>Whether this process's GUI session is the one on the console (kCGSSessionOnConsoleKey); null when unknown.</summary>
    public static bool? OnConsole()
    {
        using var session = CFRef.Own(CG.CGSessionCopyCurrentDictionary());
        if (session.IsInvalid) return null;
        var value = CF.CFDictionaryGetValue(session.Ptr, CF.Str("kCGSSessionOnConsoleKey"));
        return value == 0 || CF.CFGetTypeID(value) != CF.CFBooleanGetTypeID() ? null : CF.CFBooleanGetValue(value) != 0;
    }

    /// <summary>The AX window's frame now (for the layout check against the capture).</summary>
    private static Rect? WindowFrame(WindowId id) => AxCaptureBackend.Frame(id);

    private static Outcome Delivered(string route, string what) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"{what}; pointer input has no generic proof: read the target or capture again");

    private static async Task<Outcome> ChordAsync(KeyChordInput chord, string route, CancellationToken ct, int? pid = null)
    {
        ulong flags = 0;
        var mods = new List<ushort>();
        var modifiers = chord.Modifiers.ToList();
        foreach (var m in modifiers)
        {
            if (NativeKeyCodes.MacVirtualKey(m) is not { } vk) return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no key code for {m}");
            mods.Add(vk);
            flags |= FlagOf(m);
        }
        if (NativeKeyCodes.MacVirtualKey(chord.Key) is not { } key) return Outcome.Refused(RefusalCode.UnsupportedKey, route);
        // The code is a place on a US keyboard; a shortcut is the character the key there types on the layout in use.
        if (MacKeyboardLayout.KeyFor(chord.Key, command: (flags & CG.FlagCommand) != 0) is { } live)
        {
            key = live.Code;
            if (live.Shift && (flags & CG.FlagShift) == 0) { modifiers.Add(Modifier.Shift); mods.Add(NativeKeyCodes.MacVirtualKey(Modifier.Shift)!.Value); flags |= CG.FlagShift; }
        }
        var held = 0UL;
        foreach (var (vk, i) in mods.Select((v, i) => (v, i)))
        {
            held |= FlagOf(modifiers[i]);
            Key(vk, true, held, pid);
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        }
        for (var i = 0; i < chord.Taps; i++)
        {
            if (i > 0) await Task.Delay(KeyGap, ct).ConfigureAwait(false);
            Key(key, true, flags, pid);
            await Task.Delay(KeyGap, CancellationToken.None).ConfigureAwait(false);
            Key(key, false, flags, pid);
        }
        for (var i = mods.Count - 1; i >= 0; i--)
        {
            held &= ~FlagOf(modifiers[i]);
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
            Key(mods[i], false, held, pid);
        }
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target");
    }

    private static ulong FlagOf(Modifier m) => m switch
    {
        Modifier.Shift or Modifier.LeftShift or Modifier.RightShift => CG.FlagShift,
        Modifier.Ctrl or Modifier.LeftCtrl or Modifier.RightCtrl => CG.FlagControl,
        Modifier.Alt or Modifier.LeftAlt or Modifier.RightAlt => CG.FlagAlternate,
        Modifier.Fn => CG.FlagSecondaryFn,
        _ => CG.FlagCommand,
    };

    private static void Key(ushort vk, bool down, ulong flags, int? pid)
    {
        using var ev = CFRef.Own(CG.CGEventCreateKeyboardEvent(0, vk, down ? (byte)1 : (byte)0));
        if (ev.IsInvalid) return;
        CG.CGEventSetFlags(ev.Ptr, flags);
        Post(ev.Ptr, pid);
    }

    /// <summary>
    /// Unicode text in chunks on grapheme-cluster boundaries (spec text.rules), each a key down/up carrying the string. Short
    /// text goes a character at a time: a page takes several at once as finished text and sees no keys.
    /// </summary>
    private static async Task<Outcome> TextAsync(int pid, string text, string route, Deadline deadline, CancellationToken ct)
    {
        var chunks = new List<string>();
        var most = text.Length <= ChunkUnits ? 1 : ChunkUnits;
        var e = StringInfo.GetTextElementEnumerator(text);
        var current = new System.Text.StringBuilder();
        while (e.MoveNext())
        {
            var g = e.GetTextElement();
            if (current.Length > 0 && current.Length + g.Length > most) { chunks.Add(current.ToString()); current.Clear(); }
            current.Append(g);
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        var sent = 0;
        foreach (var chunk in chunks)
        {
            if (deadline.Expired)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"{TextUnits.CodePoints(text[..sent])} of {TextUnits.CodePoints(text)} code points sent (deadline)");
            PostString(pid, chunk, true);
            PostString(pid, chunk, false);
            sent += chunk.Length;
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        }
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)");
    }

    private static unsafe void PostString(int pid, string s, bool down)
    {
        using var ev = CFRef.Own(CG.CGEventCreateKeyboardEvent(0, 0, down ? (byte)1 : (byte)0));
        if (ev.IsInvalid) return;
        fixed (char* p = s) CG.CGEventKeyboardSetUnicodeString(ev.Ptr, (nuint)s.Length, p);
        CG.CGEventPostToPid(pid, ev.Ptr);
    }

    /// <summary>The process of the focused application, or null with what the system answered.</summary>
    private static unsafe (int? Pid, string? Why) FrontmostPid()
    {
        using var system = CFRef.Own(AX.AXUIElementCreateSystemWide());
        var app = AxCall.Copy(system.Ptr, "AXFocusedApplication");
        if (!app.IsKnown) return (null, app.Reason);
        using var a = app.Value!;
        int pid;
        return AX.AXUIElementGetPid(a.Ptr, &pid) == AXError.Success ? (pid, null) : (null, "its process is unreadable");
    }

    /// <summary>Null once the app is frontmost, brought there when that is allowed; else why it is not.</summary>
    private static async Task<string?> NotFrontmostAsync(int pid, WindowId target, Effect allowed, CancellationToken ct)
    {
        using var app = CFRef.Own(AX.AXUIElementCreateApplication(pid));
        // The app's own word counts only where the system names none: a panel of an app in the background can leave it without.
        bool Is((int? Pid, string? Why) f) => f.Pid is { } p ? p == pid : AxCall.CopyText(app.Ptr, "AXFrontmost") is { IsKnown: true, Value: "true" };
        var front = FrontmostPid();
        if (Is(front)) return null;
        if ((allowed & Effect.FocusSteal) == 0) return "the app is not frontmost; focus_steal is not allowed";
        Raise(target);
        var set = AX.AXUIElementSetAttributeValue(app.Ptr, CF.Str("AXFrontmost"), CF.True);
        // spec timing.foreground_activation_ms total 750, polled every 25.
        for (var i = 0; i < 30; i++)
        {
            if (Is(front = FrontmostPid())) return null;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        if (Is(front = FrontmostPid())) return null;
        var who = "the system names no app in front" + (front.Why is { } why ? $" ({why})" : "");
        if (front.Pid is { } other)
        {
            using var its = AxBackend.App(other);
            who = $"{(AxCall.CopyText(its.Ptr, "AXTitle") is { IsKnown: true, Value.Length: > 0 } name ? name.Value : $"process {other}")} stayed in front";
        }
        return $"the app did not come to the front: {who}{(set == AXError.Success ? "" : $"; asking it answered {set}")}";
    }

    /// <summary>Why text posted to the app would not land in the window: nothing in the app has the keyboard, or another of its windows does.</summary>
    private static string? WhyNoFocus(int pid, WindowId target)
    {
        using var app = AxBackend.App(pid);
        var focused = AxCall.Copy(app.Ptr, "AXFocusedUIElement");
        if (!focused.IsKnown) return "the app has no focused element";
        using var element = focused.Value!;
        var holder = AxCall.Copy(element.Ptr, "AXWindow");
        if (!holder.IsKnown) return null;
        using var has = holder.Value!;
        var asked = AxBackend.WindowAt(target);
        if (!asked.IsKnown) return "the window is gone";
        using var window = asked.Value!;
        if (CF.CFEqual(has.Ptr, window.Ptr) != 0) return null;
        // A sheet is no window of the app's own list: only a window that is in it is another one.
        var windows = AxBackend.Windows(app);
        if (!windows.IsKnown) return null;
        var other = windows.Value!.Exists(w => CF.CFEqual(w.Ptr, has.Ptr) != 0);
        foreach (var w in windows.Value) w.Dispose();
        return other ? "another window of the app has its keyboard" : null;
    }

    /// <summary>Text goes to the element the app says has its keyboard, also while the app is behind.</summary>
    public async ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!TryPid(field.Window, out var pid)) return Evidence<bool>.Unknown("not an AX window id");
        return await AxCall.Run(() =>
        {
            using var wanted = AxElements.Find(field.NativeId);
            if (wanted is null) return Evidence<bool>.Unknown("the element was not seen by this helper");
            using var app = AxBackend.App(pid);
            var focused = AxCall.Copy(app.Ptr, "AXFocusedUIElement");
            if (!focused.IsKnown) return Evidence<bool>.Unknown("the app has no focused element");
            using var element = focused.Value!;
            return Evidence<bool>.Known(Under(element, wanted) || Under(wanted, element));
        }, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="element"/> is <paramref name="holder"/> or something in it.</summary>
    private static bool Under(CFRef element, CFRef holder)
    {
        var at = CFRef.Retain(element.Ptr);
        try
        {
            for (var up = 0; up < 60; up++)
            {
                if (CF.CFEqual(at.Ptr, holder.Ptr) != 0) return true;
                if (AxCall.Copy(at.Ptr, "AXParent") is not { IsKnown: true } parent) return false;
                at.Dispose();
                at = parent.Value!;
            }
            return false;
        }
        finally { at.Dispose(); }
    }

    private static bool TryPid(WindowId id, out int pid) => AxBackend.TryDecodeWindow(id, out pid, out _, out _);

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
