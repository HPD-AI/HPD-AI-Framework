using System.Runtime.InteropServices;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Capture on X11 through XGetImage of the root window (spec route <c>x11_getimage</c>): a display, a region, or
/// a window's rectangle on screen (a covered window shows what covers it; x11_composite_redirect is the next rung).
/// A window capture checks the window's identity and place before and after; a change discards the bytes.
/// Each capture is registered in <see cref="Ledger"/>, so coordinate input can be mapped from it.
/// </summary>
internal sealed class X11CaptureBackend : ICaptureBackend
{
    private readonly object _gate = new();
    private readonly nint _display;
    private bool _disposed;
    private byte[]? _pixels;
    private readonly X11Damage? _damage = X11Damage.TryStart();

    static X11CaptureBackend() => Xlib.XInitThreads();

    private readonly IAccessibleWindows? _a11y;

    private X11CaptureBackend(nint display, CaptureLedger ledger, IAccessibleWindows? a11y)
    {
        _display = display;
        _a11y = a11y;
        Ledger = ledger;
    }

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id == InputRouteIds.X11Getimage).ToList();

    /// <summary>Opens the X display (DISPLAY); null when there is none.</summary>
    /// <param name="a11y">Tells a process's windows apart; without it a window of a process that has several is refused.</param>
    public static X11CaptureBackend? TryOpen(IAccessibleWindows? a11y = null, CaptureLedger? ledger = null)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        return d == 0 ? null : new X11CaptureBackend(d, ledger ?? new CaptureLedger(), a11y);
    }

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(_disposed, this);
        nuint window = 0;
        Rect bounds;
        if (target.Kind == CaptureTargetKind.Window)
        {
            if (target.Window is not { } id || !X11Windows.TryPid(id, out _)) return CaptureShot.Refused(RefusalCode.StaleWindow, "needs an AT-SPI window id");
            var (match, why) = await WindowMatch.FindAsync(_a11y, id, () => { lock (_gate) return X11Windows.Candidates(_display, id); }, deadline, cancellationToken).ConfigureAwait(false);
            if (match is null) return why is null ? CaptureShot.Refused(RefusalCode.StaleWindow, "no X window for the target") : CaptureShot.Refused(RefusalCode.AmbiguousTarget, why);
            if (!match.Visible) return CaptureShot.Refused(RefusalCode.WindowMinimized, "the window is minimized; restore it first");
            window = match.Id;
        }
        lock (_gate)
        {
            switch (target.Kind)
            {
                case CaptureTargetKind.Window:
                    // The frame, decorations included: the window's bounds as the accessibility tree reports them (O47).
                    if (!X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out bounds)) return CaptureShot.Refused(RefusalCode.StaleWindow, "the window is gone");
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
        var pixels = Interlocked.Exchange(ref _pixels, null); // one buffer for every sample, kept for the next capture
        var settled = await CaptureCore.SettleAsync(() => { lock (_gate) return Grab(bounds, ref pixels); }, settle, deadline, _damage is { } damage ? () => damage.Still(bounds) : null, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown) return CaptureCore.NoFrame(settled);
        if (window != 0)
            lock (_gate) // identity sandwich (spec capture.rules)
                if (!X11Windows.Candidates(_display, target.Window!.Value).Any(c => c.Id == window && c.Visible)
                    || !X11Windows.TryBounds(_display, X11Windows.Frame(_display, window), out var after) || Clip(after, Root() ?? after) != bounds)
                    return CaptureShot.Refused(RefusalCode.IdentityChanged, "the window changed during the capture; bytes discarded");
        var shot = CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window, route: InputRouteIds.X11Getimage, crop: target.Crop);
        _pixels = pixels;
        return shot;
    }

    private Rect? Root() => X11Windows.TryBounds(_display, Xlib.XDefaultRootWindow(_display), out var r) ? r : null;

    private static Rect Clip(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Min(a.X + a.Width, b.X + b.Width) - x, Math.Min(a.Y + a.Height, b.Y + b.Height) - y);
    }

    /// <summary>
    /// The root pixels of a rectangle as BGRA (a 32-bit TrueColor visual; others are Unknown), read into <paramref name="pixels"/>
    /// a band at a time: the X libraries hold a request's pixels twice, and a whole screen's would stay with the allocator.
    /// </summary>
    private unsafe Evidence<RawFrame> Grab(Rect r, ref byte[]? pixels)
    {
        const int Band = 64;
        int w = (int)r.Width, h = (int)r.Height;
        if (pixels is null || pixels.Length < w * h * 4) pixels = GC.AllocateUninitializedArray<byte>(w * h * 4);
        var to = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(0, w * h * 4));
        for (var top = 0; top < h; top += Band)
        {
            var rows = Math.Min(Band, h - top);
            var image = Xlib.XGetImage(_display, Xlib.XDefaultRootWindow(_display), (int)r.X, (int)r.Y + top, (uint)w, (uint)rows, ~(nuint)0, Xlib.ZPixmap);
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
                for (var y = 0; y < rows; y++)
                {
                    var from = new ReadOnlySpan<uint>(data + y * stride, w);
                    var row = to.Slice((top + y) * w, w);
                    for (var x = 0; x < row.Length; x++) row[x] = from[x] | 0xFF000000; // the byte beside the colour is undefined
                }
            }
            finally { Xlib.XDestroyImage(image); }
        }
        return Evidence<RawFrame>.Known(new RawFrame(w, h, pixels));
    }

    public ValueTask DisposeAsync()
    {
        _damage?.Dispose();
        lock (_gate)
        {
            if (!_disposed) { _disposed = true; Xlib.XCloseDisplay(_display); }
        }
        return ValueTask.CompletedTask;
    }
}
