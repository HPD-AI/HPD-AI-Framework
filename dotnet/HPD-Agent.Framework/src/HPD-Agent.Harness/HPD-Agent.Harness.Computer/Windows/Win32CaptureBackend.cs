using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.Xps;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// Capture on Windows through GDI (spec routes <c>win_printwindow</c> for a window, which also reads a covered
/// window, and <c>win_bitblt</c> for the display or a region; Windows.Graphics.Capture is the first rung still to
/// build). Pixels are physical: the process is made Per-Monitor-V2 DPI aware. A window capture checks the window's
/// identity and place before and after; a change discards the bytes. Captures are registered in <see cref="Ledger"/>.
/// </summary>
/// <summary>
/// A capture route that runs ahead of GDI (the spec ladder's first rungs, such as Windows.Graphics.Capture, which needs
/// a Windows target framework and so lives in its own assembly). A rung that cannot serve answers Absent or Unknown and
/// the next is tried.
/// </summary>
internal interface IWindowsCaptureRung
{
    /// <summary>The spec route id.</summary>
    string RouteId { get; }

    /// <summary>Whether the rung works in this session (checked once).</summary>
    bool Available { get; }

    /// <summary>One frame of a window (hwnd != 0) or a display region, and the native bounds its pixels cover.</summary>
    Evidence<(RawFrame Frame, Rect Bounds)> Grab(nint hwnd, Rect region);
}

[SupportedOSPlatform("windows10.0")]
internal sealed class Win32CaptureBackend : ICaptureBackend
{
    private const uint RenderFullContent = 2; // PW_RENDERFULLCONTENT (WinUser.h; DirectComposition content)

    static Win32CaptureBackend()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            PInvoke.SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    private readonly IReadOnlyList<IWindowsCaptureRung> _rungs;

