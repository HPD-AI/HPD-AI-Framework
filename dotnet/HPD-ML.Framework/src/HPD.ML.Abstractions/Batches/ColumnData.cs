using System.Runtime.CompilerServices;

namespace HPD.ML.Abstractions;

/// <summary>
/// One column's memory and type, of any kind. Disposing one returns pool memory early; one that is never disposed is
/// collected. <see cref="Slice"/> and
/// <see cref="Retain"/> give further ones with their own hold. Read it through the typed views.
/// </summary>
public sealed partial class ColumnData : IDisposable
{
    // Values holds fixed-width values, text views, dictionary or category codes, or sparse values.
    private Block? _validity, _values, _offsets, _indices, _elementValidity;
    private Block[] _data = [];                  // the bytes of text that is not inline
    private LargeValue?[]? _large;
    private int _offset;                         // the first row, in everything but the children of a struct
    private int _disposed;
    private bool _kept;                           // in ordinary memory for the caller to keep: disposing does nothing

    internal ColumnData[] Children { get; private set; } = [];  // struct fields, list values, or a dictionary

    public DataType Type { get; }
    public int Length { get; private set; }

    private ColumnData(DataType type, int length) => (Type, Length) = (type, length);

    internal int Width => Type.Kind == DataKind.Vector ? Type.Size : 1;

    private void CheckLive() => ObjectDisposedException.ThrowIf(_disposed != 0, this);

    public Validity Validity
    {
        get
        {
            CheckLive();
            return new(_validity is null ? default : _validity.Span<byte>(), _validity is null ? 0 : _offset, Length);
        }
    }

    internal Validity ElementValidity
    {
        get
        {
            if (Type.Kind != DataKind.Vector)
                return Validity;
            CheckLive();
            return new(_elementValidity is null ? default : _elementValidity.Span<byte>(),
                _elementValidity is null ? 0 : _offset * Width, Length * Width);
        }
    }

    public bool IsMissing(int row) => !Validity[row];

    /// <summary>The typed view of a column of numbers, yes or no, or other fixed-width values, or of vectors of them.</summary>
    public Column<T> Column<T>() where T : unmanaged
    {
        var element = Type.Kind == DataKind.Vector ? Type.Element! : Type;
        if (element.Storage != typeof(T) || Type.Kind == DataKind.Categorical)
            throw Wrong($"values stored as {typeof(T).Name}");
        CheckLive();
        return new(this);
    }

    public TypedColumn<T> Typed<T>() where T : unmanaged
    {
        if (Type.Kind != KindOf<T>())
            throw Wrong($"{typeof(T).Name}");
        CheckLive();
        return new(this);
    }

    public TextColumn Text() => Checked(Type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical, "text or bytes") ? new(this) : default;
    public CategoricalColumn Categorical() => Checked(Type.Kind == DataKind.Categorical, "categories") ? new(this) : default;
    public ListColumn List() => Checked(Type.Kind is DataKind.List or DataKind.Map, "lists") ? new(this) : default;
    public StructColumn Struct() => Checked(Type.Kind == DataKind.Struct, "structs") ? new(this) : default;
    public LargeColumn Large() => Checked(Type.Kind == DataKind.Large, "large values") ? new(this) : default;

    public SparseColumn<T> Sparse<T>() where T : unmanaged
        => Checked(Type.Kind == DataKind.Sparse && Type.Element!.Storage == typeof(T), $"sparse vectors of {typeof(T).Name}") ? new(this) : default;

    private bool Checked(bool right, string expected)
    {
        if (!right)
            throw Wrong(expected);
        CheckLive();
        return true;
    }

    private InvalidOperationException Wrong(string expected)
        => new($"The column holds {Type}, not {expected}. Read it as what it holds, or convert it.");

    internal static DataKind? KindOf<T>()
        => typeof(T) == typeof(DateTime) ? DataKind.Timestamp
        : typeof(T) == typeof(DateOnly) ? DataKind.Date
        : typeof(T) == typeof(TimeOnly) ? DataKind.Time
        : typeof(T) == typeof(decimal) ? DataKind.Decimal
        : typeof(T) == typeof(Guid) ? DataKind.Uuid
        : null;

    internal ReadOnlySpan<T> Fixed<T>() where T : unmanaged
    {
        CheckLive();
        return _values!.Span<T>().Slice(_offset * Width, Length * Width);
    }

    internal ReadOnlySpan<byte> FixedBytes(int row)
    {
        CheckLive();
        int width = Type.Kind == DataKind.Vector ? Type.Element!.ByteWidth * Type.Size : Type.ByteWidth;
        return _values!.Span<byte>().Slice((_offset + row) * width, width);
    }

