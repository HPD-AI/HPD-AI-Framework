namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.IO.Hashing;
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

    /// <summary>Some rows of a column that is this leaf alone, neither in a list nor in a struct.</summary>
    public abstract void AddRows(ColumnData column, int start, int count);

    /// <summary>How many of these rows are missing.</summary>
    public static int Missing(Validity validity, int start, int count)
    {
        if (validity.AllValid)
            return 0;
        var bits = validity.Bits;
        int at = validity.Offset + start, end = at + count, there = 0;
        for (; at < end && (at & 7) != 0; at++)
            there += (bits[at >> 3] >> (at & 7)) & 1;
        for (; at + 8 <= end; at += 8)
            there += BitOperations.PopCount(bits[at >> 3]);
        for (; at < end; at++)
            there += (bits[at >> 3] >> (at & 7)) & 1;
        return count - there;
    }

    // For the encoder.

    /// <summary>The bytes that every value takes plain, or -1 where <see cref="LengthPlain"/> has to be asked.</summary>
    public abstract int FixedPlain { get; }
    public virtual int LengthPlain(int value) => FixedPlain;
    /// <summary>Takes the values from..to into the bounds.</summary>
    public abstract void Scan(int from, int to, ref Bounds bounds);
    /// <summary>
    /// Gives each value its code, in the order in which distinct values first occur, and lists the value that each code
    /// is first. Stops, and says so, where the distinct values take more than <paramref name="limit"/> bytes plain.
    /// </summary>
    public abstract bool Encode(DictionaryTable table, long limit, Span<int> codes, Appending<int> entries);

    /// <summary>Negative, zero or positive, as the order of the type has them.</summary>
    public abstract int Compare(int a, int b);
    public virtual bool Floating => false;
    /// <summary>The plain encoding of the value without a length, which statistics and dictionaries hold.</summary>
    public abstract ReadOnlySpan<byte> Bytes(int value);
    /// <summary>The bytes that the values from..to take plain.</summary>
    public abstract long PlainBytes(int from, int to);
    /// <summary>Appends the values from..to, plain.</summary>
    public abstract void Plain(int from, int to, Appending<byte> into);
}

/// <summary>The order of a type's values as they are held here.</summary>
internal interface ILeafOrder<T>
{
    static abstract int Compare(T a, T b);
    /// <summary>Whether a comes before b, for values that are not NaN.</summary>
    static abstract bool Less(T a, T b);
}

internal readonly struct Natural<T> : ILeafOrder<T> where T : IComparable<T>
{
    public static int Compare(T a, T b) => a.CompareTo(b);

    // The operators of the common numbers, which the compiler makes a single comparison of.
    public static bool Less(T a, T b)
        => typeof(T) == typeof(int) ? (int)(object)a < (int)(object)b
        : typeof(T) == typeof(long) ? (long)(object)a < (long)(object)b
        : typeof(T) == typeof(float) ? (float)(object)a < (float)(object)b
        : typeof(T) == typeof(double) ? (double)(object)a < (double)(object)b
        : a.CompareTo(b) < 0;
}

// Unsigned numbers are held with the same bits in signed ones.
internal readonly struct Unsigned32 : ILeafOrder<int>
{
    public static int Compare(int a, int b) => ((uint)a).CompareTo((uint)b);
    public static bool Less(int a, int b) => (uint)a < (uint)b;
}

internal readonly struct Unsigned64 : ILeafOrder<long>
{
    public static int Compare(long a, long b) => ((ulong)a).CompareTo((ulong)b);
    public static bool Less(long a, long b) => (ulong)a < (ulong)b;
}

// Held big-endian, as the file has them.
internal readonly struct ReversedDecimal : ILeafOrder<Int128>
{
    public static int Compare(Int128 a, Int128 b) => BinaryPrimitives.ReverseEndianness(a).CompareTo(BinaryPrimitives.ReverseEndianness(b));
    public static bool Less(Int128 a, Int128 b) => Compare(a, b) < 0;
}

internal readonly struct ReversedUuid : ILeafOrder<UInt128>
{
    public static int Compare(UInt128 a, UInt128 b) => BinaryPrimitives.ReverseEndianness(a).CompareTo(BinaryPrimitives.ReverseEndianness(b));
    public static bool Less(UInt128 a, UInt128 b) => Compare(a, b) < 0;
}

