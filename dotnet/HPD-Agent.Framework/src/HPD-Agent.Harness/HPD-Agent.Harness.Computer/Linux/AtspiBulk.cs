using System.Text;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>What one object says of itself in <see cref="AtspiBulk"/>: the same answers its own calls give.</summary>
internal sealed class AtspiItem(string path, string parent, int index, int childCount, AtspiInterfaces interfaces, string name, uint role, string description, AtspiStates states)
{
    // Filled from the children's own entries: a slot for each, and how many entries claimed one.
    private readonly string?[]? _children = childCount is >= 0 and <= ushort.MaxValue ? new string?[childCount] : null;
    private int _claims;

    public string Path => path;
    public string Parent => parent;
    public AtspiInterfaces Interfaces => interfaces;
    public string Name => name;
    public uint Role => role;
    public string Description => description;
    public AtspiStates States => states;

    public void Claim(AtspiItem child, int at)
    {
        _claims++;
        if (_children is not null && at >= 0 && at < _children.Length) _children[at] = child.Path;
    }

    /// <summary>The children in order, when each place is held by exactly one entry; null: the object itself must be asked.</summary>
    public string?[]? Children => _children is not null && _claims == _children.Length && Array.TrueForAll(_children, c => c is not null) ? _children : null;

    public void ClaimIn(Dictionary<string, AtspiItem> all) { if (all.TryGetValue(parent, out var up) && up != this) up.Claim(this, index); }
}

/// <summary>
/// Every object an application has made accessible, in one message (org.a11y.atspi.Cache.GetItems; "cache" is the reader's,
/// the application fills the answer from its live objects when asked). An object that is not in it, and the children of a
/// container that manages them itself, are asked the usual way.
/// </summary>
internal static class AtspiBulk
{
    // Qt answers with another shape, and always with nothing in it.
    private static ReadOnlySpan<byte> Shape => "a((so)(so)(so)iiassusau)"u8;

    public static Task<Dictionary<string, AtspiItem>> ReadAsync(DBusConnection connection, string bus)
    {
        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(bus, "/org/a11y/atspi/cache", "org.a11y.atspi.Cache", "GetItems");
        return connection.CallMethodAsync(writer.CreateMessage(), static (Message m, object? _) => Read(m), null);
    }

    private static Dictionary<string, AtspiItem> Read(Message message)
    {
        var items = new Dictionary<string, AtspiItem>(StringComparer.Ordinal);
        if (!message.Signature.SequenceEqual(Shape)) return items;
        var r = message.GetBodyReader();
        var (application, parent) = ("", "");
        for (var end = r.ReadArrayStart(DBusType.Struct); r.HasNext(end);)
        {
            r.AlignStruct();
            var path = Reference(ref r, message.Sender, "");
            application = Reference(ref r, message.Sender, application);
            parent = Reference(ref r, message.Sender, parent); // siblings stand together: their parent is one string
            var (index, count) = (r.ReadInt32(), r.ReadInt32());
            var interfaces = default(AtspiInterfaces);
            for (var list = r.ReadArrayStart(DBusType.String); r.HasNext(list);) interfaces = interfaces.With(r.ReadStringAsSpan());
            var (name, role, description) = (r.ReadString(), r.ReadUInt32(), r.ReadString());
            ulong states = 0;
            var word = 0;
            for (var words = r.ReadArrayStart(DBusType.UInt32); r.HasNext(words); word += 32) states |= (ulong)r.ReadUInt32() << word;
            items[path] = new AtspiItem(path, parent, index, count, interfaces, name, role, description, new AtspiStates(states));
        }
        foreach (var item in items.Values) item.ClaimIn(items);
        return items;
    }

    /// <summary>An object's path, as the string <paramref name="last"/> when it is the same; empty for another application's object.</summary>
    private static string Reference(ref Reader r, ReadOnlySpan<byte> own, string last)
    {
        r.AlignStruct();
        var bus = r.ReadStringAsSpan();
        var path = r.ReadObjectPathAsSpan();
        return !bus.SequenceEqual(own) ? "" : Ascii.Equals(path, last) ? last : Encoding.ASCII.GetString(path);
    }
}
