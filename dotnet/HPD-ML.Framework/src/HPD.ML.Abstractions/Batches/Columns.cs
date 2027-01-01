using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace HPD.ML.Abstractions;

/// <summary>Marks the name of a categorical column: <c>ColumnName&lt;Category&gt;</c>.</summary>
public readonly struct Category;

/// <summary>Marks the name of a sparse column: <c>ColumnName&lt;Sparse&lt;float&gt;&gt;</c>.</summary>
public readonly struct Sparse<T> where T : unmanaged;

/// <summary>
/// A value too large to keep for every row, such as a photo, read when asked for. Several threads may read at once.
/// </summary>
public abstract class LargeValue
{
    /// <summary>The value, of the type that the column's <see cref="DataType.Element"/> declares.</summary>
    public abstract object Read();

    /// <summary>Throws if it surely cannot be read, for example because a file is missing. Much faster than reading.</summary>
    public virtual void Check() { }
}

/// <summary>Numbers, yes or no, or other values of a fixed width: one per row, or a vector per row.</summary>
public readonly ref struct Column<T> where T : unmanaged
{
    private readonly ColumnData _data;

    internal Column(ColumnData data) => _data = data;

    /// <summary>The number of rows.</summary>
    public int Length => _data.Length;

    /// <summary>The number of values in a row: 1 unless the column is a vector.</summary>
    public int Width => _data.Width;

    /// <summary>All values, row after row. The value under a missing one is 0.</summary>
    public ReadOnlySpan<T> Values => _data.Fixed<T>();

    /// <summary>Which rows are there.</summary>
    public Validity Validity => _data.Validity;

    /// <summary>Which of <see cref="Values"/> are there. Values of a missing row are not.</summary>
    public Validity ElementValidity => _data.ElementValidity;

    /// <summary>The value of a row of a column that is not a vector.</summary>
    public T this[int row] => Width == 1 ? Values[row]
        : throw new InvalidOperationException($"A row of this column has {Width} values. Use Row or Values.");

    public ReadOnlySpan<T> Row(int row) => Values.Slice(row * Width, Width);

    /// <summary>The values as a tensor: [rows], or [rows, dimensions of the vector].</summary>
    public ReadOnlyTensorSpan<T> Tensor
    {
        get
        {
            var shape = _data.Type.Shape;
            Span<nint> lengths = new nint[shape.Count + 1];
            lengths[0] = Length;
            for (int i = 0; i < shape.Count; i++)
                lengths[i + 1] = shape[i];
            return new(Values, lengths);
        }
    }
}

/// <summary>
/// Dates, times, decimals and UUIDs as .NET types, converted one by one from the numbers that are stored. A
/// <see cref="DateTime"/> or <see cref="TimeOnly"/> drops what is finer than 100 ns.
/// </summary>
public readonly ref struct TypedColumn<T> where T : unmanaged
{
    private readonly ColumnData _data;

    internal TypedColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    public Validity Validity => _data.Validity;

    /// <summary>The value of a row; of a missing one, what 0 stands for.</summary>
    public T this[int row] => _data.Read<T>(row);
}

/// <summary>16 bytes for one text: the length, then the bytes themselves if 12 at most, else their start and where they are.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal readonly struct TextView
{
    internal const int InlineLength = 12;

    internal readonly int _length;
    internal readonly int _prefix, _buffer, _offset;

    internal TextView(int length, int prefix, int buffer, int offset)
        => (_length, _prefix, _buffer, _offset) = (length, prefix, buffer, offset);

    public int Length => _length;
    public bool IsInline => _length <= InlineLength;
    /// <summary>For a text that is not inline: the number of the data buffer that holds it.</summary>
    public int Buffer => _buffer;
    /// <summary>For a text that is not inline: where in that buffer it starts.</summary>
    public int Offset => _offset;

    internal static ReadOnlySpan<byte> Inline(in TextView view)
        => MemoryMarshal.AsBytes(new ReadOnlySpan<TextView>(in view)).Slice(4, view._length);
}

