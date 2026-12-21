using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Capture on X11 through XGetImage of the root window (spec route <c>x11_getimage</c>): a display, a region, or
/// a window's rectangle on screen (a covered window shows what covers it; x11_composite_redirect is the next rung).
/// A window capture checks the window's identity and place before and after; a change discards the bytes.
/// Each capture is registered in <see cref="Ledger"/>, so coordinate input can be mapped from it.
/// </summary>
public sealed class X11CaptureBackend : ICaptureBackend, IWindowFrames
{
    private readonly object _gate = new();
    private readonly nint _display;
    private bool _disposed;

    static X11CaptureBackend() => Xlib.XInitThreads();

    private X11CaptureBackend(nint display, CaptureLedger ledger)
    {
        _display = display;
        Ledger = ledger;
    }

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id == InputRouteIds.X11Getimage).ToList();

    /// <summary>Opens the X display (DISPLAY); null when there is none.</summary>
    public static X11CaptureBackend? TryOpen(CaptureLedger? ledger = null)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        return d == 0 ? null : new X11CaptureBackend(d, ledger ?? new CaptureLedger());
    }

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(_disposed, this);
        nuint window = 0;
        Rect bounds;
        lock (_gate)
        {
            switch (target.Kind)
            {
                case CaptureTargetKind.Window:
                    if (target.Window is null || !X11Windows.TryPid(target.Window.Value, out var pid)) return CaptureShot.Refused(RefusalCode.StaleWindow, "needs an AT-SPI window id");
                    window = X11Windows.Find(_display, pid);
                    // The frame, decorations included: the window's bounds as the accessibility tree reports them (O47).
                    if (window == 0 || !X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out bounds)) return CaptureShot.Refused(RefusalCode.StaleWindow, "no viewable X window for the target (gone, or unmapped while minimized)");
                    break;
                case CaptureTargetKind.Region when target.Region is { } r:
                    bounds = r;
                    break;
                default:
                    if (!X11Windows.TryBounds(_display, Xlib.XDefaultRootWindow(_display), out bounds)) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the root window is unreadable");
                    break;
            }
            if (Root() is { } root) bounds = Clip(bounds, root);
            if (bounds.Width <= 0 || bounds.Height <= 0) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the target is off screen");
        }
        var settled = await CaptureCore.SettleAsync(() => { lock (_gate) return Grab(bounds); }, settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown) return CaptureCore.NoFrame(settled);
        if (window != 0)
            lock (_gate) // identity sandwich (spec capture.rules)
                if (X11Windows.Find(_display, int.Parse(target.Window!.Value.Value.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture)) != window
                    || !X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out var after) || Clip(after, Root() ?? after) != bounds)
                    return CaptureShot.Refused(RefusalCode.IdentityChanged, "the window changed during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window, route: InputRouteIds.X11Getimage, crop: target.Crop);
    }

    /// <inheritdoc />
    public FrameInsets? Insets(int processId, Rect frame)
    {
        if (_disposed) return null;
        lock (_gate)
        {
            FrameInsets? only = null;
            var candidates = 0;
            foreach (var client in X11Windows.FindAll(_display, processId))
            {
                if (!X11Windows.TryInsets(_display, client, out var f, out var insets)) continue;
                if (f == frame) return insets;
                candidates++;
                only = insets;
            }
            return candidates == 1 ? only : null; // one window of that process, mid-move: its decoration still holds
        }
    }

    private Rect? Root() => X11Windows.TryBounds(_display, Xlib.XDefaultRootWindow(_display), out var r) ? r : null;

    private static Rect Clip(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Min(a.X + a.Width, b.X + b.Width) - x, Math.Min(a.Y + a.Height, b.Y + b.Height) - y);
    }

    /// <summary>The root pixels of a rectangle as BGRA (a 32-bit TrueColor visual; others are Unknown).</summary>
    private unsafe Evidence<RawFrame> Grab(Rect r)
    {
        var image = Xlib.XGetImage(_display, Xlib.XDefaultRootWindow(_display), (int)r.X, (int)r.Y, (uint)r.Width, (uint)r.Height, ~(nuint)0, Xlib.ZPixmap);
        if (image == 0) return Evidence<RawFrame>.Unknown("XGetImage failed");
        try
        {
            var p = (byte*)image;
            var bpp = *(int*)(p + Xlib.ImageBitsPerPixel);
            var stride = *(int*)(p + Xlib.ImageBytesPerLine);
            var red = *(nuint*)(p + Xlib.ImageRedMask);
            var blue = *(nuint*)(p + Xlib.ImageBlueMask);
            if (bpp != 32 || red != 0xff0000 || blue != 0xff) return Evidence<RawFrame>.Unknown($"unsupported X visual ({bpp} bpp, red mask {red:X})");
            var data = *(byte**)(p + Xlib.ImageData);
            int w = (int)r.Width, h = (int)r.Height;
            var bgra = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                new ReadOnlySpan<byte>(data + y * stride, w * 4).CopyTo(bgra.AsSpan(y * w * 4));
                for (var x = 0; x < w; x++) bgra[(y * w + x) * 4 + 3] = 255;
            }
            return Evidence<RawFrame>.Known(new RawFrame(w, h, bgra));
        }
        finally { Xlib.XDestroyImage(image); }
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