    internal ReadOnlySpan<int> Offsets
    {
        get
        {
            CheckLive();
            return _offsets!.Span<int>().Slice(_offset, Length + 1);
        }
    }

    /// <summary>The stored values of all rows of a column of a fixed width.</summary>
    internal ReadOnlySpan<byte> AllBytes()
    {
        CheckLive();
        int width = Type.Kind == DataKind.Vector ? Type.Element!.ByteWidth * Type.Size : Type.ByteWidth;
        return _values!.Span<byte>().Slice(_offset * width, Length * width);
    }

    internal ReadOnlySpan<byte> SparseBytes(int from, int count)
    {
        CheckLive();
        return _values!.Span<byte>().Slice(from, count);
    }

    internal ReadOnlySpan<int> SparseIndices
    {
        get
        {
            CheckLive();
            return _indices!.Span<int>()[..SparseEnd];
        }
    }

    private int SparseEnd => _offsets!.Span<int>()[_offset + Length];

    internal ReadOnlySpan<T> SparseValues<T>() where T : unmanaged
    {
        CheckLive();
        return _values!.Span<T>()[..SparseEnd];
    }

    internal Validity SparseValidity(int from, int count)
        => new(_elementValidity is null ? default : _elementValidity.Span<byte>(), _elementValidity is null ? 0 : from, count);

    internal ReadOnlySpan<LargeValue?> LargeValues
    {
        get
        {
            CheckLive();
            return _large.AsSpan(_offset, Length);
        }
    }

    internal ReadOnlySpan<byte> Utf8(int row)
    {
        CheckLive();
        if ((uint)row >= (uint)Length)
            throw new ArgumentOutOfRangeException(nameof(row), row, $"There are {Length} rows.");
        if (IsMissing(row))
            return default;
        if (Type.Categories is { } map)
            return map.Utf8(Fixed<int>()[row]);
        if (Children.Length == 1)
            return Children[0].Utf8(Fixed<int>()[row]);
        ref readonly var view = ref _values!.Span<TextView>()[_offset + row];
        return view.IsInline ? TextView.Inline(in view) : _data[view.Buffer].Span<byte>().Slice(view.Offset, view.Length);
    }

    /// <summary>About how much memory a row adds to a batch.</summary>
    internal long RowBytes(int row)
    {
        switch (Type.Kind)
        {
            case DataKind.Text or DataKind.Bytes:
                return 16 + Utf8(row).Length;
            case DataKind.Vector:
                return (long)Type.Element!.ByteWidth * Type.Size;
            case DataKind.Sparse:
                var offsets = Offsets;
                return 4 + (offsets[row + 1] - offsets[row]) * (4L + Type.Element!.ByteWidth);
            case DataKind.List or DataKind.Map:
                long bytes = 4;
                for (int k = Offsets[row]; k < Offsets[row + 1]; k++)
                    bytes += Children[0].RowBytes(k);
                return bytes;
            case DataKind.Struct:
                long sum = 0;
                foreach (var child in Children)
                    sum += child.RowBytes(row);
                return sum;
            case DataKind.Large:
                return 8;
            default:
                return Type.ByteWidth;
        }
    }

    /// <summary>What <see cref="RowBytes"/> gives for every row, or null where it differs from row to row.</summary>
    internal static long? FixedRowBytes(DataType type)
    {
        if (type.Kind == DataKind.Vector)
            return (long)type.Element!.ByteWidth * type.Size;
        if (type.Kind == DataKind.Large)
            return 8;
        if (type.Kind != DataKind.Struct)
            return type.ByteWidth > 0 ? type.ByteWidth : null;
        long sum = 0;
        foreach (var field in type.Fields)
        {
            if (FixedRowBytes(field.Type) is not { } bytes)
                return null;
            sum += bytes;
        }
        return sum;
    }

    /// <summary>The value of a row as a .NET date, time, decimal or UUID, converted from what is stored.</summary>
    internal T Read<T>(int row) where T : unmanaged
    {
        if (typeof(T) == typeof(DateTime))
            return (T)(object)new DateTime(DateTime.UnixEpoch.Ticks + ToTicks(Fixed<long>()[row], Type.Unit),
                Type.TimeZone is null ? DateTimeKind.Unspecified : DateTimeKind.Utc);
        if (typeof(T) == typeof(DateOnly))
            return (T)(object)DateOnly.FromDayNumber(checked(Fixed<int>()[row] + DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber));
        if (typeof(T) == typeof(TimeOnly))
            return (T)(object)new TimeOnly(ToTicks(Fixed<long>()[row], Type.Unit));
        if (typeof(T) == typeof(decimal))
            return (T)(object)ToDecimal(Fixed<Int128>()[row], Type.Scale);
        if (typeof(T) == typeof(Guid))
        {
            Span<byte> bytes = stackalloc byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(bytes, Fixed<UInt128>()[row]);
            return (T)(object)new Guid(bytes, bigEndian: true);
        }
        return Fixed<T>()[row];
    }

