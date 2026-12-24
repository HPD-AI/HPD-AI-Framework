using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Remote;

/// <summary>Frame kinds on the wire.</summary>
internal enum FrameKind : byte { Request = 1, Response = 2, Event = 3 }

/// <summary>Operations, one per interface member. Numbers are the wire contract: append, never renumber.</summary>
internal enum Op : ushort
{
    Hello = 1,
    ListWindows = 2,
    ReadTree = 3,
    Resolve = 4,
    Perform = 5,
    ReadProperties = 6,
    ReadTable = 7,
    Text = 8,
    Subscribe = 9,
    Unsubscribe = 10,
    SendInput = 11,
    Capture = 12,
    Find = 13,
    Focused = 14,
    MenuBar = 15,
    WindowRun = 16,
    WindowRead = 17,
    ClipboardRead = 18,
    ClipboardWrite = 19,
    Cell = 20,
    DocumentsWritten = 21,
    Reaches = 22,
}

/// <summary>
/// A frame: <c>u32 length</c> (of everything after it), <c>u8 kind</c>, <c>u32 id</c>, <c>u16 op</c>, payload. A response
/// payload starts with <c>u8 status</c> (0 ok, 1 error + message). Little-endian throughout. At most 64 MiB a frame.
/// </summary>
internal static class Frames
{
    public const int MaxFrame = 64 * 1024 * 1024;
    /// <summary>Both sides must have the same. Raise it with any change to the layout or to an enum that is sent (WireContractTests).</summary>
    public const uint Version = 17;

    public static async Task WriteAsync(Stream s, SemaphoreSlim gate, FrameKind kind, uint id, Op op, byte[] payload, CancellationToken ct)
    {
        var head = new byte[4 + 1 + 4 + 2];
        BitConverter.TryWriteBytes(head.AsSpan(0, 4), (uint)(1 + 4 + 2 + payload.Length));
        head[4] = (byte)kind;
        BitConverter.TryWriteBytes(head.AsSpan(5, 4), id);
        BitConverter.TryWriteBytes(head.AsSpan(9, 2), (ushort)op);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await s.WriteAsync(head, ct).ConfigureAwait(false);
            await s.WriteAsync(payload, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    /// <summary>The next frame, or null at end of stream.</summary>
    public static async Task<(FrameKind Kind, uint Id, Op Op, byte[] Payload)?> ReadAsync(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        if (!await FillAsync(s, len, ct).ConfigureAwait(false)) return null;
        var n = BitConverter.ToUInt32(len);
        if (n < 7 || n > MaxFrame) throw new InvalidDataException($"bad frame length {n}");
        var body = new byte[n];
        if (!await FillAsync(s, body, ct).ConfigureAwait(false)) throw new EndOfStreamException("truncated frame");
        return ((FrameKind)body[0], BitConverter.ToUInt32(body, 1), (Op)BitConverter.ToUInt16(body, 5), body[7..]);
    }

    private static async Task<bool> FillAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(got), ct).ConfigureAwait(false);
            if (n == 0) return got == 0 ? false : throw new EndOfStreamException("truncated frame");
            got += n;
        }
        return true;
    }
}

/// <summary>Writes the harness types. Every Write has a matching Read in <see cref="WireIn"/>.</summary>
internal sealed class WireOut
{
    private readonly MemoryStream _m = new();
    private readonly BinaryWriter _w;

    public WireOut() => _w = new BinaryWriter(_m, Encoding.UTF8);

    public byte[] ToArray() { _w.Flush(); return _m.ToArray(); }

    public WireOut Bool(bool v) { _w.Write(v); return this; }
    public WireOut Byte(byte v) { _w.Write(v); return this; }
    public WireOut Int(int v) { _w.Write(v); return this; }
    public WireOut Long(long v) { _w.Write(v); return this; }
    public WireOut Double(double v) { _w.Write(v); return this; }
    public WireOut Str(string v) { _w.Write(v); return this; }
    public WireOut NStr(string? v) { _w.Write(v is not null); if (v is not null) _w.Write(v); return this; }
    public WireOut NInt(int? v) { _w.Write(v.HasValue); if (v.HasValue) _w.Write(v.Value); return this; }
    public WireOut Bytes(ReadOnlySpan<byte> v) { _w.Write(v.Length); _w.Write(v); return this; }
    public WireOut Ms(TimeSpan v) { _w.Write((long)v.TotalMilliseconds); return this; }
    public WireOut Deadline(Deadline d) => Ms(d.Remaining);

