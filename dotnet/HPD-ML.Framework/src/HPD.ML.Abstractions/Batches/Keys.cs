using System.Runtime.InteropServices;

namespace HPD.ML.Abstractions;

/// <summary>
/// The one equality, hash and order of keys, for grouping, joining and sorting. NaN equals NaN and -0 equals 0. A missing
/// key matches nothing unless <c>missingMatches</c> is set; that holds for a missing value inside a vector, list or struct
/// too. A text, a dictionary entry and a category of the same bytes are the same key. The hash of a key is the same in
/// every process.
/// </summary>
public static class Keys
{
    /// <summary>
    /// The version of <see cref="Hash"/>. Anything that keeps hashes, or a split of rows by them, beyond a process keeps this
    /// with them: a changed hash gets a new number.
    /// </summary>
    public const int HashVersion = 1;

    private const ulong MissingMark = 0x6D697373;
    private const ulong FnvStart = 14695981039346656037, FnvPrime = 1099511628211;

    public static bool Equal(ColumnData left, int leftRow, ColumnData right, int rightRow, bool missingMatches = false)
    {
        CheckTypes(left.Type, right.Type);
        bool leftMissing = left.IsMissing(leftRow), rightMissing = right.IsMissing(rightRow);
        if (leftMissing || rightMissing)
            return missingMatches && leftMissing && rightMissing;

        switch (left.Type.Kind)
        {
            case DataKind.Text or DataKind.Bytes or DataKind.Categorical:
                return left.Utf8(leftRow).SequenceEqual(right.Utf8(rightRow));
            case DataKind.Vector:
                int width = left.Type.Size;
                var l = left.ElementValidity;
                var r = right.ElementValidity;
                for (int k = 0; k < width; k++)
                {
                    bool there = l[leftRow * width + k];
                    if (there != r[rightRow * width + k] || (!there && !missingMatches))
                        return false;
                }
                int size = left.Type.Element!.ByteWidth;
                for (int k = 0; k < width; k++)
                    if (Canonical(left.Type.Element, left.FixedBytes(leftRow).Slice(k * size, size))
                        != Canonical(right.Type.Element!, right.FixedBytes(rightRow).Slice(k * size, size)))
                        return false;
                return true;
            case DataKind.List or DataKind.Map:
                var a = left.List();
                var b = right.List();
                var (from, count) = a.Range(leftRow);
                var (otherFrom, otherCount) = b.Range(rightRow);
                if (count != otherCount)
                    return false;
                for (int k = 0; k < count; k++)
                    if (!Equal(a.Child, from + k, b.Child, otherFrom + k, missingMatches))
                        return false;
                return true;
            case DataKind.Struct:
                for (int f = 0; f < left.Type.Fields.Count; f++)
                    if (!Equal(left.Children[f], leftRow, right.Children[f], rightRow, missingMatches))
                        return false;
                return true;
            case DataKind.Sparse or DataKind.Large:
                throw new NotSupportedException($"A column of {left.Type} cannot be a key. Make it a list, vector or value first.");
            default:
                return Canonical(left.Type, left.FixedBytes(leftRow)) == Canonical(right.Type, right.FixedBytes(rightRow));
        }
    }

    /// <summary>The hash of a row's key. Equal keys have equal hashes; every missing value hashes alike.</summary>
    public static ulong Hash(ColumnData column, int row)
    {
        if (column.IsMissing(row))
            return Mix(MissingMark);
        ulong hash = FnvStart;
        switch (column.Type.Kind)
        {
            case DataKind.Text or DataKind.Bytes or DataKind.Categorical:
                return HashBytes(column.Utf8(row));
            case DataKind.Vector:
                var valid = column.ElementValidity;
                int width = column.Type.Size, size = column.Type.Element!.ByteWidth;
                for (int k = 0; k < width; k++)
                    hash = Combine(hash, valid[row * width + k]
                        ? Canonical(column.Type.Element, column.FixedBytes(row).Slice(k * size, size)).GetHashCode64()
                        : Mix(MissingMark));
                return hash;
            case DataKind.List or DataKind.Map:
                var list = column.List();
                var (from, count) = list.Range(row);
                for (int k = 0; k < count; k++)
                    hash = Combine(hash, Hash(list.Child, from + k));
                return Combine(hash, (ulong)count);
            case DataKind.Struct:
                foreach (var child in column.Children)
                    hash = Combine(hash, Hash(child, row));
                return hash;
            case DataKind.Sparse or DataKind.Large:
                throw new NotSupportedException($"A column of {column.Type} cannot be a key. Make it a list, vector or value first.");
            default:
                return Canonical(column.Type, column.FixedBytes(row)).GetHashCode64();
        }
    }