    private static long ToTicks(long value, TimeUnit unit) => unit switch
    {
        TimeUnit.Second => checked(value * TimeSpan.TicksPerSecond),
        TimeUnit.Millisecond => checked(value * TimeSpan.TicksPerMillisecond),
        TimeUnit.Microsecond => checked(value * TimeSpan.TicksPerMicrosecond),
        _ => value / 100 - (value % 100 < 0 ? 1 : 0)
    };

    private static decimal ToDecimal(Int128 number, int scale)
    {
        // A decimal has 96 bits and a scale of 28 at most.
        var magnitude = (UInt128)Int128.Abs(number);
        while (scale > 0 && (scale > 28 || magnitude >> 96 != 0) && magnitude % 10 == 0)
            (magnitude, scale) = (magnitude / 10, scale - 1);
        if (magnitude >> 96 != 0 || scale > 28)
            throw new OverflowException($"The stored number {number} at scale {scale} does not fit a .NET decimal. Read it as Int128.");
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), (int)(uint)(magnitude >> 64), number < 0, (byte)scale);
    }

    /// <summary>A further column over the same memory, with its own hold.</summary>
    public ColumnData Retain() => Slice(0, Length);

    /// <summary>Some rows, sharing the memory, with their own hold.</summary>
    public ColumnData Slice(int start, int length)
    {
        CheckLive();
        if (start < 0 || length < 0 || start > Length - length)
            throw new ArgumentOutOfRangeException(nameof(start), $"Rows {start} to {(long)start + length} are not within the {Length} rows.");
        var slice = new ColumnData(Type, length)
        {
            _offset = _offset + start,
            _validity = _validity?.Retain(),
            _values = _values?.Retain(),
            _offsets = _offsets?.Retain(),
            _indices = _indices?.Retain(),
            _elementValidity = _elementValidity?.Retain(),
            _large = _large,
            _data = _data.Length == 0 ? _data : Array.ConvertAll(_data, b => b.Retain()),
        };
        if (Children.Length > 0)
            slice.Children = Type.Kind == DataKind.Struct
                ? Array.ConvertAll(Children, c => c.Slice(start, length))
                : Array.ConvertAll(Children, c => c.Retain());
        return slice;
    }

    /// <summary>
    /// This column in ordinary memory, for as long as anything refers to it. What is in a pool's memory is copied, once
    /// for all that <paramref name="moved"/> is given for. This column stays the caller's.
    /// </summary>
    internal ColumnData Keep(Dictionary<Block, Block> moved)
    {
        CheckLive();
        return new ColumnData(Type, Length)
        {
            _kept = true,
            _offset = _offset,
            _validity = Move(_validity),
            _values = Move(_values),
            _offsets = Move(_offsets),
            _indices = Move(_indices),
            _elementValidity = Move(_elementValidity),
            _large = _large,
            _data = _data.Length == 0 ? _data : Array.ConvertAll(_data, b => Move(b)!),
            Children = Array.ConvertAll(Children, c => c.Keep(moved))
        };

        Block? Move(Block? block)
        {
            if (block is not PooledBlock)
                return block?.Retain();
            if (moved.TryGetValue(block, out var kept))
                return kept.Retain();
            return moved[block] = new HeldBlock<byte>(block.Bytes[..block.Used].ToArray());
        }
    }

    /// <summary>Adds the pool memory that this column holds, which disposing its last holder gives back.</summary>
    internal void PoolMemory(HashSet<Block> blocks)
    {
        foreach (var block in (ReadOnlySpan<Block?>)[_validity, _values, _offsets, _indices, _elementValidity, .. _data])
            if (block is PooledBlock)
                blocks.Add(block);
        foreach (var child in Children)
            child.PoolMemory(blocks);
    }

    public void Dispose()
    {
        if (_kept || Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _validity?.Release();
        _values?.Release();
        _offsets?.Release();
        _indices?.Release();
        _elementValidity?.Release();
        foreach (var block in _data)
            block.Release();
        foreach (var child in Children)
            child.Dispose();
    }
}