/// <summary>
/// Values of a fixed width: <typeparamref name="TFrom"/> in the column, <typeparamref name="T"/> here and, but for
/// booleans and decimals, in the file.
/// </summary>
internal sealed class FixedLeaf<TFrom, T, TOrder>(Func<TFrom, T> convert, bool unchanged = false) : LeafBuffer
    where TFrom : unmanaged where T : unmanaged where TOrder : struct, ILeafOrder<T>
{
    private readonly Appending<T> _values = new();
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

    public override void AddRows(ColumnData column, int start, int count)
    {
        var validity = column.Validity;
        int missing = Missing(validity, start, count);
        if (missing == 0)
        {
            AddRun(column, start, count, 0, 0);
            return;
        }
        var source = column.Column<TFrom>().Values.Slice(start, count);
        var levels = Definitions.Extend(count);
        var to = _values.Extend(count - missing);
        int value = 0;
        for (int i = 0; i < count; i++)
            if (validity[start + i])
            {
                levels[i] = (byte)MaxDefinition;
                to[value++] = convert(source[i]);
            }
            else
                levels[i] = (byte)(MaxDefinition - 1);
    }

    public override int Compare(int a, int b) => TOrder.Compare(_values[a], _values[b]);

    public override void Scan(int from, int to, ref Bounds bounds)
    {
        var values = _values.Written[from..to];
        int min = -1, max = -1;
        T low = default, high = default;
        for (int i = 0; i < values.Length; i++)
        {
            T value = values[i];
            if (IsNaNValue(value))
            {
                bounds.Nans++;
                continue;
            }
            if (min < 0)
            {
                (min, max, low, high) = (i, i, value, value);
                continue;
            }
            if (TOrder.Less(value, low))
                (min, low) = (i, value);
            if (TOrder.Less(high, value))
                (max, high) = (i, value);
        }
        if (min >= 0)
            (bounds.Min, bounds.Max) = (from + min, from + max);
    }

    public override int FixedPlain => Physical == PhysicalType.Boolean ? 1 : Width;

    public override bool Encode(DictionaryTable table, long limit, Span<int> codes, Appending<int> entries)
        => table.Encode(new Keys(_values.Written, table, Width), limit, codes, entries);

    private readonly ref struct Keys(ReadOnlySpan<T> values, DictionaryTable table, int width) : IDictionaryKeys
    {
        private readonly ReadOnlySpan<T> _values = values;

        public uint Hash(int value)
        {
            ref byte at = ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in _values[value]));
            if (Unsafe.SizeOf<T>() == 16)
                return table.Hash(Unsafe.ReadUnaligned<ulong>(ref at), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref at, 8)));
            return table.Hash(Bits(ref at));
        }

        // Values are the same if their bytes are, so that -0 and NaNs of several kinds stay as they were.
        public bool Same(int a, int b)
        {
            ref byte x = ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in _values[a]));
            ref byte y = ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in _values[b]));
            if (Unsafe.SizeOf<T>() == 16)
                return Unsafe.ReadUnaligned<UInt128>(ref x) == Unsafe.ReadUnaligned<UInt128>(ref y);
            return Bits(ref x) == Bits(ref y);
        }

        public int PlainBytes(int value) => width;

        private static ulong Bits(ref byte at) => Unsafe.SizeOf<T>() switch
        {
            1 => at,
            2 => Unsafe.ReadUnaligned<ushort>(ref at),
            4 => Unsafe.ReadUnaligned<uint>(ref at),
            _ => Unsafe.ReadUnaligned<ulong>(ref at)
        };
    }

    public override bool Floating => typeof(T) == typeof(float) || typeof(T) == typeof(double) || typeof(T) == typeof(Half);

    private static bool IsNaNValue(T value)
        => typeof(T) == typeof(float) ? float.IsNaN((float)(object)value)
        : typeof(T) == typeof(double) ? double.IsNaN((double)(object)value)
        : typeof(T) == typeof(Half) && Half.IsNaN((Half)(object)value);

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

    public override void AddRows(ColumnData column, int start, int count)
    {
        var validity = column.Validity;
        var text = column.Text();
        int missing = Missing(validity, start, count);
        var levels = Definitions.Extend(count);
        levels.Fill((byte)MaxDefinition);
        var ends = _ends.Extend(count - missing);
        int value = 0;
        for (int i = 0; i < count; i++)
            if (missing == 0 || validity[start + i])
            {
                _data.Append(text[start + i]);
                ends[value++] = _data.Count;
            }
            else
                levels[i] = (byte)(MaxDefinition - 1);
    }

    public override int FixedPlain => -1;

    public override int LengthPlain(int value) => 4 + _ends[value] - (value == 0 ? 0 : _ends[value - 1]);

    public override void Scan(int from, int to, ref Bounds bounds)
    {
        if (from == to)
            return;
        var data = _data.Written;
        var ends = _ends.Written;
        int start = from == 0 ? 0 : ends[from - 1];
        int min = from, max = from;
        ReadOnlySpan<byte> low = data[start..ends[from]], high = low;
        for (int i = from; i < to; i++)
        {
            var value = data[start..ends[i]];
            start = ends[i];
            if (value.SequenceCompareTo(low) < 0)
            {
                min = i;
                low = value;
            }
            else if (value.SequenceCompareTo(high) > 0)
            {
                max = i;
                high = value;
            }
        }
        (bounds.Min, bounds.Max) = (min, max);
    }

    public override bool Encode(DictionaryTable table, long limit, Span<int> codes, Appending<int> entries)
        => table.Encode(new Keys(_data.Written, _ends.Written, table), limit, codes, entries);

    private readonly ref struct Keys(ReadOnlySpan<byte> data, ReadOnlySpan<int> ends, DictionaryTable table) : IDictionaryKeys
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly ReadOnlySpan<int> _ends = ends;

        private ReadOnlySpan<byte> Of(int value) => _data[(value == 0 ? 0 : _ends[value - 1]).._ends[value]];
        public uint Hash(int value) => table.Hash(Of(value));
        public bool Same(int a, int b) => Of(a).SequenceEqual(Of(b));
        public int PlainBytes(int value) => 4 + Of(value).Length;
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
        // More than an array holds is refused by Extend.
        var at = into.Extend((int)Math.Min(PlainBytes(from, to), int.MaxValue));
        for (int i = from; i < to; i++)
        {
            var value = Bytes(i);
            BinaryPrimitives.WriteInt32LittleEndian(at, value.Length);
            value.CopyTo(at[4..]);
            at = at[(4 + value.Length)..];
        }
    }
}

