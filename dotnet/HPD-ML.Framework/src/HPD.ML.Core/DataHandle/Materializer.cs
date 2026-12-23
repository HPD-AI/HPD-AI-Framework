namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// The one way to copy rows into column arrays. Every value stays exactly what the source gives.
/// </summary>
internal static class Materializer
{
    /// <summary>Copies all rows and columns of the source, in cursor order. The schema is kept.</summary>
    public static InMemoryDataHandle Read(IDataHandle source, Action? beforeEachRow = null)
    {
        var schema = source.Schema;
        var names = schema.Columns.Select(c => c.Name).Distinct().ToArray();
        var values = names.Select(_ => new List<object?>()).ToArray();
        using (var cursor = source.GetCursor(names))
        {
            while (cursor.MoveNext())
            {
                beforeEachRow?.Invoke();
                var row = cursor.Current;
                for (int i = 0; i < names.Length; i++)
                    values[i].Add(row.GetValue<object?>(names[i]));
            }
        }

        var columns = new Dictionary<string, Array>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            columns[names[i]] = ToArray(schema.Columns.Last(c => c.Name == names[i]).Type, values[i]);
            values[i] = null!; // the boxed values are no longer needed
        }
        return Create(schema, columns);
    }

    public static InMemoryDataHandle Create(ISchema schema, Dictionary<string, Array> columns)
        => new(schema as Schema ?? new Schema(schema.Columns, schema.Level), columns);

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
}
