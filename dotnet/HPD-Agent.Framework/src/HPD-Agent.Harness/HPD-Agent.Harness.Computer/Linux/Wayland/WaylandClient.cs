using System.Buffers.Binary;
using System.Text;
using W = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.WaylandProtocol;

namespace HPD.Agent.ToolHarness.Computer.Linux.Wayland;

/// <summary>A Wayland wire-protocol message being written: arguments are 32-bit words, strings and arrays padded to 4.</summary>
internal sealed class WireWriter
{
    private readonly List<byte> _b = [];
    public List<int> Fds { get; } = [];

    public WireWriter Uint(uint v) { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(s, v); _b.AddRange(s.ToArray()); return this; }
    public WireWriter Int(int v) => Uint(unchecked((uint)v));
    public WireWriter Fixed(double v) => Int((int)Math.Round(v * 256)); // 24.8 fixed point
    public WireWriter Object(uint id) => Uint(id);
    public WireWriter Fd(int fd) { Fds.Add(fd); return this; }

    public WireWriter String(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        Uint((uint)bytes.Length + 1);
        _b.AddRange(bytes);
        _b.Add(0);
        while (_b.Count % 4 != 0) _b.Add(0);
        return this;
    }

    public byte[] Message(uint objectId, ushort opcode)
    {
        var msg = new byte[8 + _b.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(msg, objectId);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4), ((uint)msg.Length << 16) | opcode);
        _b.CopyTo(msg, 8);
        return msg;
    }
}

/// <summary>A received event's arguments, read in order.</summary>
internal ref struct WireReader(ReadOnlySpan<byte> args, Queue<int> fds)
{
    private ReadOnlySpan<byte> _a = args;
    private readonly Queue<int> _fds = fds;

    public uint Uint() { var v = BinaryPrimitives.ReadUInt32LittleEndian(_a); _a = _a[4..]; return v; }
    public int Int() => unchecked((int)Uint());
    public double Fixed() => Int() / 256.0;
    public int Fd() => _fds.Count > 0 ? _fds.Dequeue() : -1;

    public string String()
    {
        var len = (int)Uint();
        if (len == 0) return "";
        var s = Encoding.UTF8.GetString(_a[..(len - 1)]);
        _a = _a[((len + 3) & ~3)..];
        return s;
    }

    public byte[] Array()
    {
        var len = (int)Uint();
        var a = _a[..len].ToArray();
        _a = _a[((len + 3) & ~3)..];
        return a;
    }
}

internal delegate void WaylandEvent(ushort opcode, ref WireReader args);

/// <summary>
/// A Wayland client over the wire protocol, written for the harness instead of binding libwayland-client: one
/// connection, object ids allocated here, events dispatched to per-object handlers, file descriptors carried with
/// SCM_RIGHTS. Synchronous: callers send requests, then <see cref="Roundtrip"/> until the compositor has answered.
/// Not thread-safe; the input and capture backends each own one and lock around it.
/// </summary>
internal sealed unsafe class WaylandClient : IDisposable
{
    public const uint Display = 1;

    private readonly int _fd;
    private uint _next = 2;
    private readonly Dictionary<uint, WaylandEvent> _handlers = [];
    private readonly Queue<int> _fds = new();
    private readonly List<byte> _in = [];

    /// <summary>The globals the registry announced: name, interface, version.</summary>
    public List<(uint Name, string Interface, uint Version)> Globals { get; } = [];

    public string? Error { get; private set; }

    private WaylandClient(int fd) => _fd = fd;

    /// <summary>Connects to $WAYLAND_DISPLAY (relative to $XDG_RUNTIME_DIR unless absolute) and reads the registry; null when there is no compositor.</summary>
    public static WaylandClient? Connect()
    {
        var display = System.Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (string.IsNullOrEmpty(display)) return null;
        var path = display.StartsWith('/') ? display : Path.Combine(System.Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "", display);
        var fd = Libc.socket(Libc.AfUnix, Libc.SockStream | Libc.SockCloexec, 0);
        if (fd < 0) return null;
        var addr = new byte[110]; // struct sockaddr_un
        BinaryPrimitives.WriteUInt16LittleEndian(addr, Libc.AfUnix);
        var p = Encoding.UTF8.GetBytes(path);
        if (p.Length > 107) { Libc.close(fd); return null; }
        p.CopyTo(addr, 2);
        fixed (byte* a = addr)
            if (Libc.connect(fd, a, (uint)(2 + p.Length + 1)) != 0) { Libc.close(fd); return null; }
        var c = new WaylandClient(fd);
        c._handlers[Display] = c.OnDisplay;
        var registry = c.NewId();
        c.On(registry, c.OnRegistry);
        c.Send(Display, W.WlDisplay.Request.GetRegistry, new WireWriter().Uint(registry));
        c._registry = registry;
        return c.Roundtrip(TimeSpan.FromSeconds(3)) ? c : null;
    }

    private uint _registry;

    public uint NewId() => _next++;

    public void On(uint id, WaylandEvent handler) => _handlers[id] = handler;

