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
public sealed class Win32InputBackend : IInputBackend
{
    private const string Platform = "windows";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { "win_sendinput", "win_sendinput_unicode" };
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
        var plan = InputPlanner.Choose(Platform, kind, allowed, AvailableRoutes);
        if (!plan.Chosen) return Outcome.Refused(plan.Refusal!.Value, $"{Platform}.{kind.ToString().ToLowerInvariant()}", plan.Detail);
        var route = plan.Route!.Id;
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("windows", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, route);
        if (target is null || !TryHwnd(target.Value, out var pid, out var hwnd)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "a global route needs a UIA window id");
        if (Integrity(pid) is var theirs && theirs < 0) return Outcome.Refused(RefusalCode.UipiBlocked, route, "the target's integrity level cannot be read");
        if (theirs > Integrity(Environment.ProcessId)) return Outcome.Refused(RefusalCode.UipiBlocked, route);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await ForegroundAsync(hwnd, allowed, deadline, cancellationToken).ConfigureAwait(false))
                return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, (allowed & Effect.FocusSteal) == 0 ? "the target is not foreground; focus_steal is not allowed" : "the window did not come to the foreground");
            return request switch
            {
                ClickInput or ScrollInput or DragInput => await PointerAsync(request, route, cancellationToken).ConfigureAwait(false),
                KeyChordInput c => await ChordAsync(c, route, cancellationToken).ConfigureAwait(false),
                TextInput t => await TextAsync(t.Text, route, deadline, cancellationToken).ConfigureAwait(false),
                _ => Outcome.Refused(RefusalCode.ActionUnsupported, route),
            };
        }
        finally { _gate.Release(); }
    }

    // ---------------------------------------------------------------- pointer

    private async Task<Outcome> PointerAsync(InputRequest request, string route, CancellationToken ct)
    {
        if (_ledger is null) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "no capture ledger: pointer input needs the capture it was planned on");
        var points = request switch { ClickInput c => [c.Point], ScrollInput s => [s.Point], DragInput d => d.Path, _ => (IReadOnlyList<ScreenPoint>)[] };
        var (mapped, refusal) = PointerPlan.Map(_ledger, points, route, w => TryHwnd(w, out _, out var h) && PInvoke.GetWindowRect(new HWND(h), out var r) ? new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top) : null);
        if (refusal is not null) return refusal;
        var at = mapped![0];
        switch (request)
        {
            case ClickInput c:
            {
                if (c.Count is < 1 or > 3) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "click count is 1 to 3");
                var mods = new List<(ushort Vk, bool Ext)>();
                foreach (var m in c.Modifiers ?? [])
                    if (NativeKeyCodes.WindowsVirtualKey(m) is { } vk) mods.Add((vk, NativeKeyCodes.WindowsExtended(m)));
                    else return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no virtual key for {m}");
                Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                foreach (var (vk, e) in mods) Key(vk, e, down: true);
                var (down, up, data) = Buttons(c.Button);
                for (var i = 0; i < c.Count; i++)
                {
                    Mouse(at, down, data);
                    await Task.Delay(10, ct).ConfigureAwait(false); // spec timing.click_hold_ms
                    Mouse(at, up, data);
                    if (i + 1 < c.Count) await Task.Delay(20, ct).ConfigureAwait(false); // spec timing.multi_click_gap_ms
                }
                for (var i = mods.Count - 1; i >= 0; i--) Key(mods[i].Vk, mods[i].Ext, down: false);
                return Delivered(route, $"clicked {c.Count}x at {at.X:0.#},{at.Y:0.#}");
            }
            case ScrollInput s:
            {
                if (Math.Abs(s.NotchesX) > PointerPlan.MaxNotches || Math.Abs(s.NotchesY) > PointerPlan.MaxNotches) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "1 to 50 notches");
                Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                // WHEEL_DELTA 120 per notch (spec pointer.scroll.windows); a positive wheel scrolls up, so down is negative.
                if (s.NotchesY != 0) Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_WHEEL, unchecked((uint)(-s.NotchesY * 120)));
                if (s.NotchesX != 0) Mouse(at, MOUSE_EVENT_FLAGS.MOUSEEVENTF_HWHEEL, unchecked((uint)(s.NotchesX * 120)));
                return Delivered(route, $"scrolled {s.NotchesX},{s.NotchesY} notches at {at.X:0.#},{at.Y:0.#}");
            }
            case DragInput d:
            {
                var path = PointerPlan.Interpolate(mapped, d.Duration, out var step);
                var (down, up, data) = Buttons(d.Button);
                Mouse(path[0], MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                Mouse(path[0], down, data);
                try
                {
                    await Task.Delay(PointerPlan.PickupMs, ct).ConfigureAwait(false);
                    foreach (var p in path.Skip(1)) { Mouse(p, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE); await Task.Delay(step, ct).ConfigureAwait(false); }
                    await Task.Delay(500, ct).ConfigureAwait(false); // spec pointer.drag.params.drop_dwell_ms
                }
                finally { Mouse(path[^1], up, data); }
                return Delivered(route, $"dragged through {mapped.Count} points in {path.Count - 1} steps");
            }
            default:
                return Outcome.Refused(RefusalCode.ActionUnsupported, route);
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
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"{what}; pointer input has no generic proof: read the target or capture again");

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
        sent += Key(key, ext, down: true);
        await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        sent += Key(key, ext, down: false);
        for (var i = mods.Count - 1; i >= 0; i--) { await Task.Delay(KeyGap, ct).ConfigureAwait(false); sent += Key(mods[i].Vk, mods[i].Ext, down: false); }
        var expected = 2 + 2 * mods.Count;
        return sent == expected
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target")
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], Hint: $"SendInput accepted {sent} of {expected} events (blocked by another input source?)");
    }

    private static async Task<Outcome> TextAsync(string text, string route, Deadline deadline, CancellationToken ct)
    {
        // KEYEVENTF_UNICODE carries one UTF-16 unit; a surrogate pair is two down/up events (spec text.per_os.windows).
        var units = 0;
        var buf = new char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            if (deadline.Expired) break;
            var n = rune.EncodeToUtf16(buf);
            for (var i = 0; i < n; i++)
            {
                if (Unicode(buf[i], down: true) + Unicode(buf[i], down: false) != 2)
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"SendInput stopped after {TextUnits.CodePoints(text[..units])} code points");
            }
            units += n;
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        }
        return units == text.Length
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)")
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, "deadline");
    }

    private static unsafe int Key(ushort vk, bool extended, bool down)
    {
        var flags = (extended ? KEYBD_EVENT_FLAGS.KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP);
        var input = new INPUT { type = INPUT_TYPE.INPUT_KEYBOARD };
        input.Anonymous.ki = new KEYBDINPUT { wVk = (VIRTUAL_KEY)vk, dwFlags = flags };
        return (int)PInvoke.SendInput(1, &input, sizeof(INPUT));
    }

    private static unsafe int Unicode(char unit, bool down)
    {
        var input = new INPUT { type = INPUT_TYPE.INPUT_KEYBOARD };
        input.Anonymous.ki = new KEYBDINPUT { wScan = unit, dwFlags = KEYBD_EVENT_FLAGS.KEYEVENTF_UNICODE | (down ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP) };
        return (int)PInvoke.SendInput(1, &input, sizeof(INPUT));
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