    /// <param name="rungs">Routes tried before GDI, in ladder order (for example Windows.Graphics.Capture).</param>
    public Win32CaptureBackend(CaptureLedger? ledger = null, IReadOnlyList<IWindowsCaptureRung>? rungs = null)
    {
        Ledger = ledger ?? new CaptureLedger();
        _rungs = (rungs ?? []).Where(r => r.Available).ToList();
        AvailableRoutes = InputRouteCatalog.All.Where(r => _rungs.Any(g => g.RouteId == r.Id) || r.Id is InputRouteIds.WinPrintwindow or InputRouteIds.WinBitblt).ToList();
    }

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; }

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        nint hwnd = 0;
        Rect bounds;
        switch (target.Kind)
        {
            case CaptureTargetKind.Window:
                if (target.Window is null || !TryHwnd(target.Window.Value, out hwnd)) return CaptureShot.Refused(RefusalCode.StaleWindow, "needs a UIA window id");
                if (!PInvoke.IsWindow(new HWND(hwnd))) return CaptureShot.Refused(RefusalCode.StaleWindow, "the window is gone");
                if (PInvoke.IsIconic(new HWND(hwnd))) return CaptureShot.Refused(RefusalCode.WindowMinimized);
                if (WindowRect(hwnd) is not { } wr) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the window rectangle is unreadable");
                bounds = wr;
                break;
            case CaptureTargetKind.Region when target.Region is { } r:
                bounds = r;
                break;
            default:
                bounds = new Rect(PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN), PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN),
                    PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN), PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN));
                break;
        }
        if (bounds.Width <= 0 || bounds.Height <= 0) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "an empty rectangle (a desktop that is never shown has no screen)");
        var h = hwnd;
        var b = bounds;
        // The first rung that answers is kept for the whole settle (its pixels and bounds stay comparable).
        var route = h != 0 ? InputRouteIds.WinPrintwindow : InputRouteIds.WinBitblt;
        var pixels = bounds;
        var reasons = new List<string>();
        IWindowsCaptureRung? chosen = null;
        foreach (var rung in _rungs)
        {
            // A rung that throws is a rung that does not apply: the ladder goes on to the next (GDI last).
            Evidence<(RawFrame Frame, Rect Bounds)> probe;
            try { probe = rung.Grab(h, b); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                probe = Evidence<(RawFrame, Rect)>.Unknown($"{e.GetType().Name}: {e.Message}");
            }
            if (probe.IsKnown) { chosen = rung; route = rung.RouteId; pixels = probe.Value.Bounds; break; }
            reasons.Add($"{rung.RouteId}: {probe.Reason}");
        }
        var settled = await CaptureCore.SettleAsync(() => chosen is not null
            ? chosen.Grab(h, b).Map(x => x.Frame)
            : h != 0 ? Print(h, b) : Blt(b), settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown)
            return CaptureShot.Refused(RefusalCode.CaptureUnavailable, $"{settled.Reason}{(reasons.Count > 0 ? " (" + string.Join("; ", reasons) + ")" : "")}");
        if (hwnd != 0 && (!PInvoke.IsWindow(new HWND(hwnd)) || WindowRect(hwnd) != bounds)) // identity sandwich (spec capture.rules)
            return CaptureShot.Refused(RefusalCode.IdentityChanged, "the window changed during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, pixels, target.Window, windowRect: hwnd != 0 ? bounds : null, route: route, crop: target.Crop);
    }

    private static Rect? WindowRect(nint hwnd) =>
        PInvoke.GetWindowRect(new HWND(hwnd), out var r) ? new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top) : null;

    /// <summary>PrintWindow into a memory bitmap: the window's own pixels, even where covered.</summary>
    private static Evidence<RawFrame> Print(nint hwnd, Rect r) => Into(r, (mem, w, h) => PInvoke.PrintWindow(new HWND(hwnd), mem, (PRINT_WINDOW_FLAGS)RenderFullContent));

    /// <summary>BitBlt from the screen: what is on the display there.</summary>
    private static Evidence<RawFrame> Blt(Rect r) => Into(r, (mem, w, h) =>
    {
        var screen = PInvoke.GetDC(HWND.Null);
        try { return PInvoke.BitBlt(mem, 0, 0, w, h, screen, (int)r.X, (int)r.Y, ROP_CODE.SRCCOPY | ROP_CODE.CAPTUREBLT); }
        finally { PInvoke.ReleaseDC(HWND.Null, screen); }
    });

    private static unsafe Evidence<RawFrame> Into(Rect r, Func<HDC, int, int, BOOL> draw)
    {
        int w = (int)r.Width, h = (int)r.Height;
        var screen = PInvoke.GetDC(HWND.Null);
        var mem = PInvoke.CreateCompatibleDC(screen);
        var bmp = PInvoke.CreateCompatibleBitmap(screen, w, h);
        var old = PInvoke.SelectObject(mem, bmp);
        try
        {
            if (!draw(mem, w, h)) return Evidence<RawFrame>.Unknown("the GDI copy failed");
            var info = new BITMAPINFO();
            info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            info.bmiHeader.biWidth = w;
            info.bmiHeader.biHeight = -h; // top-down
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = 0; // BI_RGB
            var bgra = new byte[w * h * 4];
            PInvoke.SelectObject(mem, old);
            fixed (byte* p = bgra)
                if (PInvoke.GetDIBits(mem, bmp, 0, (uint)h, p, &info, DIB_USAGE.DIB_RGB_COLORS) == 0) return Evidence<RawFrame>.Unknown("GetDIBits failed");
            for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
            return Evidence<RawFrame>.Known(new RawFrame(w, h, bgra));
        }
        finally
        {
            PInvoke.DeleteObject(bmp);
            PInvoke.DeleteDC(mem);
            PInvoke.ReleaseDC(HWND.Null, screen);
        }
    }

    private static bool TryHwnd(WindowId id, out nint hwnd)
    {
        hwnd = 0;
        var p = id.Value.Split('|');
        if (p.Length != 4 || p[0] != "uia" || !long.TryParse(p[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) return false;
        hwnd = (nint)h;
        return true;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
