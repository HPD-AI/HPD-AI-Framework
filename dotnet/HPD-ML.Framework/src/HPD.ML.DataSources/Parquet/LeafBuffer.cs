namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>An array that grows, and is filled again for the next row group without being taken again.</summary>
internal sealed class Appending<T> where T : unmanaged
{
    private T[] _array = [];

    public int Count { get; private set; }
    public long Capacity => (long)_array.Length * Unsafe.SizeOf<T>();
    public ReadOnlySpan<T> Written => _array.AsSpan(0, Count);
    public T this[int index] => _array[index];

    public Span<T> Extend(int count)
    {
        long needed = (long)Count + count;
        if (needed > _array.Length)
        {
            if (needed > Array.MaxLength)
                throw new InvalidOperationException("One row holds more values than a Parquet column chunk can be written with.");
            Array.Resize(ref _array, (int)Math.Max(needed, Math.Min(Math.Max(2L * _array.Length, 256), Array.MaxLength)));
        }
        var added = _array.AsSpan(Count, count);
        Count = (int)needed;
        return added;
    }

    public void Add(T value) => Extend(1)[0] = value;
    public void Append(ReadOnlySpan<T> values) => values.CopyTo(Extend(values.Length));
    public void Clear() => Count = 0;
}

/// <summary>
/// The levels and present values of one leaf column for the row group being gathered. Values are held as the file
/// stores them plain, except that booleans take a byte each.
/// </summary>
internal abstract class LeafBuffer
{
    public Appending<byte> Definitions { get; } = new();
    public Appending<byte> Repetitions { get; } = new();

    /// <summary>The definition level of a value that is there, and the deepest repetition.</summary>
    public required int MaxDefinition;
    public required int MaxRepetition;
    public required PhysicalType Physical;
    /// <summary>For a fixed-length byte array.</summary>
    public int TypeLength;

    public abstract int Values { get; }
    public virtual long Memory => Definitions.Capacity + Repetitions.Capacity;

    public virtual void Clear()
    {
        Definitions.Clear();
        Repetitions.Clear();
    }

    /// <summary>An entry without a value.</summary>
    public void AddLevels(int repetition, int definition)
    {
        if (MaxRepetition > 0)
            Repetitions.Add((byte)repetition);
        Definitions.Add((byte)definition);
    }

    /// <summary>Entries that all have a value: the first at the repetition level given, the others at <paramref name="then"/>.</summary>
    protected void AddPresent(int count, int repetition, int then)
    {
        if (count == 0)
            return;
        if (MaxRepetition > 0)
        {
            var levels = Repetitions.Extend(count);
            levels.Fill((byte)then);
            levels[0] = (byte)repetition;
        }
        Definitions.Extend(count).Fill((byte)MaxDefinition);
    }

    /// <summary>A value of a column that is not a vector, which is there.</summary>
    public abstract void Add(ColumnData column, int row, int repetition);

    /// <summary>
    /// Values <paramref name="from"/> to <paramref name="from"/> + <paramref name="count"/> of a column's block of
    /// values, all there.
    /// </summary>
    public virtual void AddRun(ColumnData column, int from, int count, int repetition, int then) => throw new NotSupportedException();

    // For the encoder.

    /// <summary>Negative, zero or positive, as the order of the type has them.</summary>
    public abstract int Compare(int a, int b);
    public virtual bool IsNaN(int value) => false;
    public virtual bool Floating => false;
    /// <summary>The plain encoding of the value without a length, which statistics and dictionaries hold.</summary>
    public abstract ReadOnlySpan<byte> Bytes(int value);
    /// <summary>The bytes that the values from..to take plain.</summary>
    public abstract long PlainBytes(int from, int to);
    /// <summary>Appends the values from..to, plain.</summary>
    public abstract void Plain(int from, int to, Appending<byte> into);
}

