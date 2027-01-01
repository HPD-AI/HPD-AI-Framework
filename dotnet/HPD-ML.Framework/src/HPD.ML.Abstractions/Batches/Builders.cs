using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace HPD.ML.Abstractions;

/// <summary>Values appended to pool memory that grows as needed.</summary>
internal struct BlockBuilder<T>(BatchPool pool) : IDisposable where T : unmanaged
{
    private Block? _block;

    public int Count { get; private set; }
    public readonly Span<T> Written => _block is null ? default : _block.Span<T>()[..Count];

    public BlockBuilder(BatchPool pool, Block block, int count) : this(pool) => (_block, Count) = (block, count);

    /// <summary>Space for <paramref name="count"/> more values, zeroed, which now count as written.</summary>
    public unsafe Span<T> Extend(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        long needed = (long)Count + count;
        if (_block is null || needed > _block.Size / sizeof(T))
        {
            var bigger = pool.Rent(needed * sizeof(T));
            if (_block is not null)
            {
                Written.CopyTo(bigger.Span<T>());
                _block.Release();
            }
            _block = bigger;
        }
        var added = _block.Span<T>().Slice(Count, count);
        added.Clear();
        Count += count;
        return added;
    }

    public void Add(T value) => Extend(1)[0] = value;

    /// <summary>Gives up what was written; the caller now holds it.</summary>
    public Block Take()
    {
        var block = _block ?? pool.Rent(0);
        block.Used = Count * Unsafe.SizeOf<T>();
        (_block, Count) = (null, 0);
        return block;
    }

    public void Dispose()
    {
        _block?.Release();
        (_block, Count) = (null, 0);
    }
}

/// <summary>Validity bits, which take no memory until something is missing.</summary>
internal sealed class BitBuilder(BatchPool pool) : IDisposable
{
    private BlockBuilder<byte> _bytes = new(pool);
    private bool _any;

    public int Count { get; private set; }

    public bool this[int index] => !_any || Validity.GetBit(_bytes.Written, index);

    public void Add(bool valid, int count = 1)
    {
        if (!valid && count > 0)
            Materialize();
        if (_any)
        {
            int bytes = (int)(((long)Count + count + 7) / 8);
            _bytes.Extend(bytes - _bytes.Count);
            if (valid)
                for (int i = 0; i < count; i++)
                    Validity.SetBit(_bytes.Written, Count + i, true);
        }
        Count += count;
    }

    public void Clear(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
        Materialize();
        Validity.SetBit(_bytes.Written, index, false);
    }

    private void Materialize()
    {
        if (_any)
            return;
        _any = true;
        var bytes = _bytes.Extend((Count + 7) / 8);
        bytes.Fill(0xFF);
        if ((Count & 7) != 0)
            bytes[^1] = (byte)((1 << (Count & 7)) - 1);
    }

    /// <summary>The bits, or null if nothing is missing.</summary>
    public Block? Take()
    {
        var block = _any ? _bytes.Take() : null;
        (_any, Count) = (false, 0);
        return block;
    }

    public void Dispose()
    {
        _bytes.Dispose();
        (_any, Count) = (false, 0);
    }
}

/// <summary>
/// Writes a column of fixed-width values, or of vectors of them, of a number of rows that need not be known. For a
/// vector, each row is appended as its values. Dispose it; <see cref="Finish"/> hands the column over.
/// </summary>
/// <remarks><c>writer *= 1.1f</c> and the like change what is written in place; missing values stay 0.</remarks>
public sealed class ColumnWriter<T> : IDisposable where T : unmanaged
{
    private readonly BatchPool _pool;
    private readonly int _width;
    private BlockBuilder<T> _values;
    private readonly BitBuilder _valid;                  // per value
    private readonly BitBuilder _rows;                   // per row of a vector: whether the row is there

    public DataType Type { get; }

