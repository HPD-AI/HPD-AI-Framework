namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>A value in the order that conditions compare it: a whole number, a floating number, a decimal or bytes.</summary>
internal readonly record struct Scalar(Int128? Whole = null, double? Real = null, decimal? Decimal = null, byte[]? Bytes = null)
{
    /// <summary>Negative, zero or positive, or null where the two are not of one kind. Neither may be NaN.</summary>
    public int? CompareTo(Scalar other)
        => Whole is { } a && other.Whole is { } b ? a.CompareTo(b)
        : Bytes is { } x && other.Bytes is { } y ? x.AsSpan().SequenceCompareTo(y)
        : Decimal is { } m && other.Decimal is { } n ? m.CompareTo(n)
        : (Real ?? (double?)Whole) is { } d && (other.Real ?? (double?)other.Whole) is { } e ? d.CompareTo(e)
        : null;

    public bool IsNaN => Real is { } real && double.IsNaN(real);
}

/// <summary>What is known of one column of one row group.</summary>
internal sealed record ColumnBounds(long Rows, long? Missing, long? Nans, bool Floating, Scalar? Min, Scalar? Max);

/// <summary>
/// What to fetch and what to leave out, from the footer and the request alone: nothing here reads or decodes.
/// </summary>
internal static class ParquetPlanner
{
    private const int Gap = 64 << 10;

    /// <summary>
    /// parquet-mr before 1.2.9 left the dictionary page's header out of a chunk's size (PARQUET-816), so more is read for
    /// its files; the number of values still says where the chunk's pages end.
    /// </summary>
    public static bool UnderstatesSizes(string createdBy)
    {
        if (!createdBy.StartsWith("parquet-mr", StringComparison.Ordinal))
            return false;
        int at = createdBy.IndexOf("version ", StringComparison.Ordinal);
        if (at < 0)
            return true;
        var text = createdBy.AsSpan(at + 8);
        int end = text.IndexOfAnyExcept("0123456789.");
        return Version.TryParse(end < 0 ? text : text[..end], out var version) && version < new Version(1, 2, 9);
    }

    /// <summary>Where a column chunk is, checked to be inside the file, before its footer.</summary>
    public static ByteRange Chunk(ChunkMetadata chunk, long footerStart, bool understated = false)
    {
        long start = chunk.DictionaryPage > 0 && chunk.DictionaryPage < chunk.DataPage ? chunk.DictionaryPage : chunk.DataPage;
        long size = chunk.CompressedSize;
        if (start < 4 || size < 0 || start > footerStart || size > footerStart - start || size > Array.MaxLength)
            throw new InvalidDataException($"The Parquet footer is damaged: a column is said to be {size} bytes at {start}, which is outside the file.");
        if (understated)
            size = Math.Min(size + 100, Math.Min(footerStart - start, Array.MaxLength));
        return new(start, (int)size);
    }

    /// <summary>
    /// The ranges to fetch for some chunks, with those that are close joined, and for each chunk in which of them and
    /// where it is.
    /// </summary>
    public static (List<ByteRange> Fetch, (int Range, int Start)[] Places) Join(IReadOnlyList<ByteRange> chunks)
    {
        var fetch = new List<ByteRange>();
        var places = new (int, int)[chunks.Count];
        foreach (int i in Enumerable.Range(0, chunks.Count).OrderBy(i => chunks[i].Start))
        {
            var chunk = chunks[i];
            if (fetch.Count > 0 && fetch[^1] is var last && chunk.Start <= last.Start + last.Length + Gap
                && Math.Max(chunk.Start + chunk.Length, last.Start + last.Length) - last.Start is var joined && joined <= Array.MaxLength)
                fetch[^1] = new(last.Start, (int)joined);
            else
                fetch.Add(chunk);
            places[i] = (fetch.Count - 1, (int)(chunk.Start - fetch[^1].Start));
        }
        return (fetch, places);
    }

    /// <summary>False only if the bounds prove that no row makes the condition true.</summary>
    public static bool MayMatch(Expr<bool> condition, Func<string, ColumnBounds?> bounds) => Outcomes(condition, bounds).True;

    // Whether some row may make the expression true, and whether some row may make it false. A missing result is neither.
    private static (bool True, bool False) Outcomes(Expr e, Func<string, ColumnBounds?> bounds)
    {
        switch (e.Op)
        {
            case ExprOp.And:
            case ExprOp.Or:
            {
                var a = Outcomes(e.Operands[0], bounds);
                var b = Outcomes(e.Operands[1], bounds);
                return e.Op == ExprOp.And ? (a.True && b.True, a.False || b.False) : (a.True || b.True, a.False && b.False);
            }
            case ExprOp.Not:
            {
                var a = Outcomes(e.Operands[0], bounds);
                return (a.False, a.True);
            }
            case ExprOp.IsMissing when e.Operands[0].Op == ExprOp.Column && bounds(e.Operands[0].ColumnNames.First()) is { } c:
                return (c.Missing != 0, c.Missing != c.Rows);
            case ExprOp.Less or ExprOp.LessOrEqual or ExprOp.Greater or ExprOp.GreaterOrEqual or ExprOp.Is or ExprOp.IsNot:
            {
                var (left, right, op) = (e.Operands[0], e.Operands[1], e.Op);
                if (left.Op == ExprOp.Literal)
                    (left, right, op) = (right, left, op switch
                    {
                        ExprOp.Less => ExprOp.Greater, ExprOp.LessOrEqual => ExprOp.GreaterOrEqual,
                        ExprOp.Greater => ExprOp.Less, ExprOp.GreaterOrEqual => ExprOp.LessOrEqual, _ => op
                    });
                if (left.Op != ExprOp.Column || Literal(right) is not { } value
                    || bounds(left.ColumnNames.First()) is not { } column)
                    return (true, true);
                return Compare(op, column, value);
            }
            default:
                return (true, true);
        }
    }

