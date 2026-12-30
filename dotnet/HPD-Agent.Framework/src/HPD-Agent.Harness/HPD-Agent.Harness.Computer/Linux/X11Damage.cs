using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Where something was drawn of late, as the X server tells it (the DAMAGE extension, on a connection of its own): it
/// reports every rectangle anything draws into, so its silence proves that the pixels are the same.
/// </summary>
internal sealed unsafe partial class X11Damage : IDisposable
{
    /// <summary>XDamageNotifyEvent (LP64): the drawn rectangle, two shorts and two unsigned shorts, at 64.</summary>
    private const int AreaOffset = 64;

    private readonly object _gate = new();
    private readonly DrawnAreas _drawn = new(CaptureCore.MinSpan);
    private readonly nint _display;
    private readonly int _notify, _wake, _woken;
    private readonly System.Threading.Thread _listener;
    private bool _ended;

    private X11Damage(nint display, int notify, int wake, int woken)
    {
        (_display, _notify, _wake, _woken) = (display, notify, wake, woken);
        _listener = new System.Threading.Thread(Listen) { IsBackground = true, Name = "x11-damage" };
        _listener.Start();
    }

    /// <summary>Starts to listen; null where the server or the client library has no DAMAGE.</summary>
    public static X11Damage? TryStart()
    {
        var display = Xlib.XOpenDisplay(null);
        if (display == 0) return null;
        try
        {
            var ends = stackalloc int[2];
            if (XDamageQueryExtension(display, out var notify, out _) != 0 && Libc.pipe2(ends, Libc.OCloexec) == 0)
            {
                XDamageCreate(display, Xlib.XDefaultRootWindow(display), 0); // XDamageReportRawRectangles: each as it is drawn
                Xlib.XSync(display, 0);
                return new X11Damage(display, notify, ends[1], ends[0]);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        Xlib.XCloseDisplay(display);
        return null;
    }

    /// <summary>
    /// Whether nothing was drawn in a rectangle for the time stillness takes, up to now. The server answers in order: what was
    /// drawn before it is asked here, it has told by its answer, so this holds for pixels read before the call.
    /// </summary>
    public bool Still(Rect area)
    {
        lock (_gate)
        {
            if (_ended) return false;
            Xlib.XSync(_display, 0);
            Take();
            return _drawn.Still(area, Stopwatch.GetTimestamp());
        }
    }

    private void Listen()
    {
        var on = stackalloc Libc.PollFd[2];
        on[0] = new() { Fd = Xlib.XConnectionNumber(_display), Events = Libc.PollIn };
        on[1] = new() { Fd = _woken, Events = Libc.PollIn };
        while (true)
        {
            Libc.poll(on, 2, -1);
            lock (_gate)
            {
                if (_ended) return;
                Take();
            }
        }
    }

    private void Take()
    {
        var e = stackalloc byte[Xlib.EventSize];
        while (Xlib.XPending(_display) > 0)
        {
            Xlib.XNextEvent(_display, e);
            if (*(int*)e != _notify) continue;
            var a = (short*)(e + AreaOffset);
            _drawn.Add(new Rect(a[0], a[1], (ushort)a[2], (ushort)a[3]), Stopwatch.GetTimestamp());
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            byte one = 1;
            Libc.write(_wake, &one, 1);
        }
        _listener.Join();
        Xlib.XCloseDisplay(_display);
        Libc.close(_wake);
        Libc.close(_woken);
    }

    [LibraryImport("libXdamage.so.1")]
    private static partial int XDamageQueryExtension(nint display, out int firstEvent, out int firstError);

    [LibraryImport("libXdamage.so.1")]
    private static partial nuint XDamageCreate(nint display, nuint drawable, int level);
}

/// <summary>The rectangles drawn within the last <paramref name="span"/>; times are those of <see cref="Stopwatch"/>.</summary>
internal sealed class DrawnAreas(TimeSpan span)
{
    /// <summary>More than an app draws in a moment of work; one that draws more is not still.</summary>
    internal const int Kept = 4096;

    private readonly Queue<(Rect Area, long At)> _recent = new();
    private long _known = Stopwatch.GetTimestamp();

    public void Add(Rect area, long at)
    {
        while (_recent.TryPeek(out var old) && Stopwatch.GetElapsedTime(old.At, at) >= span) _recent.Dequeue();
        _recent.Enqueue((area, at));
        if (_recent.Count > Kept) _known = _recent.Dequeue().At; // of the time before this one nothing is known any more
    }

    /// <summary>Whether nothing was drawn in <paramref name="r"/> for that long; false too while not that much is known.</summary>
    public bool Still(Rect r, long now)
    {
        if (Stopwatch.GetElapsedTime(_known, now) < span) return false;
        foreach (var (a, at) in _recent)
            if (Stopwatch.GetElapsedTime(at, now) < span && a.X < r.X + r.Width && r.X < a.X + a.Width && a.Y < r.Y + r.Height && r.Y < a.Y + a.Height) return false;
        return true;
    }
}
