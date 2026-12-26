namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>A handle whose rows are those of another one, which it finds or makes when they are read.</summary>
internal interface IRowsElsewhere
{
    IDataHandle Rows { get; }
}

/// <summary>A handle that can give whole columns faster than row by row.</summary>
internal interface IColumnSource
{
    /// <summary>
    /// All rows of some columns, with the values that a cursor gives. <paramref name="beforeEachRow"/> may be called by
    /// several threads at once.
    /// </summary>
    InMemoryDataHandle Read(IReadOnlyList<string> names, Action? beforeEachRow);
}

/// <summary>
/// The one way to put rows into column arrays. Every value stays exactly what the source gives. Columns that are in
/// memory already are shared, not copied.
/// </summary>
internal static class Materializer
{
    /// <summary>All rows and columns of the source, in cursor order. The schema is kept.</summary>
    public static InMemoryDataHandle Read(IDataHandle source, Action? beforeEachRow = null)
        => Read(source, [.. source.Schema.Columns.Select(c => c.Name).Distinct()], beforeEachRow);

    /// <summary>All rows of some columns. <paramref name="beforeEachRow"/> may be called by several threads at once.</summary>
    public static InMemoryDataHandle Read(IDataHandle source, IReadOnlyList<string> names, Action? beforeEachRow)
        => source switch
        {
            InMemoryDataHandle rows => rows.Share(names),
            IColumnSource columns => columns.Read(names, beforeEachRow),
            IRowsElsewhere elsewhere => Read(elsewhere.Rows, names, beforeEachRow),
            _ => ReadRows(source, names, beforeEachRow)
        };

    private static InMemoryDataHandle ReadRows(IDataHandle source, IReadOnlyList<string> names, Action? beforeEachRow)
    {
        using var cursor = source.GetCursor(names);
        return ReadRows(cursor, source.Schema, names, beforeEachRow);
    }

    /// <summary>The rows that a cursor still gives.</summary>
    public static InMemoryDataHandle ReadRows(
        IRowCursor cursor, ISchema schema, IReadOnlyList<string> names, Action? beforeEachRow)
    {
        var columns = names.Select(name => ColumnBuilder.For(TypeOf(schema, name))).ToArray();
        long rows = 0;
        for (; cursor.MoveNext(); rows++)
        {
            beforeEachRow?.Invoke();
            var row = cursor.Current;
            for (int i = 0; i < columns.Length; i++)
                columns[i].Add(LateValue.Of(row, names[i]));
        }

        var arrays = new Dictionary<string, Array>(columns.Length);
        for (int i = 0; i < columns.Length; i++)
        {
            arrays[names[i]] = columns[i].ToArray();
            columns[i] = null!; // so that not all columns are in memory twice
        }
        return Create(schema, arrays, rows);
    }

    public static InMemoryDataHandle Create(ISchema schema, Dictionary<string, Array> columns, long rowCount)
        => new(schema as Schema ?? new Schema(schema.Columns, schema.Level), columns, rowCount);

    /// <summary>The type of the column that is meant by a name, which is the last one if there are several.</summary>
    public static IFieldType TypeOf(ISchema schema, string name)
        => schema.Columns.LastOrDefault(c => c.Name == name)?.Type ?? throw RowValue.MissingColumn(name);

    /// <summary>
    /// The CLR type of one stored value. A vector is declared either by its array type or, as
    /// <see cref="FieldType.Vector{T}"/> does, by its element type.
    /// </summary>
    public static Type ValueType(IFieldType type)
        => type.IsVector && !type.ClrType.IsArray ? type.ClrType.MakeArrayType() : type.ClrType;

    /// <summary>
    /// An array of the declared type. If the values do not fit it unchanged (a null in an int column, floats in a
    /// column declared double), an array that holds them as they are.
    /// </summary>
    public static Array ToArray(IFieldType type, IReadOnlyList<object?> values)
    {
        var declared = ValueType(type);
        var stored = values.All(v => Fits(v, declared)) ? declared
            : values[0]?.GetType() is { } first && values.All(v => Fits(v, first)) ? first
            : typeof(object);

        var array = Array.CreateInstance(stored, values.Count);
        for (int i = 0; i < values.Count; i++)
            array.SetValue(values[i], i);
        return array;
    }

    /// <summary>The values at these places, in an array as <see cref="ToArray"/> makes it.</summary>
    public static Array Pick(IFieldType type, Array column, int[] places)
    {
        if (column.GetType().GetElementType() == ValueType(type))
        {
            switch (column)
            {
                // By the exact type: the runtime also lets int[] pass for uint[].
                case float[] c: return Picked(c);
                case double[] c: return Picked(c);
                case bool[] c: return Picked(c);
                case int[] c when column.GetType() == typeof(int[]): return Picked(c);
                case long[] c when column.GetType() == typeof(long[]): return Picked(c);
            }
        }
        return ToArray(type, Array.ConvertAll(places, column.GetValue));

        T[] Picked<T>(T[] all)
        {
            var some = new T[places.Length];
            for (int i = 0; i < some.Length; i++)
                some[i] = all[places[i]];
            return some;
        }
    }

    /// <summary>True if an array of the element type gives the value back unchanged.</summary>
    private static bool Fits(object? value, Type element)
    {
        var nullable = Nullable.GetUnderlyingType(element);
        if (value is null)
            return nullable is not null || !element.IsValueType;
        // The runtime lets int[] pass for uint[], so arrays need their exact type.
        return value.GetType() == (nullable ?? element)
            || element == typeof(object)
            || (value is not Array && element.IsInstanceOfType(value));
    }

    /// <summary>Collects a column whose length is not known yet, and gives what <see cref="Materializer.ToArray"/> gives.</summary>
    private class ColumnBuilder(IFieldType type)
    {
        private readonly List<object?> _values = [];

        public static ColumnBuilder For(IFieldType type)
        {
            var stored = ValueType(type);
            return stored == typeof(float) ? new Of<float>(type)
                : stored == typeof(double) ? new Of<double>(type)
                : stored == typeof(int) ? new Of<int>(type)
                : stored == typeof(long) ? new Of<long>(type)
                : stored == typeof(uint) ? new Of<uint>(type)
                : stored == typeof(bool) ? new Of<bool>(type)
                : new(type);
        }

        public virtual void Add(object? value) => _values.Add(value);
        public virtual Array ToArray() => Materializer.ToArray(type, _values);

        /// <summary>Keeps plain numbers as such, until a value comes that is not of the declared type.</summary>
        private sealed class Of<T>(IFieldType type) : ColumnBuilder(type) where T : struct
        {
            private List<T>? _numbers = [];

            public override void Add(object? value)
            {
                if (_numbers is not null)
                {
                    if (value is T number)
                    {
                        _numbers.Add(number);
                        return;
                    }
                    foreach (var earlier in _numbers)
                        base.Add(earlier);
                    _numbers = null;
                }
                base.Add(value);
            }

            public override Array ToArray() => _numbers?.ToArray() ?? base.ToArray();
        }
    }
}