    private static (bool, bool) Compare(ExprOp op, ColumnBounds c, Scalar value)
    {
        if (c.Missing == c.Rows)
            return (false, false);
        // A NaN compares as false with everything, but is not equal to anything either. Minimum and maximum leave it out.
        bool nan = c.Floating && c.Nans != 0;
        bool numbers = !(c.Floating && c.Nans is { } n && c.Missing is { } m && n >= c.Rows - m);
        if (value.IsNaN)
            return (op == ExprOp.IsNot, op != ExprOp.IsNot);

        // -1, 0 or 1 for how a bound stands to the value; null where that is not known.
        int? low = c.Min?.CompareTo(value) is { } l ? Math.Sign(l) : null;
        int? high = c.Max?.CompareTo(value) is { } h ? Math.Sign(h) : null;
        bool below = numbers && low is not (0 or 1);          // some number may be less than the value
        bool above = numbers && high is not (0 or -1);        // some may be more
        bool atMost = numbers && low is not 1;
        bool atLeast = numbers && high is not -1;
        bool equal = numbers && low is not 1 && high is not -1;
        bool other = numbers && !(low == 0 && high == 0);
        return op switch
        {
            ExprOp.Less => (below, atLeast || nan),
            ExprOp.LessOrEqual => (atMost, above || nan),
            ExprOp.Greater => (above, atMost || nan),
            ExprOp.GreaterOrEqual => (atLeast, below || nan),
            ExprOp.Is => (equal, other || nan),
            _ => (other || nan, equal)
        };
    }

    private static Scalar? Literal(Expr e) => e switch
    {
        Literal<bool> v => new(Whole: v.Value ? 1 : 0),
        Literal<sbyte> v => new(Whole: v.Value),
        Literal<short> v => new(Whole: v.Value),
        Literal<int> v => new(Whole: v.Value),
        Literal<long> v => new(Whole: v.Value),
        Literal<byte> v => new(Whole: v.Value),
        Literal<ushort> v => new(Whole: v.Value),
        Literal<uint> v => new(Whole: v.Value),
        Literal<ulong> v => new(Whole: v.Value),
        Literal<Half> v => new(Real: (double)v.Value),
        Literal<float> v => new(Real: v.Value),
        Literal<double> v => new(Real: v.Value),
        Literal<decimal> v => new(Decimal: v.Value),
        Literal<string> v => new(Bytes: Encoding.UTF8.GetBytes(v.Value)),
        Literal<byte[]> v => new(Bytes: v.Value),
        Literal<DateTime> v => new(Whole: v.Value.Ticks - DateTime.UnixEpoch.Ticks),
        Literal<DateOnly> v => new(Whole: v.Value.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber),
        Literal<TimeOnly> v => new(Whole: v.Value.Ticks),
        Literal<Guid> v => new(Bytes: v.Value.ToByteArray(bigEndian: true)),
        _ => null
    };

    /// <summary>A minimum or maximum as the footer holds it, or null where it says nothing that can be used.</summary>
    /// <param name="type">The type of the column in the file.</param>
    public static Scalar? Bound(byte[]? bytes, Leaf leaf, DataType type)
    {
        if (bytes is null || leaf.Physical == PhysicalType.Int96)
            return null;
        if (leaf.Physical != PhysicalType.ByteArray && bytes.Length != leaf.Width)
            return null;
        switch (type.Kind)
        {
            case DataKind.Text or DataKind.Bytes or DataKind.Uuid:
                return new(Bytes: bytes);
            case DataKind.Decimal:
            {
                Int128 number;
                if (leaf.Physical == PhysicalType.Int32)
                    number = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                else if (leaf.Physical == PhysicalType.Int64)
                    number = BinaryPrimitives.ReadInt64LittleEndian(bytes);
                else if (bytes.Length is > 0 and <= 16)
                    number = Assembly.Decimal(bytes);
                else
                    return null;
                var magnitude = (UInt128)Int128.Abs(number);
                return magnitude >> 96 != 0 || type.Scale > 28 ? null
                    : new(Decimal: new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), (int)(uint)(magnitude >> 64), number < 0, (byte)type.Scale));
            }
        }
        Int128 whole = leaf.Physical switch
        {
            PhysicalType.Boolean => bytes[0] & 1,
            PhysicalType.Int32 => type.Kind is DataKind.UInt8 or DataKind.UInt16 or DataKind.UInt32
                ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadInt32LittleEndian(bytes),
            PhysicalType.Int64 => type.Kind == DataKind.UInt64
                ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadInt64LittleEndian(bytes),
            _ => 0
        };
        double? real = leaf.Physical switch
        {
            PhysicalType.Float => BinaryPrimitives.ReadSingleLittleEndian(bytes),
            PhysicalType.Double => BinaryPrimitives.ReadDoubleLittleEndian(bytes),
            _ => type.Kind == DataKind.Float16 ? (double)BinaryPrimitives.ReadHalfLittleEndian(bytes) : null
        };
        if (real is { } r)
            return double.IsNaN(r) ? null : new(Real: r);
        if (type.Kind is DataKind.Time or DataKind.Timestamp)
        {
            // In ticks, rounded down as the value of a row is.
            whole = type.Unit switch
            {
                TimeUnit.Millisecond => whole * TimeSpan.TicksPerMillisecond,
                TimeUnit.Microsecond => whole * TimeSpan.TicksPerMicrosecond,
                _ => whole / 100 - (whole % 100 < 0 ? 1 : 0)
            };
        }
        return new(Whole: whole);
    }
}