/// <summary>
/// Text (UTF-8) or bytes. One accessor for plain values, a dictionary and a categorical column. Strings are made when
/// asked for and not kept.
/// </summary>
public readonly ref struct TextColumn
{
    private readonly ColumnData _data;

    internal TextColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    public Validity Validity => _data.Validity;

    /// <summary>Whether rows are codes into a few values. True of one batch says nothing of the next.</summary>
    public bool IsDictionary => _data.Type.Kind == DataKind.Categorical || _data.Children.Length == 1;

    /// <summary>For a dictionary: the code of each row.</summary>
    public ReadOnlySpan<int> Codes => IsDictionary ? _data.Fixed<int>()
        : throw new InvalidOperationException("This batch's column holds plain values, not codes. Check IsDictionary first.");

    public int DictionaryCount => _data.Type.Categories?.Count
        ?? (IsDictionary ? _data.Children[0].Length : throw new InvalidOperationException("This batch's column has no dictionary. Check IsDictionary first."));

    public ReadOnlySpan<byte> Entry(int code) => _data.Type.Categories is { } map ? map.Utf8(code) : _data.Children[0].Utf8(code);

    /// <summary>The bytes of a row; empty for a missing one, which <see cref="Validity"/> tells from an empty text.</summary>
    public ReadOnlySpan<byte> this[int row] => _data.Utf8(row);

    /// <summary>The text of a row, or null if it is missing.</summary>
    public string? GetString(int row) => !Validity[row] ? null
        : _data.Type.Categories is { } map ? map[_data.Fixed<int>()[row]]
        : Encoding.UTF8.GetString(this[row]);
}

public readonly ref struct CategoricalColumn
{
    private readonly ColumnData _data;

    internal CategoricalColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    public Validity Validity => _data.Validity;
    public ReadOnlySpan<int> Codes => _data.Fixed<int>();
    public CategoryMap Categories => _data.Type.Categories!;

    /// <summary>The value of a row, or null if it is missing.</summary>
    public string? this[int row] => Validity[row] ? Categories[Codes[row]] : null;
}

/// <summary>The entries of one row of a sparse column. What is not listed is 0.</summary>
public readonly ref struct SparseRow<T> where T : unmanaged
{
    internal SparseRow(ReadOnlySpan<int> indices, ReadOnlySpan<T> values, Validity validity)
    {
        Indices = indices;
        Values = values;
        Validity = validity;
    }

    public ReadOnlySpan<int> Indices { get; }
    public ReadOnlySpan<T> Values { get; }
    public Validity Validity { get; }
}

/// <summary>Sparse vectors: for each row the indices and values of what it lists.</summary>
public readonly ref struct SparseColumn<T> where T : unmanaged
{
    private readonly ColumnData _data;

    internal SparseColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    /// <summary>The length of the vector that a row stands for.</summary>
    public int Size => _data.Type.Size;
    public Validity Validity => _data.Validity;

    /// <summary>Length + 1 offsets; row i is from Offsets[i] to Offsets[i + 1] of <see cref="Indices"/> and <see cref="Values"/>.</summary>
    public ReadOnlySpan<int> Offsets => _data.Offsets;
    /// <summary>The block of indices. A slice shares it, so use <see cref="Offsets"/> to find a row.</summary>
    public ReadOnlySpan<int> Indices => _data.SparseIndices;
    public ReadOnlySpan<T> Values => _data.SparseValues<T>();

    public SparseRow<T> this[int row]
    {
        get
        {
            var offsets = Offsets;
            int from = offsets[row], count = offsets[row + 1] - from;
            return new(Indices.Slice(from, count), Values.Slice(from, count), _data.SparseValidity(from, count));
        }
    }
}

/// <summary>A list per row, or a map, whose entries are a struct of key and value.</summary>
public readonly ref struct ListColumn
{
    private readonly ColumnData _data;

    internal ListColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    public Validity Validity => _data.Validity;
    /// <summary>Length + 1 offsets into <see cref="Child"/>; row i is from Offsets[i] to Offsets[i + 1].</summary>
    public ReadOnlySpan<int> Offsets => _data.Offsets;
    /// <summary>The values of all lists. It belongs to this column: do not dispose it.</summary>
    public ColumnData Child => _data.Children[0];

    public (int Start, int Count) Range(int row) => (Offsets[row], Offsets[row + 1] - Offsets[row]);
}

public readonly ref struct StructColumn
{
    private readonly ColumnData _data;

    internal StructColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    /// <summary>Which rows are there. A field's own validity says nothing of a missing row.</summary>
    public Validity Validity => _data.Validity;
    public IReadOnlyList<DataField> Fields => _data.Type.Fields;

    /// <summary>A field, row for row. It belongs to this column: do not dispose it.</summary>
    public ColumnData this[int field] => _data.Children[field];

    public ColumnData this[string name]
    {
        get
        {
            for (int i = Fields.Count - 1; i >= 0; i--)
                if (Fields[i].Name == name)
                    return _data.Children[i];
            throw new KeyNotFoundException($"There is no field '{name}'. The fields are: {string.Join(", ", Fields.Select(f => f.Name))}.");
        }
    }
}

public readonly ref struct LargeColumn
{
    private readonly ColumnData _data;

    internal LargeColumn(ColumnData data) => _data = data;

    public int Length => _data.Length;
    public Validity Validity => _data.Validity;
    public LargeValue? this[int row] => _data.LargeValues[row];
}