    public ColumnWriter(DataType? type = null, int capacity = 0, BatchPool? pool = null)
    {
        Type = type ?? DataType.Of<T>();
        var element = Type.Kind == DataKind.Vector ? Type.Element! : Type;
        if (element.Storage != typeof(T) || Type.Kind == DataKind.Categorical)
            throw new ArgumentException($"A column of {Type} is not written as {typeof(T).Name}.");
        _pool = pool ?? BatchPool.Shared;
        _width = Type.Kind == DataKind.Vector ? Type.Size : 1;
        _values = new(_pool);
        _valid = new(_pool);
        _rows = new(_pool);
        if (capacity > 0)
        {
            _values.Extend(checked(capacity * _width));
            _values = new(_pool, _values.Take(), 0);
        }
    }

    /// <summary>Takes a column to change it. Its memory is copied first if it is borrowed or held twice.</summary>
    public static ColumnWriter<T> Edit(ColumnData column, BatchPool? pool = null)
    {
        using (column)
        {
            var writer = new ColumnWriter<T>(column.Type, 0, pool);
            var view = column.Column<T>();
            var valid = view.ElementValidity;
            for (int i = 0; i < valid.Length; i++)
                writer._valid.Add(valid[i]);
            if (writer._width > 1 || column.Type.Kind == DataKind.Vector)
            {
                var rows = view.Validity;
                for (int row = 0; row < rows.Length; row++)
                    writer.MarkRow(row, rows[row]);
            }
            int count = view.Values.Length;
            if (column.TakeValues() is { } block)
                writer._values = new(writer._pool, block, count);
            else
                view.Values.CopyTo(writer._values.Extend(count));
            return writer;
        }
    }

    private void MarkRow(int row, bool valid)
    {
        if (_rows.Count < row)
            _rows.Add(true, row - _rows.Count);
        _rows.Add(valid);
    }

    /// <summary>The number of values written: rows, times the width for a vector.</summary>
    public int Count => _values.Count;

    /// <summary>What has been written, to read or change.</summary>
    public Span<T> Values => _values.Written;

    public void Append(T value)
    {
        _values.Add(value);
        _valid.Add(true);
    }

    public void Append(ReadOnlySpan<T> values)
    {
        values.CopyTo(_values.Extend(values.Length));
        _valid.Add(true, values.Length);
    }

    /// <summary>Appends values to be written into the span, all of which are there.</summary>
    public Span<T> AppendSpan(int count)
    {
        var span = _values.Extend(count);
        _valid.Add(true, count);
        return span;
    }

    /// <summary>One missing value: a row, or for a vector one value within a row.</summary>
    public void AppendMissing()
    {
        _values.Extend(1);
        _valid.Add(false);
    }

    /// <summary>A missing row, which for a vector covers all its values.</summary>
    public void AppendMissingRow()
    {
        if (Count % _width != 0)
            throw new InvalidOperationException($"The row before has {Count % _width} of its {_width} values. Finish it first.");
        if (Type.Kind == DataKind.Vector)
            MarkRow(Count / _width, false);
        _values.Extend(_width);
        _valid.Add(false, _width);
    }

    public void SetMissing(int index)
    {
        _valid.Clear(index);
        Values[index] = default;
    }

    internal void ZeroMissing()
    {
        var values = Values;
        for (int i = 0; i < values.Length; i++)
            if (!_valid[i])
                values[i] = default;
    }

    /// <summary>The column written. The writer is then empty and can be used again.</summary>
    public ColumnData Finish()
    {
        if (Count % _width != 0)
            throw new InvalidOperationException($"The last row has {Count % _width} of its {_width} values. Append the rest.");
        int length = Count / _width;
        if (_rows.Count > 0 && _rows.Count < length)
            _rows.Add(true, length - _rows.Count);
        var values = _values.Take();
        var valid = _valid.Take();
        return Type.Kind == DataKind.Vector
            ? ColumnData.Made(Type, length, _rows.Take(), values, elementValidity: valid)
            : ColumnData.Made(Type, length, valid, values);
    }

    public void Dispose()
    {
        _values.Dispose();
        _valid.Dispose();
        _rows.Dispose();
    }
}

/// <summary>Compound operators that change a writer's values in place.</summary>
public static class ColumnWriterOperators
{
    extension<T>(ColumnWriter<T> writer) where T : unmanaged, INumber<T>
    {
        public void operator +=(T value)
        {
            TensorPrimitives.Add<T>(writer.Values, value, writer.Values);
            writer.ZeroMissing();
        }

