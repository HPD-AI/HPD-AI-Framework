namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>Puts columns together from the levels and packed values of their leaves.</summary>
internal sealed class Assembly(IReadOnlyDictionary<int, ChunkDecoder> chunks, int rows, ReadMemory memory)
{
    private BatchPool Pool => memory.Pool;

    /// <summary>A column of the file as a column of <paramref name="type"/>, which its own type widens into.</summary>
    public ColumnData Column(Node node, DataType type) => Build(node, type, 0, 0, rows);

    // The places of a node are the entries with a repetition level of at most that of the list around it, and with a
    // definition level that gives that list an element: for a column itself, the entries that begin a row.
    private ColumnData Build(Node node, DataType type, int repetition, int definition, int count)
    {
        var chunk = chunks[node.Leaves.First().Leaf!.Column];
        return node.Kind switch
        {
            NodeKind.Leaf => Values(node, type, chunk, repetition, definition, count),
            NodeKind.Struct => Struct(node, type, chunk, repetition, definition, count),
            _ when node.VectorSize > 0 => Vector(node, type, chunk, repetition, definition, count),
            _ => List(node, type, chunk, repetition, definition, count)
        };
    }

    /// <summary>Whether each place holds a value.</summary>
    private bool[] Present(ChunkDecoder chunk, int repetition, int definition, int here, int count)
    {
        var there = memory.Rent<bool>(count);
        var definitions = chunk.Definitions.Written;
        var repetitions = chunk.Repetitions.Written;
        if (here == 0)
        {
            there.AsSpan(0, count).Fill(true);
            return Check(chunk.Entries >= count ? count : -1);
        }
        int at = 0;
        for (int i = 0; i < definitions.Length; i++)
        {
            if (!repetitions.IsEmpty && (repetitions[i] > repetition || definitions[i] < definition))
                continue;
            if (at >= count)
                return Check(-1);
            there[at++] = definitions[i] >= here;
        }
        return Check(at);

        bool[] Check(int found) => found == count ? there
            : throw new InvalidDataException("The columns of a Parquet row group are damaged: their levels do not agree.");
    }

    private ColumnData Struct(Node node, DataType type, ChunkDecoder chunk, int repetition, int definition, int count)
    {
        var there = Present(chunk, repetition, definition, node.Definition, count);
        var fields = new (string, ColumnData)[node.Children.Length];
        try
        {
            for (int i = 0; i < fields.Length; i++)
                fields[i] = (type.Fields[i].Name, Build(node.Children[i], type.Fields[i].Type, repetition, definition, count));
        }
        catch
        {
            foreach (var (_, column) in fields)
                column?.Dispose();
            throw;
        }
        var missing = memory.Rent<int>(count);
        int absent = 0;
        for (int row = 0; row < count; row++)
            if (!there[row])
                missing[absent++] = row;
        return ColumnData.Struct(fields, missing.AsSpan(0, absent), Pool);
    }

    /// <summary>The number of elements of each list, -1 for a missing one.</summary>
    private (int[] Counts, int Total) Lengths(Node node, ChunkDecoder chunk, int repetition, int definition, int count)
    {
        var counts = memory.Rent<int>(count);
        var definitions = chunk.Definitions.Written;
        var repetitions = chunk.Repetitions.Written;
        int at = -1, total = 0;
        for (int i = 0; i < definitions.Length; i++)
        {
            if (repetitions[i] <= repetition && definitions[i] >= definition)
            {
                if (++at >= count)
                    break;
                counts[at] = definitions[i] >= node.Definition ? 0 : -1;
            }
            if (repetitions[i] <= node.Repetition && definitions[i] >= node.ElementDefinition)
            {
                if (at < 0 || at < count && counts[at] < 0)
                    throw new InvalidDataException("A Parquet column is damaged: a list has an element where there is no list.");
                counts[at]++;
                total++;
            }
        }
        if (at + 1 != count)
            throw new InvalidDataException("The columns of a Parquet row group are damaged: their levels do not agree.");
        return (counts, total);
    }