    /// <summary>
    /// Combines each row's <see cref="Hash"/> into <paramref name="hashes"/>, for keys of several columns: start from zeros.
    /// For many rows it is much faster than row by row.
    /// </summary>
    public static void AddHashes(ColumnData column, Span<ulong> hashes)
    {
        if (hashes.Length != column.Length)
            throw new ArgumentException($"There are {hashes.Length} places for the hashes of {column.Length} rows.");
        var type = column.Type;
        var there = column.Validity;
        int width = type.ByteWidth;
        if (type.Kind == DataKind.Categorical)
        {
            // Each category is hashed once.
            var codes = column.Fixed<int>();
            var map = type.Categories!;
            var known = new ulong[map.Count];
            for (int code = 0; code < known.Length; code++)
                known[code] = HashBytes(map.Utf8(code));
            for (int row = 0; row < hashes.Length; row++)
                hashes[row] = Combine(hashes[row], there[row] ? known[codes[row]] : Mix(MissingMark));
        }
        else if (width is 1 or 2 or 4 or 8 && type.Kind is not (DataKind.Float16 or DataKind.Float32 or DataKind.Float64))
        {
            for (int row = 0; row < hashes.Length; row++)
            {
                ulong bits = width switch
                {
                    1 => column.FixedBytes(row)[0],
                    2 => MemoryMarshal.Read<ushort>(column.FixedBytes(row)),
                    4 => MemoryMarshal.Read<uint>(column.FixedBytes(row)),
                    _ => MemoryMarshal.Read<ulong>(column.FixedBytes(row))
                };
                hashes[row] = Combine(hashes[row], there[row] ? Combine(Mix(bits), 0) : Mix(MissingMark));
            }
        }
        else if (type.Kind is DataKind.Float32 or DataKind.Float64)
        {
            for (int row = 0; row < hashes.Length; row++)
                hashes[row] = Combine(hashes[row], there[row]
                    ? Canonical(type, column.FixedBytes(row)).GetHashCode64()
                    : Mix(MissingMark));
        }
        else
        {
            for (int row = 0; row < hashes.Length; row++)
                hashes[row] = Combine(hashes[row], Hash(column, row));
        }
    }

    /// <summary>The hash of each row's key over some columns, which are as long as <paramref name="hashes"/>.</summary>
    public static void Hashes(IReadOnlyList<ColumnData> columns, Span<ulong> hashes)
    {
        hashes.Clear();
        foreach (var column in columns)
            AddHashes(column, hashes);
    }