        public void operator -=(T value)
        {
            TensorPrimitives.Subtract<T>(writer.Values, value, writer.Values);
            writer.ZeroMissing();
        }

        public void operator *=(T value)
        {
            TensorPrimitives.Multiply<T>(writer.Values, value, writer.Values);
            writer.ZeroMissing();
        }

        public void operator /=(T value)
        {
            TensorPrimitives.Divide<T>(writer.Values, value, writer.Values);
            writer.ZeroMissing();
        }
    }
}

/// <summary>Writes a column of text or bytes.</summary>
public sealed class TextBuilder : IDisposable
{
    private const int DataBlock = 1 << 20;

    private readonly BatchPool _pool;
    private readonly bool _replaceInvalid;
    private BlockBuilder<TextView> _views;
    private readonly BitBuilder _valid;
    private readonly List<Block> _data = [];
    private int _used;                                  // of the last data block

    public DataType Type { get; }

    /// <param name="type">Text (the default) or Bytes.</param>
    /// <param name="replaceInvalid">Replace bytes that are not UTF-8 rather than refuse them.</param>
    public TextBuilder(DataType? type = null, bool replaceInvalid = false, BatchPool? pool = null)
    {
        Type = type ?? DataType.Text;
        if (Type.Kind is not (DataKind.Text or DataKind.Bytes))
            throw new ArgumentException($"A TextBuilder writes Text or Bytes, not {Type}.");
        _replaceInvalid = replaceInvalid;
        _pool = pool ?? BatchPool.Shared;
        _views = new(_pool);
        _valid = new(_pool);
    }

    public int Count => _views.Count;

    /// <summary>The memory the column takes so far, to bound a batch by.</summary>
    public long Bytes => _views.Count * 16L + _data.Sum(b => (long)b.Size);

    /// <summary>Appends a text, or a missing value for null.</summary>
    public void Append(string? text)
    {
        if (text is null)
            AppendMissing();
        else if (text.Length <= 256)
        {
            Span<byte> utf8 = stackalloc byte[768];
            Add(utf8[..Encoding.UTF8.GetBytes(text, utf8)]);
        }
        else
            Add(Encoding.UTF8.GetBytes(text));
    }

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (Type.Kind == DataKind.Text && !Utf8.IsValid(bytes))
        {
            if (!_replaceInvalid)
                throw new InvalidDataException($"The text of row {Count} is not valid UTF-8. Fix the data, or ask for replacing invalid bytes.");
            Add(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)));
            return;
        }
        Add(bytes);
    }

    private void Add(ReadOnlySpan<byte> bytes)
    {
        TextView view = default;
        if (bytes.Length <= TextView.InlineLength)
        {
            Span<byte> raw = stackalloc byte[16];
            raw.Clear();
            BitConverter.TryWriteBytes(raw, bytes.Length);
            bytes.CopyTo(raw[4..]);
            view = System.Runtime.InteropServices.MemoryMarshal.Read<TextView>(raw);
        }
        else
        {
            if (_data.Count == 0 || bytes.Length > _data[^1].Size - _used)
            {
                _data.Add(_pool.Rent(Math.Max(bytes.Length, Math.Min(DataBlock, 256 << Math.Min(2 * _data.Count, 20)))));
                _used = 0;
            }
            bytes.CopyTo(_data[^1].Span<byte>()[_used..]);
            view = new(bytes.Length, System.Runtime.InteropServices.MemoryMarshal.Read<int>(bytes), _data.Count - 1, _used);
            _used += bytes.Length;
            _data[^1].Used = _used;
        }
        _views.Add(view);
        _valid.Add(true);
    }

    public void AppendMissing()
    {
        _views.Extend(1);
        _valid.Add(false);
    }

    public ColumnData Finish()
    {
        int length = Count;
        var column = ColumnData.Made(Type, length, _valid.Take(), _views.Take(), data: [.. _data]);
        _data.Clear();
        _used = 0;
        return column;
    }

    public void Dispose()
    {
        _views.Dispose();
        _valid.Dispose();
        foreach (var block in _data)
            block.Release();
        _data.Clear();
    }
}

/// <summary>Writes the rows of a list or map column: how many values each row has. The values are a column of their own.</summary>
public sealed class ListBuilder : IDisposable
{
    private BlockBuilder<int> _offsets;
    private readonly BitBuilder _valid;
    private int _end;

