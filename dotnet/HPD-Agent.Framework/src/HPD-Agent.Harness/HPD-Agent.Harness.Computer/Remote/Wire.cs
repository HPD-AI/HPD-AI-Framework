using System.Buffers;
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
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
/// In a payload an int takes 7 bits a byte, and a string is written once: later it is its number in the frame.
/// </summary>
internal static class Frames
{
    public const int MaxFrame = 64 * 1024 * 1024;
    /// <summary>Both sides must have the same. Raise it with any change to the layout or to an enum that is sent (WireContractTests).</summary>
    public const uint Version = 25;

    /// <summary>The bytes before the payload, which a <see cref="WireOut"/> leaves free at its start.</summary>
    public const int Head = 4 + 1 + 4 + 2;

    /// <summary>Sends the payload as one frame. The payload is used up: its buffer goes back to the pool.</summary>
    public static async Task WriteAsync(Stream s, SemaphoreSlim gate, FrameKind kind, uint id, Op op, WireOut payload, CancellationToken ct)
    {
        var frame = payload.Buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Span, (uint)frame.Length - 4);
        frame.Span[4] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Span[5..], id);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.Span[9..], (ushort)op);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await s.WriteAsync(frame, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
        payload.Return();
    }

    /// <summary>The next frame, or null at end of stream.</summary>
    public static async Task<(FrameKind Kind, uint Id, Op Op, WireIn Payload)?> ReadAsync(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        if (!await FillAsync(s, len, ct).ConfigureAwait(false)) return null;
        var n = BinaryPrimitives.ReadUInt32LittleEndian(len);
        if (n < 7 || n > MaxFrame) throw new InvalidDataException($"bad frame length {n}");
        var body = GC.AllocateUninitializedArray<byte>((int)n);
        if (!await FillAsync(s, body, ct).ConfigureAwait(false)) throw new EndOfStreamException("truncated frame");
        return ((FrameKind)body[0], BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1)), (Op)BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(5)), new WireIn(body, 7));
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
    private byte[] _bytes = ArrayPool<byte>.Shared.Rent(256);
    private int _end = Frames.Head;
    private Dictionary<string, int>? _strings;

    /// <summary>The room for a frame's head and what was written after it.</summary>
    public Memory<byte> Buffer => _bytes.AsMemory(0, _end);

    public byte[] ToArray() => _bytes[Frames.Head.._end];

    /// <summary>Gives the buffer back; nothing may be written after it.</summary>
    public void Return()
    {
        ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = [];
    }

    private Span<byte> Next(int count)
    {
        if (_bytes.Length - _end < count)
        {
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(_bytes.Length * 2, _end + count));
            _bytes.AsSpan(0, _end).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = larger;
        }
        return _bytes.AsSpan((_end += count) - count, count);
    }

    public WireOut Bool(bool v) => Byte(v ? (byte)1 : (byte)0);
    public WireOut Byte(byte v) { Next(1)[0] = v; return this; }

    public WireOut Int(int v)
    {
        var rest = (uint)v;
        for (; rest > 0x7F; rest >>= 7) Byte((byte)(rest | 0x80));
        return Byte((byte)rest);
    }

    public WireOut Long(long v) { BinaryPrimitives.WriteInt64LittleEndian(Next(8), v); return this; }
    public WireOut Double(double v) { BinaryPrimitives.WriteDoubleLittleEndian(Next(8), v); return this; }

    /// <summary>A string's number in the frame, from 1; 0 comes before one not yet written.</summary>
    public WireOut Str(string v)
    {
        ref var number = ref CollectionsMarshal.GetValueRefOrAddDefault(_strings ??= new(StringComparer.Ordinal), v, out var written);
        if (written) return Int(number);
        number = _strings.Count;
        var count = Encoding.UTF8.GetByteCount(v);
        Int(0).Int(count);
        Encoding.UTF8.GetBytes(v, Next(count));
        return this;
    }

    public WireOut NStr(string? v) { Bool(v is not null); return v is null ? this : Str(v); }
    public WireOut NInt(int? v) { Bool(v.HasValue); return v is { } x ? Int(x) : this; }
    public WireOut Bytes(ReadOnlySpan<byte> v) { Int(v.Length); v.CopyTo(Next(v.Length)); return this; }
    public WireOut Ms(TimeSpan v) => Long((long)v.TotalMilliseconds);
    public WireOut Deadline(Deadline d) => Ms(d.Remaining);

    /// <summary>The items; none for null.</summary>
    public WireOut List<T>(IReadOnlyCollection<T>? items, Action<WireOut, T> each)
    {
        Int(items?.Count ?? 0);
        foreach (var i in items ?? []) each(this, i);
        return this;
    }

    public WireOut Ev<T>(Evidence<T> e, Action<WireOut, T> value)
    {
        Byte((byte)e.Kind);
        if (e.IsKnown) value(this, e.Value!);
        else NStr(e.Reason);
        return this;
    }

    public WireOut Rect(Rect r) => Double(r.X).Double(r.Y).Double(r.Width).Double(r.Height);
    public WireOut Window(WindowId w) => Str(w.Value);
    public WireOut NWindow(WindowId? w) { Bool(w.HasValue); if (w is { } x) Window(x); return this; }

    public WireOut Identity(ElementIdentity i) =>
        Window(i.Window).Str(i.NativeId).List(i.Fields, (o, kv) => o.Str(kv.Key).Str(kv.Value));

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
        NIdentity(s.Root).Bool(s.Roles is not null).List(s.Roles, (o, x) => o.Int((int)x)).NStr(s.Name).Bool(s.NameExact)
            .Bool(s.States is not null).List(s.States, (o, x) => o.Int((int)x)).Int(s.Limit).Int(s.MaxNodes)
            .Bool(s.Properties is not null).List(s.Properties, (o, x) => o.Int((int)x));

    public WireOut SearchResult(SearchResult r) =>
        Window(r.Window).List(r.Matches, (o, n) => o.Node(n)).Int(r.Total).Bool(r.Complete).NStr(r.IncompleteReason).Str(r.Route);

    /// <summary>Each set of states as the bits of its members.</summary>
    public WireOut States(StateResolution s) => Long(Bits(s.Present)).Long(Bits(s.Unknown)).Long(Bits(s.Hooks));

    private static long Bits(IReadOnlySet<State> states)
    {
        var bits = 0L;
        foreach (var s in states) bits |= 1L << (int)s;
        return bits;
    }

    public WireOut Node(ObservedNode n)
    {
        Int(n.Index).NInt(n.Parent).Int(n.Depth);
        Int((int)n.Role.Role).NStr(n.Role.Variant).Bool(n.Role.Matched).Bool(n.Role.SkippedUnknown).Bool(n.Role.Unproven);
        States(n.States);
        Ev(n.Name, (o, v) => o.Str(v)).Ev(n.Description, (o, v) => o.Str(v)).Ev(n.Bounds, (o, v) => o.Rect(v));
        Identity(n.Identity).NStr(n.NativeRole).NStr(n.NativeSubrole);
        List(n.NativeDetail, (o, kv) => o.Str(kv.Key).List(kv.Value, (o2, s) => o2.Str(s)));
        Properties(n.Properties).Bool(n.Unwalked is not null);
        return n.Unwalked is { } cut ? Str(cut.Kind).NInt(cut.Children).Str(cut.Detail) : this;
    }

    public WireOut Properties(IReadOnlyDictionary<Property, Evidence<string>> p) =>
        List(p, (o, kv) => o.Int((int)kv.Key).Ev(kv.Value, (o2, v) => o2.Str(v)));

    public WireOut WindowState(WindowState s) =>
        Ev(s.Exists, (o, v) => o.Bool(v)).Ev(s.Minimized, (o, v) => o.Bool(v)).Ev(s.Maximized, (o, v) => o.Bool(v)).Ev(s.Frame, (o, v) => o.Rect(v)).Ev(s.Foreground, (o, v) => o.Bool(v));

    public WireOut Point(ScreenPoint p) => Double(p.X).Double(p.Y).Str(p.CaptureId);

    public WireOut Input(InputRequest r)
    {
        switch (r)
        {
            case KeyChordInput k: Byte(1).List(k.Modifiers, (o, m) => o.Int((int)m)).Int((int)k.Key).NIdentity(k.Field).Int(k.Taps); break;
            case TextInput t: Byte(2).Str(t.Text).NIdentity(t.Field).Bool(t.CaughtUp); break;
            case ClickInput c: Byte(3).Point(c.Point).Int((int)c.Button).Int(c.Count).List(c.Modifiers, (o, m) => o.Int((int)m)); break;
            case ScrollInput s: Byte(4).Point(s.Point).Int(s.NotchesX).Int(s.NotchesY).List(s.Modifiers, (o, m) => o.Int((int)m)); break;
            case HoverInput h: Byte(6).Point(h.Point); break;
            case DragInput d:
                Byte(5).List(d.Path, (o, p) => o.Point(p)).Int((int)d.Button).List(d.Modifiers, (o, m) => o.Int((int)m)).Bool(d.Duration.HasValue);
                if (d.Duration is { } dur) Ms(dur);
                break;
            default: throw new NotSupportedException($"input {r.GetType().Name} has no wire form");
        }
        return this;
    }
}

