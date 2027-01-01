namespace HPD.ML.DataSources;

using System.Buffers;
using System.Globalization;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>Builds one column of a batch from the texts of its fields.</summary>
internal abstract class FieldColumn : IDisposable
{
    /// <summary>Adds the value of a text. False if it is not one of the column's type.</summary>
    public abstract bool Add(ReadOnlySpan<char> text);
    public abstract void Missing();
    public abstract ColumnData Finish();
    public abstract void Dispose();

    private delegate bool Parser<T>(ReadOnlySpan<char> text, out T value);

    public static bool Reads(DataType type) => type.Kind is <= DataKind.Decimal or DataKind.Uuid or DataKind.Text;

    public static FieldColumn For(DataType type, BatchPool pool) => type.Kind switch
    {
        DataKind.Bool => new Fixed<bool>(type, pool, bool.TryParse),
        DataKind.Int8 => Number<sbyte>(type, pool),
        DataKind.Int16 => Number<short>(type, pool),
        DataKind.Int32 => Number<int>(type, pool),
        DataKind.Int64 => Number<long>(type, pool),
        DataKind.UInt8 => Number<byte>(type, pool),
        DataKind.UInt16 => Number<ushort>(type, pool),
        DataKind.UInt32 => Number<uint>(type, pool),
        DataKind.UInt64 => Number<ulong>(type, pool),
        DataKind.Float16 => Number<Half>(type, pool),
        DataKind.Float32 => Number<float>(type, pool),
        DataKind.Float64 => Number<double>(type, pool),
        DataKind.Date => new Fixed<int>(type, pool, Date),
        DataKind.Time => new Fixed<long>(type, pool, (ReadOnlySpan<char> text, out long value) => Time(text, type.Unit, out value)),
        DataKind.Timestamp => new Fixed<long>(type, pool, (ReadOnlySpan<char> text, out long value) => Timestamp(text, type.Unit, out value)),
        DataKind.Decimal => new Fixed<Int128>(type, pool, (ReadOnlySpan<char> text, out Int128 value) => Decimal(text, type, out value)),
        DataKind.Uuid => new Fixed<UInt128>(type, pool, Uuid),
        DataKind.Text => new Texts(pool),
        _ => throw new NotSupportedException($"A text file's column cannot be read as {type}.")
    };

    private static Fixed<T> Number<T>(DataType type, BatchPool pool) where T : unmanaged, ISpanParsable<T>
        => new(type, pool, (ReadOnlySpan<char> text, out T value) => T.TryParse(text, CultureInfo.InvariantCulture, out value));

    private static bool Date(ReadOnlySpan<char> text, out int value)
    {
        bool parsed = DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var date);
        value = date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;
        return parsed;
    }

    private static bool Time(ReadOnlySpan<char> text, TimeUnit unit, out long value)
    {
        value = 0;
        return TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var time) && InUnit(time.Ticks, unit, out value);
    }

    private static bool Timestamp(ReadOnlySpan<char> text, TimeUnit unit, out long value)
    {
        value = 0;
        // A text with an offset becomes UTC; one without stays as it is, whatever the machine's time zone.
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var time)
            && InUnit(time.Ticks - DateTime.UnixEpoch.Ticks, unit, out value);
    }

    // What the unit cannot hold is an error, not dropped.
    private static bool InUnit(long ticks, TimeUnit unit, out long value)
    {
        long per = unit switch
        {
            TimeUnit.Second => TimeSpan.TicksPerSecond,
            TimeUnit.Millisecond => TimeSpan.TicksPerMillisecond,
            TimeUnit.Microsecond => TimeSpan.TicksPerMicrosecond,
            _ => 1
        };
        value = unit == TimeUnit.Nanosecond ? checked(ticks * 100) : ticks / per;
        return ticks % per == 0;
    }

    private static bool Decimal(ReadOnlySpan<char> text, DataType type, out Int128 value)
    {
        value = 0;
        int most = Math.Min(type.Scale, 28);
        if (!decimal.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var number)
            || decimal.Round(number, most) != number)
            return false;
        number = decimal.Round(number, most);
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(number, bits);
        var mantissa = (Int128)new UInt128((uint)bits[2], ((ulong)(uint)bits[1] << 32) | (uint)bits[0]);
        Int128 limit = 1;
        for (int i = 0; i < type.Precision; i++)
            limit *= 10;
        for (int i = number.Scale; i < type.Scale; i++)
        {
            if (mantissa >= limit)
                return false;
            mantissa *= 10;
        }
        value = number < 0 ? -mantissa : mantissa;
        return mantissa < limit;
    }

    private static bool Uuid(ReadOnlySpan<char> text, out UInt128 value)
    {
        bool parsed = Guid.TryParse(text, out var id);
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        value = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes);
        return parsed;
    }

    private sealed class Fixed<T>(DataType type, BatchPool pool, Parser<T> parse) : FieldColumn where T : unmanaged
    {
        private readonly ColumnWriter<T> _values = new(type, TextFileSource.BlockRows, pool);

        public override bool Add(ReadOnlySpan<char> text)
        {
            if (!parse(text, out var value))
                return false;
            _values.Append(value);
            return true;
        }

        public override void Missing() => _values.AppendMissing();
        public override ColumnData Finish() => _values.Finish();
        public override void Dispose() => _values.Dispose();
    }

    private sealed class Texts(BatchPool pool) : FieldColumn
    {
        private readonly TextBuilder _values = new(pool: pool);

        public override bool Add(ReadOnlySpan<char> text)
        {
            byte[]? rented = null;
            Span<byte> utf8 = text.Length <= 256 ? stackalloc byte[768]
                : rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));
            _values.Append(utf8[..Encoding.UTF8.GetBytes(text, utf8)]);
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
            return true;
        }

        public override void Missing() => _values.AppendMissing();
        public override ColumnData Finish() => _values.Finish();
        public override void Dispose() => _values.Dispose();
    }
}