    private ColumnData List(Node node, DataType type, ChunkDecoder chunk, int repetition, int definition, int count)
    {
        var (counts, total) = Lengths(node, chunk, repetition, definition, count);
        var child = Build(node.Children[0], type.Element!, node.Repetition, node.ElementDefinition, total);
        try
        {
            using var lists = new ListBuilder(Pool);
            foreach (int length in counts.AsSpan(0, count))
                if (length < 0)
                    lists.AppendMissing();
                else
                    lists.Append(length);
            return lists.Finish(child, type);
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    private ColumnData Vector(Node node, DataType type, ChunkDecoder chunk, int repetition, int definition, int count)
    {
        var (counts, total) = Lengths(node, chunk, repetition, definition, count);
        int size = type.Size;
        for (int row = 0; row < count; row++)
            if (counts[row] >= 0 && counts[row] != size)
                throw new InvalidDataException(
                    $"Column '{node.Name}' is read as vectors of {size} values, but a row of the row group has {counts[row]}. " +
                    "Read it as a list, or give the right size.");
        var there = Present(chunk, node.Repetition, node.ElementDefinition, node.Children[0].Definition, total);
        var leaf = node.Children[0];
        return Fixed(leaf, type.Element!, chunk, there, total, type, counts.AsSpan(0, count));
    }

    private ColumnData Values(Node node, DataType type, ChunkDecoder chunk, int repetition, int definition, int count)
    {
        var there = Present(chunk, repetition, definition, node.Definition, count);
        if (type.Kind is DataKind.Text or DataKind.Bytes)
            return chunk.Codes is not null && chunk.DictionaryCount >= 0 ? Coded(type, chunk, there, count) : Text(node.Leaf!, type, chunk, there, count);
        return Fixed(node, type, chunk, there, count, type, default);
    }

    private ColumnData Text(Leaf leaf, DataType type, ChunkDecoder chunk, bool[] there, int count)
    {
        using var text = new TextBuilder(type, pool: Pool);
        var data = chunk.Data.Written;
        var ends = chunk.Ends.Written;
        int width = leaf.Width;
        var bytes = chunk.Fixed.Written;
        int values = width > 0 ? bytes.Length / width : ends.Length;
        for (int row = 0, next = 0; row < count; row++)
        {
            if (!there[row])
            {
                text.AppendMissing();
                continue;
            }
            if (next >= values)
                throw Fewer();
            if (width > 0)
                text.Append(bytes.Slice(next * width, width));
            else
            {
                int start = next == 0 ? 0 : ends[next - 1];
                text.Append(data[start..ends[next]]);
            }
            next++;
        }
        return text.Finish();
    }

    private ColumnData Coded(DataType type, ChunkDecoder chunk, bool[] there, int count)
    {
        ColumnData entries;
        using (var text = new TextBuilder(type, pool: Pool))
        {
            for (int code = 0; code < chunk.DictionaryCount; code++)
                text.Append(chunk.Entry(code));
            entries = text.Finish();
        }
        try
        {
            using var codes = new ColumnWriter<int>(capacity: count, pool: Pool);
            var from = chunk.Codes!.Written;
            for (int row = 0, next = 0; row < count; row++)
                if (there[row])
                    codes.Append(next < from.Length ? from[next++] : throw Fewer());
                else
                    codes.AppendMissing();
            return ColumnData.Dictionary(codes.Finish(), entries);
        }
        catch
        {
            entries.Dispose();
            throw;
        }
    }

    /// <summary>A column of missing values, for a column that a file lacks and for a row group that gives no rows.</summary>
    public static ColumnData Missing(DataType type, int count, BatchPool pool)
    {
        switch (type.Kind)
        {
            case DataKind.Text or DataKind.Bytes:
            {
                using var text = new TextBuilder(type, pool: pool);
                for (int i = 0; i < count; i++)
                    text.AppendMissing();
                return text.Finish();
            }
            case DataKind.List or DataKind.Map:
            {
                using var lists = new ListBuilder(pool);
                for (int i = 0; i < count; i++)
                    lists.AppendMissing();
                return lists.Finish(Missing(type.Element!, 0, pool), type);
            }
            case DataKind.Struct:
            {
                var fields = type.Fields.Select(f => (f.Name, Missing(f.Type, count, pool))).ToArray();
                return ColumnData.Struct(fields, Enumerable.Range(0, count).ToArray(), pool);
            }
            default:
                return (type.Kind == DataKind.Vector ? type.Element! : type).Kind switch
                {
                    DataKind.Bool => Nothing<bool>(),
                    DataKind.Int8 => Nothing<sbyte>(),
                    DataKind.Int16 => Nothing<short>(),
                    DataKind.Int32 or DataKind.Date => Nothing<int>(),
                    DataKind.Int64 or DataKind.Time or DataKind.Timestamp => Nothing<long>(),
                    DataKind.UInt8 => Nothing<byte>(),
                    DataKind.UInt16 => Nothing<ushort>(),
                    DataKind.UInt32 => Nothing<uint>(),
                    DataKind.UInt64 => Nothing<ulong>(),
                    DataKind.Float16 => Nothing<Half>(),
                    DataKind.Float32 => Nothing<float>(),
                    DataKind.Float64 => Nothing<double>(),
                    DataKind.Decimal => Nothing<Int128>(),
                    DataKind.Uuid => Nothing<UInt128>(),
                    _ => throw new NotSupportedException($"A Parquet column cannot be read as {type}.")
                };
        }

        ColumnData Nothing<T>() where T : unmanaged
        {
            using var writer = new ColumnWriter<T>(type, count, pool);
            for (int i = 0; i < count; i++)
                if (type.Kind == DataKind.Vector)
                    writer.AppendMissingRow();
                else
                    writer.AppendMissing();
            return writer.Finish();
        }
    }

    private static InvalidDataException Fewer() => new("A Parquet column is damaged: it has fewer values than places for them.");

    /// <param name="element">The type of one value.</param>
    /// <param name="type">The column's type: the element's, or a vector of it.</param>
    /// <param name="vectors">For a vector: the number of values of each row, -1 where the row is missing.</param>
    private ColumnData Fixed(Node node, DataType element, ChunkDecoder chunk, bool[] there, int count, DataType type, ReadOnlySpan<int> vectors)
    {
        var leaf = node.Leaf!;
        var from = node.Type;
        return element.Kind switch
        {
            DataKind.Bool => To<bool>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Int8 => To<sbyte>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Int16 => To<short>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Int32 or DataKind.Date => To<int>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Int64 or DataKind.Time or DataKind.Timestamp => To<long>(leaf, from, chunk, there, count, type, vectors),
            DataKind.UInt8 => To<byte>(leaf, from, chunk, there, count, type, vectors),
            DataKind.UInt16 => To<ushort>(leaf, from, chunk, there, count, type, vectors),
            DataKind.UInt32 => To<uint>(leaf, from, chunk, there, count, type, vectors),
            DataKind.UInt64 => To<ulong>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Float16 => To<Half>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Float32 => To<float>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Float64 => To<double>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Decimal => To<Int128>(leaf, from, chunk, there, count, type, vectors),
            DataKind.Uuid => To<UInt128>(leaf, from, chunk, there, count, type, vectors),
            _ => throw new NotSupportedException($"A Parquet column cannot be read as {element}.")
        };
    }

    private ColumnData To<T>(Leaf leaf, DataType from, ChunkDecoder chunk, bool[] there, int count, DataType type, ReadOnlySpan<int> vectors)
        where T : unmanaged
    {
        // Only a decimal is a number in a byte array.
        int present = leaf.Width > 0 ? chunk.Fixed.Count / leaf.Width : chunk.Ends.Count;
        if (leaf.Width > 0 && Whole(there, vectors, present, count, type) is { } whole)
        {
            // Nothing is missing: the values go straight to where they stay, with no copy between.
            using var direct = new ColumnWriter<T>(type, vectors.IsEmpty ? count : vectors.Length, Pool);
            Convert(leaf, from, chunk.Fixed.Written, direct.AppendSpan(whole));
            return direct.Finish();
        }
        var values = memory.Rent<T>(present);
        if (leaf.Width > 0)
            Convert(leaf, from, chunk.Fixed.Written, values.AsSpan(0, present));
        else
        {
            var decimals = MemoryMarshal.Cast<T, Int128>(values.AsSpan(0, present));
            var ends = chunk.Ends.Written;
            for (int i = 0; i < decimals.Length; i++)
                decimals[i] = Decimal(chunk.Data.Written[(i == 0 ? 0 : ends[i - 1])..ends[i]]);
        }

        using var writer = new ColumnWriter<T>(type, vectors.IsEmpty ? count : vectors.Length, Pool);
        int next = 0, place = 0;
        if (type.Kind != DataKind.Vector)
        {
            var to = writer.AppendSpan(count);
            for (int i = 0; i < count; i++)
                if (there[i])
                    to[i] = next < present ? values[next++] : throw Fewer();
            // A missing value is stored as 0, which AppendSpan gave.
            for (int i = 0; i < count; i++)
                if (!there[i])
                    writer.SetMissing(i);
            return writer.Finish();
        }

        foreach (int length in vectors)
        {
            if (length < 0)
            {
                writer.AppendMissingRow();
                continue;
            }
            int start = writer.Count;
            var to = writer.AppendSpan(length);
            for (int i = 0; i < length; i++, place++)
                if (there[place])
                    to[i] = next < present ? values[next++] : throw Fewer();
                else
                    writer.SetMissing(start + i);
        }
        return writer.Finish();
    }

    // The number of values to write, where every place has one; null where some are missing or too few.
    private static int? Whole(bool[] there, ReadOnlySpan<int> vectors, int present, int count, DataType type)
    {
        long places = count;
        if (type.Kind == DataKind.Vector)
        {
            places = 0;
            foreach (int length in vectors)
            {
                if (length < 0)
                    return null;
                places += length;
            }
        }
        return places == present && !there.AsSpan(0, present).Contains(false) ? present : null;
    }

    /// <summary>The stored bytes of values of type <paramref name="from"/> as the wider <typeparamref name="T"/>.</summary>
    internal static void Convert<T>(Leaf leaf, DataType from, ReadOnlySpan<byte> bytes, Span<T> to) where T : unmanaged
    {
        // The same bytes: numbers stored as they are read.
        if (leaf.Physical switch
        {
            PhysicalType.Boolean => typeof(T) == typeof(bool),
            PhysicalType.Int32 => typeof(T) == typeof(int) || typeof(T) == typeof(uint) && from.Kind == DataKind.UInt32,
            PhysicalType.Int64 => typeof(T) == typeof(long) || typeof(T) == typeof(ulong) && from.Kind == DataKind.UInt64,
            PhysicalType.Float => typeof(T) == typeof(float),
            PhysicalType.Double => typeof(T) == typeof(double),
            _ => false
        })
        {
            bytes.CopyTo(MemoryMarshal.AsBytes(to));
            return;
        }

        switch (from.Kind)
        {
            case DataKind.Int8 or DataKind.Int16 or DataKind.Int32 or DataKind.Date or DataKind.Time when leaf.Physical == PhysicalType.Int32:
                Numbers<int, T>(MemoryMarshal.Cast<byte, int>(bytes), to);
                break;
            case DataKind.UInt8 or DataKind.UInt16 or DataKind.UInt32:
                Numbers<uint, T>(MemoryMarshal.Cast<byte, uint>(bytes), to);
                break;
            case DataKind.Int64:
                Numbers<long, T>(MemoryMarshal.Cast<byte, long>(bytes), to);
                break;
            case DataKind.Float32:
                Numbers<float, T>(MemoryMarshal.Cast<byte, float>(bytes), to);
                break;
            case DataKind.Decimal when leaf.Physical == PhysicalType.Int32:
                Numbers<int, T>(MemoryMarshal.Cast<byte, int>(bytes), to);
                break;
            case DataKind.Decimal when leaf.Physical == PhysicalType.Int64:
                Numbers<long, T>(MemoryMarshal.Cast<byte, long>(bytes), to);
                break;
            case DataKind.Decimal:
            {
                var decimals = MemoryMarshal.Cast<T, Int128>(to);
                for (int i = 0; i < decimals.Length; i++)
                    decimals[i] = Decimal(bytes.Slice(i * leaf.Width, leaf.Width));
                break;
            }
            case DataKind.Timestamp when leaf.Physical == PhysicalType.Int96:
            {
                var times = MemoryMarshal.Cast<T, long>(to);
                for (int i = 0; i < times.Length; i++)
                    times[i] = Int96(bytes.Slice(i * 12, 12));
                break;
            }
            case DataKind.Float16:
            {
                var halves = MemoryMarshal.Cast<byte, Half>(bytes);
                Numbers<Half, T>(halves, to);
                break;
            }
            case DataKind.Uuid:
            {
                var ids = MemoryMarshal.Cast<T, UInt128>(to);
                for (int i = 0; i < ids.Length; i++)
                    ids[i] = BinaryPrimitives.ReadUInt128BigEndian(bytes[(i * 16)..]);
                break;
            }
            default:
                throw new NotSupportedException($"A Parquet column of {from} cannot be read as that.");
        }
    }

    private static void Numbers<TFrom, TTo>(ReadOnlySpan<TFrom> from, Span<TTo> to)
        where TFrom : unmanaged, INumberBase<TFrom> where TTo : unmanaged
    {
        var source = from[..to.Length];
        try
        {
            if (typeof(TTo) == typeof(sbyte)) Convert<sbyte>(source, to);
            else if (typeof(TTo) == typeof(short)) Convert<short>(source, to);
            else if (typeof(TTo) == typeof(int)) Convert<int>(source, to);
            else if (typeof(TTo) == typeof(long)) Convert<long>(source, to);
            else if (typeof(TTo) == typeof(byte)) Convert<byte>(source, to);
            else if (typeof(TTo) == typeof(ushort)) Convert<ushort>(source, to);
            else if (typeof(TTo) == typeof(uint)) Convert<uint>(source, to);
            else if (typeof(TTo) == typeof(ulong)) Convert<ulong>(source, to);
            else if (typeof(TTo) == typeof(Half)) Convert<Half>(source, to);
            else if (typeof(TTo) == typeof(float)) Convert<float>(source, to);
            else if (typeof(TTo) == typeof(double)) Convert<double>(source, to);
            else if (typeof(TTo) == typeof(Int128)) Convert<Int128>(source, to);
            else throw new NotSupportedException();
        }
        catch (OverflowException)
        {
            throw new InvalidDataException("A Parquet column holds a number that does not fit the type that the file gives it.");
        }

        static void Convert<T>(ReadOnlySpan<TFrom> from, Span<TTo> to) where T : unmanaged, INumberBase<T>
            => TensorPrimitives.ConvertChecked<TFrom, T>(from, MemoryMarshal.Cast<TTo, T>(to));
    }

    /// <summary>A big-endian two's complement number of any length that fits 128 bits.</summary>
    internal static Int128 Decimal(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            throw new InvalidDataException("A Parquet decimal has no bytes.");
        Int128 value = (sbyte)bytes[0] < 0 ? -1 : 0;
        if (bytes.Length > 16)
        {
            byte sign = unchecked((byte)value);
            int over = bytes.Length - 16;
            if (bytes[..over].ContainsAnyExcept(sign) || (bytes[over] & 0x80) != (sign & 0x80))
                throw new InvalidDataException("A Parquet decimal does not fit 128 bits.");
            bytes = bytes[over..];
        }
        foreach (byte next in bytes)
            value = (value << 8) | next;
        return value;
    }

    // Nanoseconds of the day, then the Julian day. Old writers' timestamps.
    private static long Int96(ReadOnlySpan<byte> bytes)
    {
        long nanos = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        long days = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) - 2440588L;
        var at = (Int128)days * 86_400_000_000_000 + nanos;
        return at >= long.MinValue && at <= long.MaxValue ? (long)at
            : throw new InvalidDataException("A Parquet INT96 timestamp does not fit 64-bit nanoseconds (years 1677 to 2262).");
    }
}