/// <summary>Reads what <see cref="WireOut"/> wrote.</summary>
internal sealed class WireIn(byte[] data, int at = 0)
{
    private readonly List<string> _strings = [];
    private readonly Dictionary<(long, long, long), StateResolution> _states = [];

    private ReadOnlySpan<byte> Next(int count)
    {
        if (count < 0 || count > data.Length - at) throw new EndOfStreamException("truncated payload");
        return data.AsSpan((at += count) - count, count);
    }

    public bool Bool() => Byte() != 0;
    public byte Byte() => Next(1)[0];

    public int Int()
    {
        var v = 0u;
        for (var shift = 0; ; shift += 7)
        {
            var b = Byte();
            v |= (b & 0x7Fu) << shift;
            if (b < 0x80) return (int)v;
        }
    }

    public long Long() => BinaryPrimitives.ReadInt64LittleEndian(Next(8));
    public double Double() => BinaryPrimitives.ReadDoubleLittleEndian(Next(8));

    public string Str()
    {
        if (Int() is not 0 and var number) return _strings[number - 1];
        var s = Encoding.UTF8.GetString(Next(Int()));
        _strings.Add(s);
        return s;
    }

    public string? NStr() => Bool() ? Str() : null;
    public int? NInt() => Bool() ? Int() : null;

