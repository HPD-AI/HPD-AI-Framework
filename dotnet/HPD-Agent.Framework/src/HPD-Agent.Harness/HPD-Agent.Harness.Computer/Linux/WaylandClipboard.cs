using System.Collections.Concurrent;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using W = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The Wayland clipboard through data control (window-vocabulary.yaml clipboard, data_control_read and
/// data_control_write; requirement data_control): ext_data_control_v1 where the compositor offers it, else
/// zwlr_data_control_v1 (the same requests). The core wl_data_device delivers the selection only to the focused client,
/// which a helper never is. A write lasts while this helper runs: the compositor asks the source for the text on every
/// paste, so a thread with its own connection answers those requests.
/// </summary>
internal sealed class WaylandClipboard : IDisposable
{
    private sealed record Protocol(string Manager, ushort CreateSource, ushort GetDevice, ushort SetSelection, ushort SourceOffer, ushort SourceDestroy,
        ushort OfferReceive, ushort OfferDestroy, ushort DataOffer, ushort Selection, ushort OfferMime, ushort Send, ushort Cancelled);

    private static readonly Protocol Ext = new(W.ExtDataControlManagerV1.Name, W.ExtDataControlManagerV1.Request.CreateDataSource, W.ExtDataControlManagerV1.Request.GetDataDevice,
        W.ExtDataControlDeviceV1.Request.SetSelection, W.ExtDataControlSourceV1.Request.Offer, W.ExtDataControlSourceV1.Request.Destroy,
        W.ExtDataControlOfferV1.Request.Receive, W.ExtDataControlOfferV1.Request.Destroy, W.ExtDataControlDeviceV1.Event.DataOffer, W.ExtDataControlDeviceV1.Event.Selection,
        W.ExtDataControlOfferV1.Event.Offer, W.ExtDataControlSourceV1.Event.Send, W.ExtDataControlSourceV1.Event.Cancelled);

    private static readonly Protocol Wlr = new(W.ZwlrDataControlManagerV1.Name, W.ZwlrDataControlManagerV1.Request.CreateDataSource, W.ZwlrDataControlManagerV1.Request.GetDataDevice,
        W.ZwlrDataControlDeviceV1.Request.SetSelection, W.ZwlrDataControlSourceV1.Request.Offer, W.ZwlrDataControlSourceV1.Request.Destroy,
        W.ZwlrDataControlOfferV1.Request.Receive, W.ZwlrDataControlOfferV1.Request.Destroy, W.ZwlrDataControlDeviceV1.Event.DataOffer, W.ZwlrDataControlDeviceV1.Event.Selection,
        W.ZwlrDataControlOfferV1.Event.Offer, W.ZwlrDataControlSourceV1.Event.Send, W.ZwlrDataControlSourceV1.Event.Cancelled);

    // The text types offered and accepted, preferred first.
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT"];

    private readonly WaylandClient _c;
    private readonly Protocol _p;
    private readonly uint _manager, _device;
    private readonly Dictionary<uint, List<string>> _offers = [];
    private readonly BlockingCollection<Action> _work = new();
    private readonly System.Threading.Thread _thread;
    private uint? _selection; // the offer that is the selection now; null: none
    private uint _source;
    private byte[]? _owned;
    private volatile bool _stop;

    private WaylandClipboard(WaylandClient c, Protocol p)
    {
        _c = c;
        _p = p;
        var seat = c.Bind(W.WlSeat.Name, 1);
        _manager = c.Bind(p.Manager, 1);
        _device = c.NewId();
        c.On(_device, OnDevice);
        c.Send(_manager, p.GetDevice, new WireWriter().Uint(_device).Object(seat));
        c.Roundtrip(TimeSpan.FromSeconds(2)); // the current selection arrives now
        _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "hpd-wayland-clipboard" };
        _thread.Start();
    }

    public static WaylandClipboard? TryOpen()
    {
        var c = WaylandClient.Connect();
        if (c is null) return null;
        var p = c.Has(Ext.Manager) ? Ext : c.Has(Wlr.Manager) ? Wlr : null;
        if (p is null || !c.Has(W.WlSeat.Name)) { c.Dispose(); return null; }
        return new WaylandClipboard(c, p);
    }

    public async Task<Evidence<string>> ReadAsync(TimeSpan budget, CancellationToken ct)
    {
        // Ask the selection's source for text through a pipe; the read end is read here, off the dispatching thread,
        // so a selection this helper owns can answer its own request.
        var started = new TaskCompletionSource<(int Fd, string? Error, string? Own)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            if (_owned is { } mine) { started.TrySetResult((-1, null, Encoding.UTF8.GetString(mine))); return; }
            if (_selection is not { } offer) { started.TrySetResult((-1, null, "")); return; } // no selection: empty
            var mime = TextTypes.FirstOrDefault(t => _offers.TryGetValue(offer, out var types) && types.Contains(t));
            if (mime is null) { started.TrySetResult((-1, "the clipboard holds no text", null)); return; }
            var (readEnd, writeEnd) = Pipe();
            if (readEnd < 0) { started.TrySetResult((-1, "pipe failed", null)); return; }
            _c.Send(offer, _p.OfferReceive, new WireWriter().String(mime).Fd(writeEnd));
            Libc.close(writeEnd);
            started.TrySetResult((readEnd, null, null));
        });
        var (fd, error, own) = await started.Task.WaitAsync(budget, ct).ConfigureAwait(false);
        if (own is not null) return Evidence<string>.Known(own);
        if (error is not null) return Evidence<string>.Absent(error);
        try { return await Task.Run(() => ReadAll(fd, budget), ct).ConfigureAwait(false); }
        finally { Libc.close(fd); }
    }

    public async Task<bool> WriteAsync(string text, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            if (_source != 0) { _c.Send(_source, _p.SourceDestroy, new WireWriter()); _source = 0; }
            _owned = Encoding.UTF8.GetBytes(text);
            _source = _c.NewId();
            var source = _source;
            _c.On(source, (ushort op, ref WireReader r) => OnSource(source, op, ref r));
            _c.Send(_manager, _p.CreateSource, new WireWriter().Uint(source));
            foreach (var t in TextTypes) _c.Send(source, _p.SourceOffer, new WireWriter().String(t));
            _c.Send(_device, _p.SetSelection, new WireWriter().Object(source));
            done.TrySetResult(_c.Error is null);
        });
        return await done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static unsafe (int Read, int Write) Pipe()
    {
        var fds = stackalloc int[2];
        return Libc.pipe2(fds, 0x80000) == 0 ? (fds[0], fds[1]) : (-1, -1); // O_CLOEXEC
    }

    private static unsafe Evidence<string> ReadAll(int fd, TimeSpan budget)
    {
        var bytes = new List<byte>();
        var buf = stackalloc byte[4096];
        var until = DateTime.UtcNow + budget;
        var pfd = new Libc.PollFd { Fd = fd, Events = 1 };
        while (true)
        {
            var left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) return Evidence<string>.Unknown("the clipboard's owner did not send the text in time");
            if (Libc.poll(&pfd, 1, left) <= 0) continue;
            var n = Libc.read(fd, buf, 4096);
            if (n < 0) return Evidence<string>.Unknown("the text could not be read");
            if (n == 0) return Evidence<string>.Known(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.AddRange(new ReadOnlySpan<byte>(buf, (int)n).ToArray());
        }
    }

    // ---------------------------------------------------------------- events (dispatching thread)

    private void OnDevice(ushort opcode, ref WireReader r)
    {
        if (opcode == _p.DataOffer)
        {
            var offer = r.Uint();
            _offers[offer] = [];
            _c.On(offer, (ushort op, ref WireReader a) => { if (op == _p.OfferMime) _offers[offer].Add(a.String()); });
        }
        else if (opcode == _p.Selection)
        {
            var offer = r.Uint();
            // The previous offer is done with (the protocol: destroy it when a new selection arrives).
            if (_selection is { } old && old != offer && _offers.Remove(old)) _c.Send(old, _p.OfferDestroy, new WireWriter());
            _selection = offer == 0 ? null : offer;
        }
    }

    private unsafe void OnSource(uint source, ushort opcode, ref WireReader r)
    {
        if (opcode == _p.Send)
        {
            r.String(); // the mime type: every offered type is the same UTF-8 text
            var fd = r.Fd();
            if (fd < 0) return;
            if (source == _source && _owned is { } text)
                fixed (byte* p = text)
                    for (var off = 0; off < text.Length;)
                    {
                        var n = Libc.write(fd, p + off, (nuint)(text.Length - off));
                        if (n <= 0) break;
                        off += (int)n;
                    }
            Libc.close(fd);
        }
        else if (opcode == _p.Cancelled)
        {
            // Another client took the clipboard.
            _c.Send(source, _p.SourceDestroy, new WireWriter());
            if (source == _source) { _source = 0; _owned = null; }
        }
    }

    private void Loop()
    {
        while (!_stop && _c.Error is null)
        {
            while (_work.TryTake(out var work)) work();
            _c.Dispatch(50);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(1));
        _c.Dispose();
    }
}
