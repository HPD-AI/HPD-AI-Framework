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
[SupportedOSPlatform("windows10.0")]
public sealed class Win32CaptureBackend : ICaptureBackend
{
    private const uint RenderFullContent = 2; // PW_RENDERFULLCONTENT (WinUser.h; DirectComposition content)

    static Win32CaptureBackend()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            PInvoke.SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    public Win32CaptureBackend(CaptureLedger? ledger = null) => Ledger = ledger ?? new CaptureLedger();

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id is "win_printwindow" or "win_bitblt").ToList();

    public async ValueTask<Evidence<CapturedImage>> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        nint hwnd = 0;
        Rect bounds;
        switch (target.Kind)
        {
            case CaptureTargetKind.Window:
                if (target.Window is null || !TryHwnd(target.Window.Value, out hwnd)) return Evidence<CapturedImage>.Absent("needs a UIA window id");
                if (!PInvoke.IsWindow(new HWND(hwnd))) return Evidence<CapturedImage>.Absent("stale: the window is gone");
                if (PInvoke.IsIconic(new HWND(hwnd))) return Evidence<CapturedImage>.Absent("the window is minimized: nothing to capture");
                if (WindowRect(hwnd) is not { } wr) return Evidence<CapturedImage>.Unknown("the window rectangle is unreadable");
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
        if (bounds.Width <= 0 || bounds.Height <= 0) return Evidence<CapturedImage>.Absent("an empty rectangle");
        var h = hwnd;
        var b = bounds;
        var settled = await CaptureCore.SettleAsync(() => h != 0 ? Print(h, b) : Blt(b), settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown) return settled.IsAbsent ? Evidence<CapturedImage>.Absent(settled.Reason) : Evidence<CapturedImage>.Unknown(settled.Reason);
        if (hwnd != 0 && (!PInvoke.IsWindow(new HWND(hwnd)) || WindowRect(hwnd) != bounds)) // identity sandwich (spec capture.rules)
            return Evidence<CapturedImage>.Unknown("the window changed during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window);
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
