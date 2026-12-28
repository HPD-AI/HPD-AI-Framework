using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using W = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Capture on wlroots compositors (spec route <c>wl_wlr_screencopy</c>): an output, or a window as the region of the
/// output at the window's place (from the compositor's IPC: Wayland gives clients no window geometry), copied into a
/// shared-memory buffer. Native bounds are layout (logical) coordinates; the pixels may be scaled. A window capture
/// re-reads the window's place after; a change discards the bytes. Captures are registered in <see cref="Ledger"/>.
/// </summary>
internal sealed class WaylandCaptureBackend : ICaptureBackend
{
    private readonly object _gate = new();
    private readonly WaylandClient _c;
    private readonly uint _shm, _screencopy, _output;
    private bool _disposed;

    private readonly IAccessibleWindows? _a11y;

    private WaylandCaptureBackend(WaylandClient c, uint shm, uint screencopy, uint output, CaptureLedger ledger, IAccessibleWindows? a11y)
    {
        _a11y = a11y;
        _c = c; _shm = shm; _screencopy = screencopy; _output = output;
        Ledger = ledger;
    }

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id == InputRouteIds.WlWlrScreencopy).ToList();

    /// <summary>Connects to $WAYLAND_DISPLAY; null without a compositor or without wlr-screencopy.</summary>
    /// <param name="a11y">Tells a process's windows apart; without it a process that has several is refused.</param>
    public static WaylandCaptureBackend? TryOpen(IAccessibleWindows? a11y = null, CaptureLedger? ledger = null)
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        if (!c.Has("zwlr_screencopy_manager_v1") || !c.Has("wl_shm") || !c.Has("wl_output")) { c.Dispose(); return null; }
        var shm = c.Bind(W.WlShm.Name, 1);
        var sc = c.Bind(W.ZwlrScreencopyManagerV1.Name, 3);
        var output = c.Bind(W.WlOutput.Name, 1); // the first output (headless and single-monitor sessions)
        if (!c.Roundtrip(TimeSpan.FromSeconds(3))) { c.Dispose(); return null; }
        return new WaylandCaptureBackend(c, shm, sc, output, ledger ?? new CaptureLedger(), a11y);
    }

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (SwayIpc.Layout() is not { } layout) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the output layout cannot be read without compositor IPC (sway)");
        Rect bounds;
        long container = 0;
        switch (target.Kind)
        {
            case CaptureTargetKind.Window:
                if (target.Window is not { } id || !X11Windows.TryPid(id, out _)) return CaptureShot.Refused(RefusalCode.StaleWindow, "needs an AT-SPI window id");
                var (match, why) = await WindowMatch.FindAsync(_a11y, id, () => SwayIpc.Candidates(id), deadline, cancellationToken, placed: false).ConfigureAwait(false);
                if (match is null) return why is null ? CaptureShot.Refused(RefusalCode.StaleWindow, "the compositor lists no window for the target's process") : CaptureShot.Refused(RefusalCode.AmbiguousTarget, why);
                container = match.Id;
                bounds = match.Rects[0];
                break;
            case CaptureTargetKind.Region when target.Region is { } r:
                bounds = r;
                break;
            default:
                bounds = layout;
                break;
        }
        var region = target.Kind == CaptureTargetKind.Display ? (Rect?)null : new Rect(bounds.X - layout.X, bounds.Y - layout.Y, bounds.Width, bounds.Height);
        byte[]? pixels = null; // one buffer for every sample of this capture
        var settled = await CaptureCore.SettleAsync(() => { lock (_gate) return Copy(region, ref pixels); }, settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown) return CaptureCore.NoFrame(settled);
        if (container != 0 && SwayIpc.Window(target.Window!.Value, container)?.Content != bounds) return CaptureShot.Refused(RefusalCode.IdentityChanged, "the window moved during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window, route: InputRouteIds.WlWlrScreencopy, crop: target.Crop);
    }

    /// <summary>One screencopy frame of the output (or a region of it, output-relative logical coordinates).</summary>
    private unsafe Evidence<RawFrame> Copy(Rect? region, ref byte[]? pixels)
    {
        var frame = _c.NewId();
        if (region is { } r)
            _c.Send(_screencopy, W.ZwlrScreencopyManagerV1.Request.CaptureOutputRegion, new WireWriter().Uint(frame).Int(0).Object(_output).Int((int)r.X).Int((int)r.Y).Int((int)r.Width).Int((int)r.Height)); // capture_output_region
        else
            _c.Send(_screencopy, W.ZwlrScreencopyManagerV1.Request.CaptureOutput, new WireWriter().Uint(frame).Int(0).Object(_output)); // capture_output
        uint format = 0, width = 0, height = 0, stride = 0, flags = 0;
        bool haveBuffer = false, bufferDone = false, ready = false, failed = false;
        _c.On(frame, (ushort op, ref WireReader a) =>
        {
            switch (op)
            {
                case W.ZwlrScreencopyFrameV1.Event.Buffer: // format, width, height, stride: the shm offer
                    format = a.Uint(); width = a.Uint(); height = a.Uint(); stride = a.Uint(); haveBuffer = true; break;
                case W.ZwlrScreencopyFrameV1.Event.Flags: flags = a.Uint(); break;
                case W.ZwlrScreencopyFrameV1.Event.Ready: ready = true; break;
                case W.ZwlrScreencopyFrameV1.Event.Failed: failed = true; break;
                case W.ZwlrScreencopyFrameV1.Event.BufferDone: bufferDone = true; break; // v3: every buffer type announced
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
                    _c.Send(_shm, W.WlShm.Request.CreatePool, new WireWriter().Uint(pool).Fd(fd).Int(size));                                         // wl_shm.create_pool
                    var buffer = _c.NewId();
                    _c.Send(pool, W.WlShmPool.Request.CreateBuffer, new WireWriter().Uint(buffer).Int(0).Int((int)width).Int((int)height).Int((int)stride).Uint(format)); // create_buffer
                    _c.Send(pool, W.WlShmPool.Request.Destroy, new WireWriter());                                                                       // pool.destroy
                    _c.Send(frame, W.ZwlrScreencopyFrameV1.Request.Copy, new WireWriter().Object(buffer));                                                       // frame.copy
                    while (!ready && !failed && DateTime.UtcNow < until && _c.Error is null) _c.Dispatch(50);
                    _c.Send(buffer, W.WlBuffer.Request.Destroy, new WireWriter());                                                                     // wl_buffer.destroy
                    if (!ready) return Evidence<RawFrame>.Unknown(failed ? "screencopy failed" : _c.Error ?? "no frame within 3 s");
                    int w = (int)width, h = (int)height;
                    // The compositor may answer a later sample in another size.
                    var bgra = pixels = pixels is { } held && held.Length == w * h * 4 ? held : GC.AllocateUninitializedArray<byte>(w * h * 4);
                    for (var y = 0; y < h; y++)
                    {
                        var src = (flags & W.ZwlrScreencopyFrameV1.Flags.YInvert) != 0 ? h - 1 - y : y;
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
            _c.Send(frame, W.ZwlrScreencopyFrameV1.Request.Destroy, new WireWriter()); // frame.destroy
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