    public WireOut List<T>(IReadOnlyCollection<T> items, Action<WireOut, T> each)
    {
        _w.Write(items.Count);
        foreach (var i in items) each(this, i);
        return this;
    }

    public WireOut Ev<T>(Evidence<T> e, Action<WireOut, T> value)
    {
        _w.Write((byte)e.Kind);
        if (e.IsKnown) value(this, e.Value!);
        else NStr(e.Reason);
        return this;
    }

    public WireOut Rect(Rect r) => Double(r.X).Double(r.Y).Double(r.Width).Double(r.Height);
    public WireOut Window(WindowId w) => Str(w.Value);
    public WireOut NWindow(WindowId? w) { Bool(w.HasValue); if (w is { } x) Window(x); return this; }

    public WireOut Identity(ElementIdentity i) =>
        Window(i.Window).Str(i.NativeId).List(i.Fields.ToArray(), (o, kv) => o.Str(kv.Key).Str(kv.Value));

    public WireOut NIdentity(ElementIdentity? i) { Bool(i is not null); if (i is not null) Identity(i); return this; }

    public WireOut Outcome(Outcome o)
    {
        Int((int)o.Delivery).Int((int)o.Effect).Str(o.Route).List(o.Evidence, (w, e) => w.Str(e.Kind).Str(e.Detail));
        Bool(o.Refusal.HasValue);
        if (o.Refusal is { } r) Int((int)r);
        NStr(o.Hint).Bool(o.Count.HasValue);
        if (o.Count is { } c) Int(c.Arrived).Int(c.Of);
        Bool(o.Committed.HasValue);
        if (o.Committed is { } cs) Int((int)cs);
        Bool(o.Typing.HasValue);
        if (o.Typing is { } t) Int((int)t);
        return this;
    }

    public WireOut Search(ElementSearch s) =>
        NIdentity(s.Root).Bool(s.Roles is not null).List(s.Roles?.ToArray() ?? [], (o, x) => o.Int((int)x)).NStr(s.Name).Bool(s.NameExact)
            .Bool(s.States is not null).List(s.States?.ToArray() ?? [], (o, x) => o.Int((int)x)).Int(s.Limit).Int(s.MaxNodes)
            .Bool(s.Properties is not null).List(s.Properties?.ToArray() ?? [], (o, x) => o.Int((int)x));

    public WireOut SearchResult(SearchResult r) =>
        Window(r.Window).List(r.Matches, (o, n) => o.Node(n)).Int(r.Total).Bool(r.Complete).NStr(r.IncompleteReason).Str(r.Route);

    public WireOut States(StateResolution s) =>
        List(s.Present.ToArray(), (o, x) => o.Int((int)x)).List(s.Unknown.ToArray(), (o, x) => o.Int((int)x)).List(s.Hooks.ToArray(), (o, x) => o.Int((int)x));

    public WireOut Node(ObservedNode n)
    {
        Int(n.Index).NInt(n.Parent).Int(n.Depth);
        Int((int)n.Role.Role).NStr(n.Role.Variant).Bool(n.Role.Matched).Bool(n.Role.SkippedUnknown).Bool(n.Role.Unproven);
        States(n.States);
        Ev(n.Name, (o, v) => o.Str(v)).Ev(n.Description, (o, v) => o.Str(v)).Ev(n.Bounds, (o, v) => o.Rect(v));
        Identity(n.Identity).NStr(n.NativeRole).NStr(n.NativeSubrole);
        List(n.NativeDetail.ToArray(), (o, kv) => o.Str(kv.Key).List(kv.Value.ToArray(), (o2, s) => o2.Str(s)));
        Properties(n.Properties).Bool(n.Unwalked is not null);
        return n.Unwalked is { } cut ? Str(cut.Kind).NInt(cut.Children).Str(cut.Detail) : this;
    }

