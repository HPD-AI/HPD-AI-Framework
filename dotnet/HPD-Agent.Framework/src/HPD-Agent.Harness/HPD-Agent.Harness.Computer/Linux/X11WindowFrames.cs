using HPD.Agent.ToolHarness.Computer.Linux.X11;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>Window decorations as the X server knows them, on a connection of its own, so the accessibility backend can be opened with it before the backends that need accessibility.</summary>
internal sealed class X11WindowFrames : IWindowFrames, IDisposable
{
    private readonly object _gate = new();
    private readonly nint _display;
    private bool _disposed;

    private X11WindowFrames(nint display) => _display = display;

    /// <summary>Opens the X display (DISPLAY); null when there is none.</summary>
    public static X11WindowFrames? TryOpen()
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        if (d == 0) return null;
        Xlib.IgnoreErrors();
        return new X11WindowFrames(d);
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

    /// <inheritdoc />
    public IReadOnlyList<WindowOrigin> Origins(int processId)
    {
        lock (_gate) return _disposed ? [] : X11Windows.Origins(_display, processId);
    }

    /// <inheritdoc />
    public IReadOnlyList<DisplayWindow> Windows()
    {
        lock (_gate) return _disposed ? [] : X11Windows.Managed(_display);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed) Xlib.XCloseDisplay(_display);
            _disposed = true;
        }
    }
}
