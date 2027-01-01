namespace HPD.ML.DataSources;

using System.Buffers;
using System.Text;

/// <summary>Writes Thrift's compact protocol. Fields of a struct are written in the order of their numbers.</summary>
internal sealed class ThriftWriter
{
    private readonly ArrayBufferWriter<byte> _bytes = new();
    private readonly Stack<int> _last = new();
    private int _field;

    public ReadOnlySpan<byte> Written => _bytes.WrittenSpan;

    public void Clear()
    {
        _bytes.Clear();
        _last.Clear();
        _field = 0;
    }

    private void Byte(byte value)
    {
        _bytes.GetSpan(1)[0] = value;
        _bytes.Advance(1);
    }

    private void Varint(ulong value)
    {
        for (; value >= 0x80; value >>= 7)
            Byte((byte)(value | 0x80));
        Byte((byte)value);
    }

    private void Zigzag(long value) => Varint((ulong)((value << 1) ^ (value >> 63)));

    private void Header(int id, byte type)
    {
        int delta = id - _field;
        if (delta is > 0 and <= 15)
            Byte((byte)(delta << 4 | type));
        else
        {
            Byte(type);
            Zigzag(id);
        }
        _field = id;
    }

    public void Bool(int id, bool value) => Header(id, value ? Thrift.True : Thrift.False);

    public void I8(int id, sbyte value)
    {
        Header(id, Thrift.I8);
        Byte((byte)value);
    }

    public void I32(int id, int value)
    {
        Header(id, Thrift.I32);
        Zigzag(value);
    }

    public void I64(int id, long value)
    {
        Header(id, Thrift.I64);
        Zigzag(value);
    }

    public void Binary(int id, ReadOnlySpan<byte> value)
    {
        Header(id, Thrift.Binary);
        Value(value);
    }

    public void Text(int id, string value) => Binary(id, Encoding.UTF8.GetBytes(value));

    /// <summary>A binary element of a list.</summary>
    public void Value(ReadOnlySpan<byte> value)
    {
        Varint((ulong)value.Length);
        _bytes.Write(value);
    }

    public void Value(string value) => Value(Encoding.UTF8.GetBytes(value));

    /// <summary>A number element of a list.</summary>
    public void Value(long value) => Zigzag(value);

    /// <summary>A yes or no element of a list.</summary>
    public void Value(bool value) => Byte(value ? Thrift.True : Thrift.False);

    /// <summary>Starts a field that is a list; its elements follow.</summary>
    public void List(int id, byte type, int count)
    {
        Header(id, Thrift.List);
        if (count < 15)
            Byte((byte)(count << 4 | type));
        else
        {
            Byte((byte)(0xF0 | type));
            Varint((ulong)count);
        }
    }

    /// <summary>Starts a field that is a struct.</summary>
    public void Struct(int id)
    {
        Header(id, Thrift.Struct);
        Begin();
    }

    /// <summary>Starts a struct that is an element of a list.</summary>
    public void Begin()
    {
        _last.Push(_field);
        _field = 0;
    }

    public void End()
    {
        Byte(0);
        _field = _last.Pop();
    }

    /// <summary>Ends the outermost struct.</summary>
    public void Stop() => Byte(0);
}