/// <summary>The values that a <see cref="DictionaryTable"/> finds the distinct ones among, by their number.</summary>
internal interface IDictionaryKeys
{
    uint Hash(int value);
    bool Same(int a, int b);
    int PlainBytes(int value);
}

/// <summary>
/// The hash table that builds a dictionary: open addressing, each slot a hash and a code. It is used again for the next
/// chunk. Its hashes are seeded anew for each writer, so that data cannot be made to collide; the codes, which the file
/// has, do not depend on them.
/// </summary>
internal sealed class DictionaryTable
{
    private const int FirstBits = 10;

    private readonly ulong _first = (ulong)Random.Shared.NextInt64() << 1 | 1;
    private readonly ulong _second = (ulong)Random.Shared.NextInt64() << 1 | 1;
    private (uint Hash, int Code)[] _slots = [];       // the code plus 1, and 0 where the slot is empty

    public long Memory => _slots.Length * 8L;

    public uint Hash(ulong value) => (uint)(value * _first >> 32);
    public uint Hash(ulong low, ulong high) => (uint)(low * _first + high * _second >> 32);
    public uint Hash(ReadOnlySpan<byte> value) => (uint)XxHash3.HashToUInt64(value, unchecked((long)_first));

    public bool Encode<TKeys>(TKeys keys, long limit, Span<int> codes, Appending<int> entries)
        where TKeys : IDictionaryKeys, allows ref struct
    {
        int bits = FirstBits;
        if (_slots.Length < 1 << bits)
            _slots = new (uint, int)[1 << bits];
        var slots = _slots.AsSpan(0, 1 << bits);
        slots.Clear();
        long bytes = 0;
        for (int i = 0; i < codes.Length; i++)
        {
            uint hash = keys.Hash(i);
            int at = (int)(hash >> (32 - bits));
            while (true)
            {
                var (other, code) = slots[at];
                if (code == 0)
                    break;
                if (other == hash && keys.Same(entries[code - 1], i))
                {
                    codes[i] = code - 1;
                    goto Next;
                }
                at = (at + 1) & (slots.Length - 1);
            }
            bytes += keys.PlainBytes(i);
            if (bytes > limit)
                return false;
            codes[i] = entries.Count;
            entries.Add(i);
            slots[at] = (hash, entries.Count);
            // Kept at most half full.
            if (entries.Count * 2 > slots.Length)
                slots = Grow(++bits);
        Next:;
        }
        return true;
    }

    private Span<(uint Hash, int Code)> Grow(int bits)
    {
        var old = _slots.AsSpan(0, 1 << (bits - 1)).ToArray();
        if (_slots.Length < 1 << bits)
            _slots = new (uint, int)[1 << bits];
        var slots = _slots.AsSpan(0, 1 << bits);
        slots.Clear();
        foreach (var slot in old)
        {
            if (slot.Code == 0)
                continue;
            int at = (int)(slot.Hash >> (32 - bits));
            while (slots[at].Code != 0)
                at = (at + 1) & (slots.Length - 1);
            slots[at] = slot;
        }
        return slots;
    }
}
