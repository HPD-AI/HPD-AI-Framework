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
            return Mix(0x6D697373);
        ulong hash = 14695981039346656037;
        switch (column.Type.Kind)
        {
            case DataKind.Text or DataKind.Bytes or DataKind.Categorical:
                foreach (byte b in column.Utf8(row))
                    hash = (hash ^ b) * 1099511628211;
                return Mix(hash);
            case DataKind.Vector:
                var valid = column.ElementValidity;
                int width = column.Type.Size, size = column.Type.Element!.ByteWidth;
                for (int k = 0; k < width; k++)
                    hash = Combine(hash, valid[row * width + k]
                        ? Canonical(column.Type.Element, column.FixedBytes(row).Slice(k * size, size)).GetHashCode64()
                        : Mix(0x6D697373));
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

    /// <summary>Combines each row's hash into <paramref name="hashes"/>, for keys of several columns. Start from zeros.</summary>
    public static void AddHashes(ColumnData column, Span<ulong> hashes)
    {
        if (hashes.Length != column.Length)
            throw new ArgumentException($"There are {hashes.Length} places for the hashes of {column.Length} rows.");
        for (int row = 0; row < hashes.Length; row++)
            hashes[row] = Combine(hashes[row], Hash(column, row));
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