    /// <summary>The bytes where they arrived, not a copy.</summary>
    public ReadOnlyMemory<byte> Bytes()
    {
        var count = Next(Int()).Length;
        return data.AsMemory(at - count, count);
    }

    public TimeSpan Ms() => TimeSpan.FromMilliseconds(Long());
    public Deadline Deadline() => Computer.Deadline.After(Ms());

    public List<T> List<T>(Func<WireIn, T> each)
    {
        var n = Int();
        if (n < 0 || n > 10_000_000) throw new InvalidDataException("bad list length");
        var l = new List<T>(n);
        for (var i = 0; i < n; i++) l.Add(each(this));
        return l;
    }

    private IReadOnlyDictionary<TKey, TValue> Map<TKey, TValue>(Func<WireIn, TKey> key, Func<WireIn, TValue> value, IEqualityComparer<TKey>? comparer = null) where TKey : notnull
    {
        var n = Int();
        if (n == 0) return ReadOnlyDictionary<TKey, TValue>.Empty;
        var map = new Dictionary<TKey, TValue>(n, comparer);
        for (var i = 0; i < n; i++) map.Add(key(this), value(this));
        return map;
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
        new(Window(), Str(), Map(r => r.Str(), r => r.Str(), StringComparer.Ordinal));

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

    /// <summary>Elements in the same states share one resolution.</summary>
    public StateResolution States()
    {
        var bits = (Long(), Long(), Long());
        return _states.TryGetValue(bits, out var known) ? known : _states[bits] = new(Set(bits.Item1), Set(bits.Item2), Set(bits.Item3));
    }

    private static HashSet<State> Set(long bits)
    {
        var set = new HashSet<State>();
        for (; bits != 0; bits &= bits - 1) set.Add((State)BitOperations.TrailingZeroCount(bits));
        return set;
    }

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
        var detail = Map(r => r.Str(), r => (IReadOnlyList<string>)r.List(r2 => r2.Str()), StringComparer.Ordinal);
        var properties = Properties();
        WalkCut? cut = Bool() ? new WalkCut(Str(), NInt(), Str()) : null;
        return new ObservedNode(index, parent, depth, role, states, name, description, bounds, identity, nativeRole, nativeSubrole, detail, properties) { Unwalked = cut };
    }

    public IReadOnlyDictionary<Property, Evidence<string>> Properties() =>
        Map(r => (Property)r.Int(), r => r.Ev(r2 => r2.Str()));

    public WindowState WindowState() =>
        new(Ev(r => r.Bool()), Ev(r => r.Bool()), Ev(r => r.Bool()), Ev(r => r.Rect()), Ev(r => r.Bool()));

    public ScreenPoint Point() => new(Double(), Double(), Str());

    public InputRequest Input() => Byte() switch
    {
        1 => new KeyChordInput(List(r => (Modifier)r.Int()), (Key)Int()) { Field = NIdentity(), Taps = Int() },
        2 => new TextInput(Str()) { Field = NIdentity(), CaughtUp = Bool() },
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
