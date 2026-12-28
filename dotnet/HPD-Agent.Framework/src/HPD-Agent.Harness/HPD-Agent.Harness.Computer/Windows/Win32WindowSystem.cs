using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// The Win32 window system (window-vocabulary.yaml, <c>windows</c>): the routes after the UI Automation ones. A window is
/// the UIA window id (its HWND and process generation). Nothing here waits on the window's thread: messages are posted
/// and show/position calls are asynchronous, so a hung app cannot block the helper; a hung window is refused first.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal sealed class Win32WindowSystem : IWindowSystem
{
    public WindowSystem System => WindowSystem.Windows;

    private readonly Win32Clipboard _clipboard = new();

    public Win32WindowSystem()
    {
        var requirements = new HashSet<string>(StringComparer.Ordinal);
        if (_clipboard.Window != 0) requirements.Add(WindowRequirements.OwnWindow);
        if (Win32Clipboard.IsSessionsOwn()) requirements.Add(WindowRequirements.WindowStationPrivate);
        Requirements = requirements;
    }

    public IReadOnlySet<string> Requirements { get; }

    /// <summary>Where the helper runs (window station, desktop) and what windows that desktop holds: for diagnostics.</summary>
    public static string Describe() => Win32Clipboard.Describe();

    public ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.Win32ClipboardRead) return new(ClipboardRead.Not(WindowAttempt.NotApplicable()));
        var (text, sequence, busy) = _clipboard.Read(Budget(deadline));
        return new(busy
            ? ClipboardRead.Not(WindowAttempt.Refuse(RefusalCode.ClipboardBusy, "Another app holds the clipboard; try again shortly."))
            : new ClipboardRead(WindowAttempt.Sent("OpenClipboard CF_UNICODETEXT"), text, sequence));
    }

    public ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.Win32ClipboardWrite) return new(WindowAttempt.NotApplicable());
        var failed = _clipboard.Write(text, Budget(deadline), out var busy);
        return new(failed is null ? WindowAttempt.Sent("SetClipboardData CF_UNICODETEXT")
            : busy ? WindowAttempt.Refuse(RefusalCode.ClipboardBusy, failed) : WindowAttempt.Refuse(RefusalCode.ActionUnsupported, failed));
    }

    private static TimeSpan Budget(Deadline d) =>
        TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) < d.Remaining ? TimeSpan.FromMilliseconds(WindowTiming.ClipboardMs) : d.Remaining;

    /// <summary>The spec routes this backend runs; a unit test checks them against the generated ladders.</summary>
    internal static readonly IReadOnlySet<string> Built = new HashSet<string>(StringComparer.Ordinal)
    {
        WindowRouteIds.Win32Foreground, WindowRouteIds.Win32AttachInput, WindowRouteIds.Win32WmClose, WindowRouteIds.Win32ShowMinimize,
        WindowRouteIds.Win32ShowMaximize, WindowRouteIds.Win32ShowRestore, WindowRouteIds.Win32SetWindowPos,
        WindowRouteIds.Win32ClipboardRead, WindowRouteIds.Win32ClipboardWrite,
    };

    public ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Handle(window, out var hwnd)) return new(WindowAttempt.NotApplicable("not a live UIA window"));
        var h = new HWND(hwnd);
        if (PInvoke.IsHungAppWindow(h)) return new(WindowAttempt.Refuse(RefusalCode.InputBusy, "The window is not responding; nothing was sent."));
        switch (route)
        {
            case WindowRouteIds.Win32Foreground:
                if (PInvoke.IsIconic(h)) PInvoke.ShowWindowAsync(h, SHOW_WINDOW_CMD.SW_RESTORE);
                return new(PInvoke.SetForegroundWindow(h) ? WindowAttempt.Sent("SetForegroundWindow") : WindowAttempt.Sent("SetForegroundWindow declined"));
            case WindowRouteIds.Win32AttachInput:
                AttachAndActivate(h);
                return new(WindowAttempt.Sent("AttachThreadInput + SetForegroundWindow"));
            case WindowRouteIds.Win32WmClose:
                // Posted, never sent: a modal loop in the app cannot block the caller (spec operations.close.windows).
                return new(PInvoke.PostMessage(h, PInvoke.WM_CLOSE, default, default)
                    ? WindowAttempt.Sent("WM_CLOSE posted")
                    : WindowAttempt.Refuse(RefusalCode.ActionUnsupported, "The message could not be posted."));
            case WindowRouteIds.Win32ShowMinimize:
                PInvoke.ShowWindowAsync(h, SHOW_WINDOW_CMD.SW_MINIMIZE);
                return new(WindowAttempt.Sent("SW_MINIMIZE"));
            case WindowRouteIds.Win32ShowMaximize:
                PInvoke.ShowWindowAsync(h, SHOW_WINDOW_CMD.SW_MAXIMIZE);
                return new(WindowAttempt.Sent("SW_MAXIMIZE"));
            case WindowRouteIds.Win32ShowRestore:
                PInvoke.ShowWindowAsync(h, SHOW_WINDOW_CMD.SW_RESTORE);
                return new(WindowAttempt.Sent("SW_RESTORE"));
            case WindowRouteIds.Win32SetWindowPos when request.Placement is { } frame:
            {
                // The request names the visible frame; the window rect also holds DWM's invisible resize borders.
                var (left, top, right, bottom) = Borders(h);
                var flags = SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_ASYNCWINDOWPOS;
                var ok = PInvoke.SetWindowPos(h, default, (int)Math.Round(frame.X) - left, (int)Math.Round(frame.Y) - top,
                    (int)Math.Round(frame.Width) + left + right, (int)Math.Round(frame.Height) + top + bottom, flags);
                return new(ok ? WindowAttempt.Sent("SetWindowPos") : WindowAttempt.Refuse(RefusalCode.ActionUnsupported, "SetWindowPos failed."));
            }
            default:
                return new(WindowAttempt.NotApplicable());
        }
    }

    public ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!Handle(window, out var hwnd)) return new(WindowState.Gone("the window or its process is gone"));
        var h = new HWND(hwnd);
        var foreground = PInvoke.GetAncestor(PInvoke.GetForegroundWindow(), GET_ANCESTOR_FLAGS.GA_ROOT) == PInvoke.GetAncestor(h, GET_ANCESTOR_FLAGS.GA_ROOT);
        return new(new WindowState(Evidence.True, Evidence<bool>.Known(PInvoke.IsIconic(h)), Evidence<bool>.Known(PInvoke.IsZoomed(h)), Frame(h), Evidence<bool>.Known(foreground)));
    }

    /// <summary>The HWND of a UIA window id whose window and process generation are still the same.</summary>
    private static bool Handle(WindowId window, out nint hwnd)
    {
        if (!UiaBackend.TryDecodeWindow(window, out var pid, out var start, out hwnd)) return false;
        return PInvoke.IsWindow(new HWND(hwnd)) && UiaBackend.ProcessStart(pid) == start;
    }

    private static unsafe void AttachAndActivate(HWND target)
    {
        // The documented way around the foreground lock for a process that already has input (spec win32_attach_input).
        var mine = PInvoke.GetCurrentThreadId();
        var theirs = PInvoke.GetWindowThreadProcessId(PInvoke.GetForegroundWindow(), null);
        var attached = theirs != 0 && theirs != mine && PInvoke.AttachThreadInput(mine, theirs, true);
        try
        {
            if (PInvoke.IsIconic(target)) PInvoke.ShowWindowAsync(target, SHOW_WINDOW_CMD.SW_RESTORE);
            PInvoke.BringWindowToTop(target);
            PInvoke.SetForegroundWindow(target);
        }
        finally
        {
            if (attached) PInvoke.AttachThreadInput(mine, theirs, false);
        }
    }

    /// <summary>The visible frame: DWM's extended frame bounds, or the window rect where DWM does not answer.</summary>
    private static unsafe Evidence<Rect> Frame(HWND h)
    {
        RECT r;
        if (PInvoke.DwmGetWindowAttribute(h, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &r, (uint)sizeof(RECT)).Succeeded
            || PInvoke.GetWindowRect(h, out r))
            return Evidence<Rect>.Known(new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top));
        return Evidence<Rect>.Unknown("the window rect is unreadable");
    }

    /// <summary>The invisible borders between the window rect and the visible frame.</summary>
    private static unsafe (int Left, int Top, int Right, int Bottom) Borders(HWND h)
    {
        RECT dwm;
        if (!PInvoke.GetWindowRect(h, out var rect) || !PInvoke.DwmGetWindowAttribute(h, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &dwm, (uint)sizeof(RECT)).Succeeded)
            return (0, 0, 0, 0);
        return (dwm.left - rect.left, dwm.top - rect.top, rect.right - dwm.right, rect.bottom - dwm.bottom);
    }

    public ValueTask DisposeAsync()
    {
        _clipboard.Dispose();
        return ValueTask.CompletedTask;
    }
}
