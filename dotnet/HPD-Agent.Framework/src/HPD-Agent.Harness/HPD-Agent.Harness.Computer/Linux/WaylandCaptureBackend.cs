using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Capture on wlroots compositors (spec route <c>wl_wlr_screencopy</c>): an output, or a window as the region of the
/// output at the window's place (from the compositor's IPC: Wayland gives clients no window geometry), copied into a
/// shared-memory buffer. Native bounds are layout (logical) coordinates; the pixels may be scaled. A window capture
/// re-reads the window's place after; a change discards the bytes. Captures are registered in <see cref="Ledger"/>.
/// </summary>
public sealed class WaylandCaptureBackend : ICaptureBackend
{
    private readonly object _gate = new();
    private readonly WaylandClient _c;
    private readonly uint _shm, _screencopy, _output;
    private bool _disposed;

    private WaylandCaptureBackend(WaylandClient c, uint shm, uint screencopy, uint output, CaptureLedger ledger)
    {
        _c = c; _shm = shm; _screencopy = screencopy; _output = output;
        Ledger = ledger;
    }

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id == "wl_wlr_screencopy").ToList();

    /// <summary>Connects to $WAYLAND_DISPLAY; null without a compositor or without wlr-screencopy.</summary>
    public static WaylandCaptureBackend? TryOpen(CaptureLedger? ledger = null)
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        if (!c.Has("zwlr_screencopy_manager_v1") || !c.Has("wl_shm") || !c.Has("wl_output")) { c.Dispose(); return null; }
        var shm = c.Bind("wl_shm", 1);
        var sc = c.Bind("zwlr_screencopy_manager_v1", 3);
        var output = c.Bind("wl_output", 1); // the first output (headless and single-monitor sessions)
        if (!c.Roundtrip(TimeSpan.FromSeconds(3))) { c.Dispose(); return null; }
        return new WaylandCaptureBackend(c, shm, sc, output, ledger ?? new CaptureLedger());
    }

    public async ValueTask<Evidence<CapturedImage>> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (SwayIpc.Layout() is not { } layout) return Evidence<CapturedImage>.Absent("the output layout cannot be read without compositor IPC (sway)");
        Rect bounds;
        var pid = 0;
        switch (target.Kind)
        {
            case CaptureTargetKind.Window:
                if (target.Window is null || !X11Windows.TryPid(target.Window.Value, out pid)) return Evidence<CapturedImage>.Absent("needs an AT-SPI window id");
                if (SwayIpc.Window(pid) is not { } w) return Evidence<CapturedImage>.Absent("stale: the compositor lists no window for the target's process");
                bounds = w.Content;
                break;
            case CaptureTargetKind.Region when target.Region is { } r:
                bounds = r;
                break;
            default:
                bounds = layout;
                break;
        }
        var region = target.Kind == CaptureTargetKind.Display ? (Rect?)null : new Rect(bounds.X - layout.X, bounds.Y - layout.Y, bounds.Width, bounds.Height);
        var settled = await CaptureCore.SettleAsync(() => { lock (_gate) return Copy(region); }, settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown) return settled.IsAbsent ? Evidence<CapturedImage>.Absent(settled.Reason) : Evidence<CapturedImage>.Unknown(settled.Reason);
        if (pid != 0 && SwayIpc.Window(pid)?.Content != bounds) return Evidence<CapturedImage>.Unknown("the window moved during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window, route: "wl_wlr_screencopy");
    }

    /// <summary>One screencopy frame of the output (or a region of it, output-relative logical coordinates).</summary>
    private unsafe Evidence<RawFrame> Copy(Rect? region)
    {
        var frame = _c.NewId();
        if (region is { } r)
            _c.Send(_screencopy, 1, new WireWriter().Uint(frame).Int(0).Object(_output).Int((int)r.X).Int((int)r.Y).Int((int)r.Width).Int((int)r.Height)); // capture_output_region
        else
            _c.Send(_screencopy, 0, new WireWriter().Uint(frame).Int(0).Object(_output)); // capture_output
        uint format = 0, width = 0, height = 0, stride = 0, flags = 0;
        bool haveBuffer = false, bufferDone = false, ready = false, failed = false;
        _c.On(frame, (ushort op, ref WireReader a) =>
        {
            switch (op)
            {
                case 0: // buffer(format, width, height, stride): the shm offer
                    format = a.Uint(); width = a.Uint(); height = a.Uint(); stride = a.Uint(); haveBuffer = true; break;
                case 1: flags = a.Uint(); break;   // flags (1 = y_invert)
                case 2: ready = true; break;        // ready
                case 3: failed = true; break;       // failed
                case 6: bufferDone = true; break;   // buffer_done (v3: every buffer type announced)
            }
        });
        try
        {
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (!(haveBuffer && bufferDone) && !failed && DateTime.UtcNow < until && _c.Error is null) _c.Dispatch(50);
            if (failed) return Evidence<RawFrame>.Unknown("screencopy failed");
            if (!haveBuffer) return Evidence<RawFrame>.Unknown(_c.Error ?? "no buffer offer from the compositor");
            if (format is not (0 or 1)) return Evidence<RawFrame>.Unknown($"unsupported shm format {format}"); // ARGB8888, XRGB8888
            var size = (int)(stride * height);
            var fd = Libc.memfd_create("hpd-screencopy", Libc.MfdCloexec);
            if (fd < 0) return Evidence<RawFrame>.Unknown($"memfd_create failed (errno {Libc.Errno})");
            try
            {
                if (Libc.ftruncate(fd, size) != 0) return Evidence<RawFrame>.Unknown("ftruncate failed");
                var map = Libc.mmap(null, (nuint)size, Libc.ProtRead | Libc.ProtWrite, Libc.MapShared, fd, 0);
                if (map == (void*)-1) return Evidence<RawFrame>.Unknown("mmap failed");
                try
                {
                    var pool = _c.NewId();
                    _c.Send(_shm, 0, new WireWriter().Uint(pool).Fd(fd).Int(size));                                         // wl_shm.create_pool
                    var buffer = _c.NewId();
                    _c.Send(pool, 0, new WireWriter().Uint(buffer).Int(0).Int((int)width).Int((int)height).Int((int)stride).Uint(format)); // create_buffer
                    _c.Send(pool, 1, new WireWriter());                                                                       // pool.destroy
                    _c.Send(frame, 0, new WireWriter().Object(buffer));                                                       // frame.copy
                    while (!ready && !failed && DateTime.UtcNow < until && _c.Error is null) _c.Dispatch(50);
                    _c.Send(buffer, 0, new WireWriter());                                                                     // wl_buffer.destroy
                    if (!ready) return Evidence<RawFrame>.Unknown(failed ? "screencopy failed" : _c.Error ?? "no frame within 3 s");
                    int w = (int)width, h = (int)height;
                    var bgra = new byte[w * h * 4];
                    for (var y = 0; y < h; y++)
                    {
                        var src = (flags & 1) != 0 ? h - 1 - y : y; // y_invert
                        new ReadOnlySpan<byte>((byte*)map + src * stride, w * 4).CopyTo(bgra.AsSpan(y * w * 4));
                    }
                    for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
                    return Evidence<RawFrame>.Known(new RawFrame(w, h, bgra));
                }
                finally { Libc.munmap(map, (nuint)size); }
            }
            finally { Libc.close(fd); }
        }
        finally
        {
            _c.Send(frame, 1, new WireWriter()); // frame.destroy
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed) { _disposed = true; _c.Dispose(); }
        }
        return ValueTask.CompletedTask;
    }
}
