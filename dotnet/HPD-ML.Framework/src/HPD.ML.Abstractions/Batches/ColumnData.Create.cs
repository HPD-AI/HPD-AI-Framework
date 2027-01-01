using System.Buffers;

namespace HPD.ML.Abstractions;

public sealed partial class ColumnData
{
    /// <summary>A copy of the values. <paramref name="type"/> is needed where T does not say it, as for a timestamp in long.</summary>
    public static ColumnData From<T>(ReadOnlySpan<T> values, DataType? type = null, BatchPool? pool = null) where T : unmanaged
    {
        using var writer = new ColumnWriter<T>(type, values.Length, pool);
        writer.Append(values);
        return writer.Finish();
    }

    /// <summary>A text column; null is missing.</summary>
    public static ColumnData FromText(ReadOnlySpan<string?> values, BatchPool? pool = null)
    {
        using var builder = new TextBuilder(pool: pool);
        foreach (var value in values)
            builder.Append(value);
        return builder.Finish();
    }

    /// <summary>
    /// A column over your own memory, without a copy. It is not aligned to 64 bytes unless yours is. Do not change the
    /// memory while anything holds it; writing to the column copies it first.
    /// </summary>
    public static unsafe ColumnData Borrow<T>(ReadOnlyMemory<T> values, DataType? type = null) where T : unmanaged
    {
        type ??= DataType.Of<T>();
        var element = type.Kind == DataKind.Vector ? type.Element! : type;
        if (element.Storage != typeof(T) || type.Kind == DataKind.Categorical)
            throw new ArgumentException($"A column of {type} is not stored as {typeof(T).Name}.");
        var data = new ColumnData(type, 0);
        if (values.Length % data.Width != 0)
            throw new ArgumentException($"{values.Length} values do not make whole rows of {data.Width}.");
        data.Length = values.Length / data.Width;
        data._values = new Block(values.Pin(), checked(values.Length * sizeof(T)));
        return data;
    }

    /// <summary>Text as codes into a few values. Takes ownership of both.</summary>
    public static ColumnData Dictionary(ColumnData codes, ColumnData values)
    {
        if (codes.Type.Kind != DataKind.Int32 || values.Type.Kind is not (DataKind.Text or DataKind.Bytes)
            || values.Children.Length != 0 || values.Validity.CountMissing() != 0)
        {
            codes.Dispose();
            values.Dispose();
            throw new ArgumentException("A dictionary is made of Int32 codes and plain text or bytes without missing values.");
        }
        return Coded(values.Type, codes, values.Length, [values]);
    }

    /// <summary>A categorical column from its codes. Takes ownership of them.</summary>
    public static ColumnData Categorical(ColumnData codes, CategoryMap categories)
    {
        if (codes.Type.Kind != DataKind.Int32)
        {
            codes.Dispose();
            throw new ArgumentException($"Category codes are Int32, not {codes.Type}.");
        }
        return Coded(DataType.Categorical(categories), codes, categories.Count, []);
    }

    private static ColumnData Coded(DataType type, ColumnData codes, int count, ColumnData[] children)
    {
        var column = new ColumnData(type, codes.Length)
        {
            _offset = codes._offset,
            _validity = codes._validity?.Retain(),
            _values = codes._values!.Retain(),
            Children = children
        };
        codes.Dispose();
        var values = column.Fixed<int>();
        for (int row = 0; row < values.Length; row++)
            if (!column.IsMissing(row) && (uint)values[row] >= (uint)count)
            {
                int code = values[row];
                column.Dispose();
                throw new ArgumentException($"Row {row} has code {code}, but there are {count} values.");
            }
        return column;
    }

    /// <summary>Structs from their fields, which are equally long. Takes ownership of the fields.</summary>
    /// <param name="missing">The rows that are missing.</param>
    public static ColumnData Struct(ReadOnlySpan<(string Name, ColumnData Values)> fields, ReadOnlySpan<int> missing = default, BatchPool? pool = null)
    {
        int length = fields.IsEmpty ? 0 : fields[0].Values.Length;
        var types = new DataField[fields.Length];
        var children = new ColumnData[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            types[i] = new(fields[i].Name, fields[i].Values.Type);
            children[i] = fields[i].Values;
        }
        var column = new ColumnData(DataType.Struct(types), length) { Children = children };
        try
        {
            if (children.Any(c => c.Length != length) || fields.IsEmpty)
                throw new ArgumentException("A struct needs at least one field, and all fields the same number of rows.");
            if (!missing.IsEmpty)
            {
                using var bits = new BitBuilder(pool ?? BatchPool.Shared);
                bits.Add(true, length);
                foreach (int row in missing)
                    bits.Clear(row);
                column._validity = bits.Take();
            }
            return column;
        }
        catch
        {
            column.Dispose();
            throw;
        }
    }

    /// <summary>A column of references to values read when asked for; null is missing.</summary>
    public static ColumnData Large(DataType valueType, ReadOnlySpan<LargeValue?> values, BatchPool? pool = null)
    {
        var column = new ColumnData(DataType.Large(valueType), values.Length) { _large = values.ToArray() };
        if (values.Contains(null))
        {
            using var bits = new BitBuilder(pool ?? BatchPool.Shared);
            foreach (var value in values)
                bits.Add(value is not null);
            column._validity = bits.Take();
        }
        return column;
    }
}

public sealed partial class ColumnData
{
    /// <summary>A column from blocks and children that the caller hands over.</summary>
    internal static ColumnData Made(DataType type, int length, Block? validity, Block? values = null, Block? offsets = null,
        Block? indices = null, Block? elementValidity = null, Block[]? data = null, ColumnData[]? children = null,
        LargeValue?[]? large = null)
        => new(type, length)
        {
            _validity = validity,
            _values = values,
            _offsets = offsets,
            _indices = indices,
            _elementValidity = elementValidity,
            _data = data ?? [],
            _large = large,
            Children = children ?? []
        };

    /// <summary>The values' block, if this column is its only holder and starts at its beginning; then it is gone from here.</summary>
    internal Block? TakeValues()
    {
        CheckLive();
        if (_offset != 0 || _values is not { Writable: true } block)
            return null;
        _values = null;
        return block;
    }
}