    public WireOut Properties(IReadOnlyDictionary<Property, Evidence<string>> p) =>
        List(p.ToArray(), (o, kv) => o.Int((int)kv.Key).Ev(kv.Value, (o2, v) => o2.Str(v)));

    public WireOut WindowState(WindowState s) =>
        Ev(s.Exists, (o, v) => o.Bool(v)).Ev(s.Minimized, (o, v) => o.Bool(v)).Ev(s.Maximized, (o, v) => o.Bool(v)).Ev(s.Frame, (o, v) => o.Rect(v)).Ev(s.Foreground, (o, v) => o.Bool(v));

    public WireOut Point(ScreenPoint p) => Double(p.X).Double(p.Y).Str(p.CaptureId);

    public WireOut Input(InputRequest r)
    {
        switch (r)
        {
            case KeyChordInput k: Byte(1).List(k.Modifiers, (o, m) => o.Int((int)m)).Int((int)k.Key).NIdentity(k.Field).Int(k.Taps); break;
            case TextInput t: Byte(2).Str(t.Text).NIdentity(t.Field); break;
            case ClickInput c: Byte(3).Point(c.Point).Int((int)c.Button).Int(c.Count).List(c.Modifiers ?? [], (o, m) => o.Int((int)m)); break;
            case ScrollInput s: Byte(4).Point(s.Point).Int(s.NotchesX).Int(s.NotchesY).List(s.Modifiers ?? [], (o, m) => o.Int((int)m)); break;
            case HoverInput h: Byte(6).Point(h.Point); break;
            case DragInput d:
                Byte(5).List(d.Path, (o, p) => o.Point(p)).Int((int)d.Button).List(d.Modifiers ?? [], (o, m) => o.Int((int)m)).Bool(d.Duration.HasValue);
                if (d.Duration is { } dur) Ms(dur);
                break;
            default: throw new NotSupportedException($"input {r.GetType().Name} has no wire form");
        }
        return this;
    }
}

/// <summary>Reads what <see cref="WireOut"/> wrote.</summary>
internal sealed class WireIn(byte[] data)
{
    private readonly BinaryReader _r = new(new MemoryStream(data), Encoding.UTF8);

    public bool Bool() => _r.ReadBoolean();
    public byte Byte() => _r.ReadByte();
    public int Int() => _r.ReadInt32();
    public long Long() => _r.ReadInt64();
    public double Double() => _r.ReadDouble();
    public string Str() => _r.ReadString();
    public string? NStr() => _r.ReadBoolean() ? _r.ReadString() : null;
    public int? NInt() => _r.ReadBoolean() ? _r.ReadInt32() : null;
    public byte[] Bytes() => _r.ReadBytes(_r.ReadInt32());
    public TimeSpan Ms() => TimeSpan.FromMilliseconds(_r.ReadInt64());
    public Deadline Deadline() => Computer.Deadline.After(Ms());

    public List<T> List<T>(Func<WireIn, T> each)
    {
        var n = Int();
        if (n < 0 || n > 10_000_000) throw new InvalidDataException("bad list length");
        var l = new List<T>(n);
        for (var i = 0; i < n; i++) l.Add(each(this));
        return l;
    }

    public Evidence<T> Ev<T>(Func<WireIn, T> value) => (EvidenceKind)Byte() switch
    {
        EvidenceKind.Known => Evidence<T>.Known(value(this)),
        EvidenceKind.Absent => Evidence<T>.Absent(NStr()),
        _ => Evidence<T>.Unknown(NStr()),
    };

    public Rect Rect() => new(Double(), Double(), Double(), Double());
    public WindowId Window() => new(Str());
    public WindowId? NWindow() => Bool() ? Window() : null;

    public ElementIdentity? NIdentity() => Bool() ? Identity() : null;

    public ElementIdentity Identity() =>
        new(Window(), Str(), List(r => (r.Str(), r.Str())).ToDictionary(kv => kv.Item1, kv => kv.Item2, StringComparer.Ordinal));