    /// <summary>Binds a global by interface (the highest version up to <paramref name="version"/>); 0 when absent.</summary>
    public uint Bind(string iface, uint version)
    {
        foreach (var g in Globals)
            if (g.Interface == iface)
            {
                var id = NewId();
                // wl_registry.bind(name, new_id: interface string, version, id)
                Send(_registry, W.WlRegistry.Request.Bind, new WireWriter().Uint(g.Name).String(iface).Uint(Math.Min(version, g.Version)).Uint(id));
                return id;
            }
        return 0;
    }

    public bool Has(string iface) => Globals.Any(g => g.Interface == iface);

    public void Send(uint objectId, ushort opcode, WireWriter args)
    {
        var msg = args.Message(objectId, opcode);
        fixed (byte* m = msg)
        {
            var iov = new Libc.IoVec { Base = m, Len = (nuint)msg.Length };
            var hdr = new Libc.MsgHdr { Iov = &iov, IovLen = 1 };
            var fds = args.Fds;
            var control = stackalloc byte[Libc.CmsgHeader + Math.Max(8, fds.Count * 4 + 4)];
            if (fds.Count > 0)
            {
                var len = Libc.CmsgHeader + fds.Count * 4;
                *(nuint*)control = (nuint)len;
                *(int*)(control + 8) = Libc.SolSocket;
                *(int*)(control + 12) = Libc.ScmRights;
                for (var i = 0; i < fds.Count; i++) *(int*)(control + Libc.CmsgHeader + i * 4) = fds[i];
                hdr.Control = control;
                hdr.ControlLen = (nuint)((len + 7) & ~7);
            }
            if (Libc.sendmsg(_fd, &hdr, 0) < 0) throw new IOException($"wayland: sendmsg failed (errno {Libc.Errno})");
        }
    }

    /// <summary>wl_display.sync, dispatching events until its callback fires; false on a protocol error or timeout.</summary>
    public bool Roundtrip(TimeSpan timeout)
    {
        var done = false;
        var cb = NewId();
        On(cb, (ushort _, ref WireReader _) => done = true);
        Send(Display, W.WlDisplay.Request.Sync, new WireWriter().Uint(cb));
        var until = DateTime.UtcNow + timeout;
        while (!done && Error is null)
        {
            var left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) break;
            Dispatch(left);
        }
        _handlers.Remove(cb);
        return done && Error is null;
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for data, then handles every complete message.</summary>
    public void Dispatch(int timeoutMs)
    {
        var pfd = new Libc.PollFd { Fd = _fd, Events = Libc.PollIn };
        if (Libc.poll(&pfd, 1, timeoutMs) <= 0) return;
        var buf = new byte[4096];
        var control = stackalloc byte[256];
        fixed (byte* b = buf)
        {
            var iov = new Libc.IoVec { Base = b, Len = (nuint)buf.Length };
            var hdr = new Libc.MsgHdr { Iov = &iov, IovLen = 1, Control = control, ControlLen = 256 };
            var n = Libc.recvmsg(_fd, &hdr, Libc.MsgDontwait);
            if (n <= 0) { if (n == 0) Error ??= "the compositor closed the connection"; return; }
            // Every SCM_RIGHTS descriptor, in order.
            for (var off = 0; hdr.ControlLen > 0 && off + Libc.CmsgHeader <= (int)hdr.ControlLen;)
            {
                var len = (int)*(nuint*)(control + off);
                if (len < Libc.CmsgHeader) break;
                if (*(int*)(control + off + 8) == Libc.SolSocket && *(int*)(control + off + 12) == Libc.ScmRights)
                    for (var i = 0; i < (len - Libc.CmsgHeader) / 4; i++) _fds.Enqueue(*(int*)(control + off + Libc.CmsgHeader + i * 4));
                off += (len + 7) & ~7;
            }
            _in.AddRange(buf.AsSpan(0, (int)n).ToArray());
        }
        while (_in.Count >= 8)
        {
            var head = _in.GetRange(0, 8).ToArray();
            var obj = BinaryPrimitives.ReadUInt32LittleEndian(head);
            var word = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            var size = (int)(word >> 16);
            if (size < 8 || _in.Count < size) break;
            var args = _in.GetRange(8, size - 8).ToArray();
            _in.RemoveRange(0, size);
            if (_handlers.TryGetValue(obj, out var h))
            {
                var r = new WireReader(args, _fds);
                h((ushort)(word & 0xFFFF), ref r);
            }
        }
    }

    private void OnDisplay(ushort opcode, ref WireReader r)
    {
        if (opcode == W.WlDisplay.Event.Error) // object_id, code, message
        {
            var obj = r.Uint();
            var code = r.Uint();
            Error = $"protocol error on object {obj}, code {code}: {r.String()}";
        }
    }

    private void OnRegistry(ushort opcode, ref WireReader r)
    {
        if (opcode == W.WlRegistry.Event.Global) Globals.Add((r.Uint(), r.String(), r.Uint())); // name, interface, version
        else if (opcode == W.WlRegistry.Event.GlobalRemove) { var name = r.Uint(); Globals.RemoveAll(g => g.Name == name); }
    }

    public void Dispose() => Libc.close(_fd);
}