    /// <summary>
    /// A column of bytes, one value for each row, whose order byte by byte is the order of the rows' keys: by the first
    /// column, then the next, each from low to high or from high to low. In both directions NaN comes after the numbers and
    /// missing values after that. -0 and 0 give the same bytes, and so do a text and a category of the same bytes. Equal
    /// bytes are equal keys, missing ones too.
    /// </summary>
    /// <exception cref="NotSupportedException">A column's type has no order.</exception>
    public static ColumnData SortKeys(IReadOnlyList<(ColumnData Column, bool Descending)> columns, BatchPool? pool = null)
    {
        if (columns.Count == 0)
            throw new ArgumentException("A sort key needs at least one column.");
        int rows = columns[0].Column.Length;
        foreach (var (column, _) in columns)
        {
            if (column.Length != rows)
                throw new ArgumentException($"The key columns have {rows} and {column.Length} rows.");
            if (column.Type.ByteWidth == 0 && column.Type.Kind is not (DataKind.Text or DataKind.Bytes))
                throw new NotSupportedException($"A column of {column.Type} has no order.");
        }
        using var keys = new TextBuilder(DataType.Bytes, pool: pool);
        var key = new System.Buffers.ArrayBufferWriter<byte>();
        for (int row = 0; row < rows; row++)
        {
            key.ResetWrittenCount();
            foreach (var (column, descending) in columns)
                AddSortKey(key, column, row, descending);
            keys.Append(key.WrittenSpan);
        }
        return keys.Finish();
    }

    // A first byte that says what follows and is not turned over, then the value, which is for a descending column. Every
    // value says where it ends, so that a further column is only looked at between equal ones.
    private static void AddSortKey(System.Buffers.ArrayBufferWriter<byte> key, ColumnData column, int row, bool descending)
    {
        const byte value = 1, notANumber = 2, missing = 3;
        var type = column.Type;
        if (column.IsMissing(row))
        {
            Put(key, missing);
            return;
        }
        if (type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical)
        {
            Put(key, value);
            var bytes = column.Utf8(row);
            // 0 is written as 0 255 and the end as 0 0, so that a text comes before those that it begins.
            var to = key.GetSpan(checked(bytes.Length * 2 + 2));
            int length = 0;
            foreach (byte b in bytes)
            {
                to[length++] = b;
                if (b == 0)
                    to[length++] = 0xFF;
            }
            to[length++] = 0;
            to[length++] = 0;
            Advance(key, to[..length], descending);
            return;
        }

        var stored = column.FixedBytes(row);
        if (type.Kind == DataKind.Float16 && Half.IsNaN(MemoryMarshal.Read<Half>(stored))
            || type.Kind == DataKind.Float32 && float.IsNaN(MemoryMarshal.Read<float>(stored))
            || type.Kind == DataKind.Float64 && double.IsNaN(MemoryMarshal.Read<double>(stored)))
        {
            Put(key, notANumber);
            return;
        }
        Put(key, value);
        int width = stored.Length;
        UInt128 bits = Canonical(type, stored);
        var sign = (UInt128)1 << (width * 8 - 1);
        switch (type.Kind)
        {
            case DataKind.Int8 or DataKind.Int16 or DataKind.Int32 or DataKind.Int64 or DataKind.Date or DataKind.Time
                or DataKind.Timestamp or DataKind.Decimal:
                bits ^= sign;
                break;
            case DataKind.Float16 or DataKind.Float32 or DataKind.Float64:
                // Negative ones are turned over whole, which puts the larger magnitude first.
                bits = (bits & sign) != 0 ? ~bits : bits | sign;
                break;
        }
        var big = key.GetSpan(width)[..width];
        for (int i = 0; i < width; i++)
            big[i] = (byte)(bits >> (8 * (width - 1 - i)));
        Advance(key, big, descending);

        static void Put(System.Buffers.ArrayBufferWriter<byte> key, byte mark)
        {
            key.GetSpan(1)[0] = mark;
            key.Advance(1);
        }

        static void Advance(System.Buffers.ArrayBufferWriter<byte> key, Span<byte> written, bool descending)
        {
            if (descending)
                foreach (ref byte b in written)
                    b = (byte)~b;
            key.Advance(written.Length);
        }
    }