    public Outcome Outcome()
    {
        var delivery = (Delivery)Int();
        var effect = (ActionEffect)Int();
        var route = Str();
        var evidence = List(r => new EvidenceItem(r.Str(), r.Str()));
        RefusalCode? refusal = Bool() ? (RefusalCode)Int() : null;
        var hint = NStr();
        PartialCount? count = Bool() ? new PartialCount(Int(), Int()) : null;
        CommitState? committed = Bool() ? (CommitState)Int() : null;
        TypingOutcome? typing = Bool() ? (TypingOutcome)Int() : null;
        return new Outcome(delivery, effect, route, evidence, refusal, hint, count, committed, typing);
    }

    public ElementSearch Search()
    {
        var root = NIdentity();
        var hasRoles = Bool();
        var roles = List(r => (Role)r.Int()).ToHashSet();
        var name = NStr();
        var exact = Bool();
        var hasStates = Bool();
        var states = List(r => (State)r.Int()).ToHashSet();
        var limit = Int();
        var maxNodes = Int();
        var hasProps = Bool();
        var props = List(r => (Property)r.Int()).ToHashSet();
        return new ElementSearch(root, hasRoles ? roles : null, name, exact, hasStates ? states : null, limit, maxNodes, hasProps ? props : null);
    }

    public SearchResult SearchResult()
    {
        var window = Window();
        var matches = List(r => r.Node());
        return new SearchResult(window, matches, Int(), Bool(), NStr(), Str());
    }

    public StateResolution States() =>
        new(List(r => (State)r.Int()).ToHashSet(), List(r => (State)r.Int()).ToHashSet(), List(r => (State)r.Int()).ToHashSet());

    public ObservedNode Node()
    {
        var index = Int();
        var parent = NInt();
        var depth = Int();
        var role = new RoleResolution((Role)Int(), NStr(), Bool(), Bool(), Bool());
        var states = States();
        var name = Ev(r => r.Str());
        var description = Ev(r => r.Str());
        var bounds = Ev(r => r.Rect());
        var identity = Identity();
        var nativeRole = NStr();
        var nativeSubrole = NStr();
        var detail = List(r => (r.Str(), (IReadOnlyList<string>)r.List(r2 => r2.Str()))).ToDictionary(kv => kv.Item1, kv => kv.Item2, StringComparer.Ordinal);
        var properties = Properties();
        WalkCut? cut = Bool() ? new WalkCut(Str(), NInt(), Str()) : null;
        return new ObservedNode(index, parent, depth, role, states, name, description, bounds, identity, nativeRole, nativeSubrole, detail, properties) { Unwalked = cut };
    }

    public IReadOnlyDictionary<Property, Evidence<string>> Properties() =>
        List(r => ((Property)r.Int(), r.Ev(r2 => r2.Str()))).ToDictionary(kv => kv.Item1, kv => kv.Item2);

    public WindowState WindowState() =>
        new(Ev(r => r.Bool()), Ev(r => r.Bool()), Ev(r => r.Bool()), Ev(r => r.Rect()), Ev(r => r.Bool()));

    public ScreenPoint Point() => new(Double(), Double(), Str());

    public InputRequest Input() => Byte() switch
    {
        1 => new KeyChordInput(List(r => (Modifier)r.Int()), (Key)Int()) { Field = NIdentity(), Taps = Int() },
        2 => new TextInput(Str()) { Field = NIdentity() },
        3 => new ClickInput(Point(), (PointerButton)Int(), Int(), List(r => (Modifier)r.Int())),
        4 => new ScrollInput(Point(), Int(), Int(), List(r => (Modifier)r.Int())),
        6 => new HoverInput(Point()),
        5 => DragOf(this),
        var k => throw new InvalidDataException($"unknown input kind {k}"),
    };

    private static DragInput DragOf(WireIn r)
    {
        var path = r.List(x => x.Point());
        var button = (PointerButton)r.Int();
        var modifiers = r.List(x => (Modifier)x.Int());
        TimeSpan? duration = r.Bool() ? r.Ms() : null;
        return new DragInput(path, button, duration, modifiers);
    }
}