    public ListBuilder(BatchPool? pool = null)
    {
        _offsets = new(pool ??= BatchPool.Shared);
        _valid = new(pool);
    }

    public int Count => _valid.Count;

    /// <summary>A row of the next <paramref name="count"/> values.</summary>
    public void Append(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_offsets.Count == 0)
            _offsets.Add(0);
        _end = checked(_end + count);
        _offsets.Add(_end);
        _valid.Add(true);
    }

    public void AppendMissing()
    {
        Append(0);
        _valid.Clear(Count - 1);
    }

    /// <summary>The column of the rows over their values. Takes ownership of the values.</summary>
    /// <param name="type">A Map type where the values are its entries; by default a list of what the values are.</param>
    public ColumnData Finish(ColumnData values, DataType? type = null)
    {
        type ??= DataType.List(values.Type);
        if (values.Length != _end || type.Kind is not (DataKind.List or DataKind.Map) || !type.Element!.Equals(values.Type))
        {
            string problem = $"The rows take {_end} values of {type.Element}, but there are {values.Length} of {values.Type}.";
            values.Dispose();
            throw new ArgumentException(problem);
        }
        if (_offsets.Count == 0)
            _offsets.Add(0);
        int length = Count;
        _end = 0;
        return ColumnData.Made(type, length, _valid.Take(), offsets: _offsets.Take(), children: [values]);
    }

    public void Dispose()
    {
        _offsets.Dispose();
        _valid.Dispose();
    }
}

/// <summary>Writes a column of sparse vectors.</summary>
public sealed class SparseBuilder<T> : IDisposable where T : unmanaged
{
    private BlockBuilder<int> _offsets, _indices;
    private BlockBuilder<T> _values;
    private readonly BitBuilder _valid, _values_valid;

    public DataType Type { get; }

    /// <param name="size">The length of the vector that a row stands for.</param>
    public SparseBuilder(int size, BatchPool? pool = null)
    {
        Type = DataType.Sparse(DataType.Of<T>(), size);
        pool ??= BatchPool.Shared;
        (_offsets, _indices, _values) = (new(pool), new(pool), new(pool));
        (_valid, _values_valid) = (new(pool), new(pool));
    }

    public int Count => _valid.Count;

    /// <summary>A row. The indices rise, and are below the size.</summary>
    /// <param name="missing">Positions within <paramref name="values"/> that are missing.</param>
    public void Append(ReadOnlySpan<int> indices, ReadOnlySpan<T> values, ReadOnlySpan<int> missing = default)
    {
        if (indices.Length != values.Length)
            throw new ArgumentException($"There are {indices.Length} indices for {values.Length} values.");
        for (int i = 0, before = -1; i < indices.Length; before = indices[i++])
            if (indices[i] <= before || indices[i] >= Type.Size)
                throw new ArgumentException($"Row {Count} has index {indices[i]} after {before}. Indices rise and are below {Type.Size}.");
        foreach (int position in missing)
            if ((uint)position >= (uint)values.Length)
                throw new ArgumentOutOfRangeException(nameof(missing), position, $"Row {Count} has {values.Length} values.");
        int start = _values.Count;
        indices.CopyTo(_indices.Extend(indices.Length));
        values.CopyTo(_values.Extend(values.Length));
        _values_valid.Add(true, values.Length);
        foreach (int position in missing)
        {
            _values_valid.Clear(start + position);
            _values.Written[start + position] = default;
        }
        End(true);
    }

    public void AppendMissing() => End(false);

    private void End(bool valid)
    {
        if (_offsets.Count == 0)
            _offsets.Add(0);
        _offsets.Add(_values.Count);
        _valid.Add(valid);
    }

    public ColumnData Finish()
    {
        if (_offsets.Count == 0)
            _offsets.Add(0);
        int length = Count;
        return ColumnData.Made(Type, length, _valid.Take(), _values.Take(), _offsets.Take(), _indices.Take(), _values_valid.Take());
    }

    public void Dispose()
    {
        _offsets.Dispose();
        _indices.Dispose();
        _values.Dispose();
        _valid.Dispose();
        _values_valid.Dispose();
    }
}