    /// <summary>The order of sorting: numbers, then NaN, then missing values. Text goes by its bytes.</summary>
    public static int Compare(ColumnData left, int leftRow, ColumnData right, int rightRow)
    {
        CheckTypes(left.Type, right.Type);
        bool leftMissing = left.IsMissing(leftRow), rightMissing = right.IsMissing(rightRow);
        if (leftMissing || rightMissing)
            return leftMissing.CompareTo(rightMissing);
        var type = left.Type;
        if (type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical)
            return left.Utf8(leftRow).SequenceCompareTo(right.Utf8(rightRow));
        if (type.ByteWidth == 0)
            throw new NotSupportedException($"A column of {type} has no order.");
        var a = left.FixedBytes(leftRow);
        var b = right.FixedBytes(rightRow);
        return type.Kind switch
        {
            DataKind.Float16 => Floats((double)MemoryMarshal.Read<Half>(a), (double)MemoryMarshal.Read<Half>(b)),
            DataKind.Float32 => Floats(MemoryMarshal.Read<float>(a), MemoryMarshal.Read<float>(b)),
            DataKind.Float64 => Floats(MemoryMarshal.Read<double>(a), MemoryMarshal.Read<double>(b)),
            DataKind.Int8 => MemoryMarshal.Read<sbyte>(a).CompareTo(MemoryMarshal.Read<sbyte>(b)),
            DataKind.Int16 => MemoryMarshal.Read<short>(a).CompareTo(MemoryMarshal.Read<short>(b)),
            DataKind.Int32 or DataKind.Date => MemoryMarshal.Read<int>(a).CompareTo(MemoryMarshal.Read<int>(b)),
            DataKind.Int64 or DataKind.Time or DataKind.Timestamp => MemoryMarshal.Read<long>(a).CompareTo(MemoryMarshal.Read<long>(b)),
            DataKind.Decimal => MemoryMarshal.Read<Int128>(a).CompareTo(MemoryMarshal.Read<Int128>(b)),
            DataKind.Uuid => MemoryMarshal.Read<UInt128>(a).CompareTo(MemoryMarshal.Read<UInt128>(b)),
            _ => Canonical(type, a).CompareTo(Canonical(type, b))
        };

        static int Floats(double x, double y) => double.IsNaN(x) || double.IsNaN(y)
            ? double.IsNaN(x).CompareTo(double.IsNaN(y))
            : x == y ? 0 : x.CompareTo(y);
    }

    private static void CheckTypes(DataType left, DataType right)
    {
        static bool Textual(DataType type) => type.Kind is DataKind.Text or DataKind.Categorical;
        if (!(Textual(left) && Textual(right)) && !left.Equals(right))
            throw new ArgumentException($"A key of {left} cannot be matched with one of {right}. Convert one to the other's type.");
    }

    // One bit pattern for all values that are the same key.
    private static UInt128 Canonical(DataType type, ReadOnlySpan<byte> bytes)
    {
        switch (type.Kind)
        {
            case DataKind.Float16:
                var half = MemoryMarshal.Read<Half>(bytes);
                return Half.IsNaN(half) ? (ushort)0x7E00 : half == Half.Zero ? (UInt128)0 : BitConverter.HalfToUInt16Bits(half);
            case DataKind.Float32:
                float single = MemoryMarshal.Read<float>(bytes);
                return float.IsNaN(single) ? 0x7FC00000u : single == 0 ? 0u : BitConverter.SingleToUInt32Bits(single);
            case DataKind.Float64:
                double number = MemoryMarshal.Read<double>(bytes);
                return double.IsNaN(number) ? 0x7FF8000000000000ul : number == 0 ? 0ul : BitConverter.DoubleToUInt64Bits(number);
            default:
                Span<byte> all = stackalloc byte[16];
                all.Clear();
                bytes.CopyTo(all);
                return MemoryMarshal.Read<UInt128>(all);
        }
    }

    private static ulong HashBytes(ReadOnlySpan<byte> bytes)
    {
        ulong hash = FnvStart;
        foreach (byte b in bytes)
            hash = (hash ^ b) * FnvPrime;
        return Mix(hash);
    }

    private static ulong GetHashCode64(this UInt128 value) => Combine(Mix((ulong)value), (ulong)(value >> 64));
    private static ulong Combine(ulong hash, ulong next) => Mix(hash * 31 + next);

    private static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
        return x ^ (x >> 31);
    }
}