/// <summary>
/// Values of a fixed width: <typeparamref name="TFrom"/> in the column, <typeparamref name="T"/> here and, but for
/// booleans and decimals, in the file.
/// </summary>
internal sealed class FixedLeaf<TFrom, T>(Func<TFrom, T> convert, Comparison<T> compare, bool unchanged = false) : LeafBuffer
    where TFrom : unmanaged where T : unmanaged
{
    private readonly Appending<T> _values = new();
    private readonly Appending<byte> _scratch = new();

    public override int Values => _values.Count;
    public override long Memory => base.Memory + _values.Capacity;

    public override void Clear()
    {
        base.Clear();
        _values.Clear();
    }

    public override void Add(ColumnData column, int row, int repetition)
    {
        var value = column.Column<TFrom>().Values[row];
        _values.Add(convert(value));
        AddLevels(repetition, MaxDefinition);
    }

    public override void AddRun(ColumnData column, int from, int count, int repetition, int then)
    {
        var source = column.Column<TFrom>().Values.Slice(from, count);
        var to = _values.Extend(count);
        if (unchanged)
            MemoryMarshal.Cast<TFrom, T>(source).CopyTo(to);
        else
            for (int i = 0; i < to.Length; i++)
                to[i] = convert(source[i]);
        AddPresent(count, repetition, then);
    }

    public override int Compare(int a, int b) => compare(_values[a], _values[b]);

    public override bool Floating => typeof(T) == typeof(float) || typeof(T) == typeof(double) || typeof(T) == typeof(Half);

    public override bool IsNaN(int value)
        => typeof(T) == typeof(float) ? float.IsNaN((float)(object)_values[value])
        : typeof(T) == typeof(double) ? double.IsNaN((double)(object)_values[value])
        : typeof(T) == typeof(Half) && Half.IsNaN((Half)(object)_values[value]);

    // A decimal of more than 18 digits is held with its bytes reversed, and the file has the last of them.
    private int Width => Physical == PhysicalType.FixedLenByteArray ? TypeLength : Unsafe.SizeOf<T>();

    public override ReadOnlySpan<byte> Bytes(int value)
    {
        var bytes = MemoryMarshal.AsBytes(_values.Written.Slice(value, 1));
        return bytes[^Width..];
    }

    public override long PlainBytes(int from, int to)
        => Physical == PhysicalType.Boolean ? (to - from + 7) / 8 : (long)(to - from) * Width;

    public override void Plain(int from, int to, Appending<byte> into)
    {
        if (Physical == PhysicalType.Boolean)
        {
            var bits = into.Extend((to - from + 7) / 8);
            bits.Clear();
            var values = MemoryMarshal.AsBytes(_values.Written[from..to]);
            for (int i = 0; i < values.Length; i++)
                bits[i >> 3] |= (byte)(values[i] << (i & 7));
        }
        else if (Width == Unsafe.SizeOf<T>())
            into.Append(MemoryMarshal.AsBytes(_values.Written[from..to]));
        else
            for (int i = from; i < to; i++)
                into.Append(Bytes(i));
    }
}

/// <summary>Text or bytes.</summary>
internal sealed class BytesLeaf : LeafBuffer
{
    private readonly Appending<byte> _data = new();
    private readonly Appending<int> _ends = new();

    public override int Values => _ends.Count;
    public override long Memory => base.Memory + _data.Capacity + _ends.Capacity;

    public override void Clear()
    {
        base.Clear();
        _data.Clear();
        _ends.Clear();
    }

    public override void Add(ColumnData column, int row, int repetition)
    {
        _data.Append(column.Text()[row]);
        _ends.Add(_data.Count);
        AddLevels(repetition, MaxDefinition);
    }

    public override ReadOnlySpan<byte> Bytes(int value)
    {
        int start = value == 0 ? 0 : _ends[value - 1];
        return _data.Written[start.._ends[value]];
    }

    public override int Compare(int a, int b) => Bytes(a).SequenceCompareTo(Bytes(b));

    public override long PlainBytes(int from, int to)
        => to == from ? 0 : 4L * (to - from) + _ends[to - 1] - (from == 0 ? 0 : _ends[from - 1]);

    public override void Plain(int from, int to, Appending<byte> into)
    {
        for (int i = from; i < to; i++)
        {
            var value = Bytes(i);
            BinaryPrimitives.WriteInt32LittleEndian(into.Extend(4), value.Length);
            into.Append(value);
        }
    }
}
