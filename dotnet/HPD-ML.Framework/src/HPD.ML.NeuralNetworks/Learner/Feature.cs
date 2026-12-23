namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A column a network reads. A list of whole numbers (words) has the shape [-1]: its length may differ in each row.
/// </summary>
internal sealed record Feature(string Name, int[] Shape)
{
    private readonly int _count = Tensor.Count(Shape);

    public bool IsWords => Shape is [-1];

    /// <summary>The shape from the schema, or, where it does not say, from the first row.</summary>
    public static Feature From(ISchema schema, string name, IRow first)
    {
        var type = CheckType(schema, name);
        if (IsWordList(type))
            return new(name, [-1]);
        if (type.Dimensions is { Count: > 0 } sizes && sizes.All(s => s > 0))
            return new(name, [.. sizes]);
        return new(name, [first.TryGetValue<float[]>(name, out var numbers) && numbers is not null ? numbers.Length : 1]);
    }

    /// <summary>The type of a column, or an error if it is missing or no network can read it.</summary>
    public static IFieldType CheckType(ISchema schema, string name)
    {
        var type = Find(schema, name).Type;
        var element = Element(type);
        if (IsWordList(type) || element == typeof(object) || (IsList(type) ? element == typeof(float) : IsNumber(element)))
            return type;
        throw new InvalidOperationException(
            $"The network cannot read '{name}', which holds {Describe(type)}. It reads numbers, float[] and, for words, int[]. " +
            (element == typeof(string) ? "Use OneHotEncode if the text is one of a few kinds." : "Convert the column first."));
    }

    public static IColumn Find(ISchema schema, string name)
        => schema.FindByName(name) ?? throw new InvalidOperationException(
            $"There is no column '{name}'. The columns are: {string.Join(", ", schema.Columns.Select(c => c.Name))}.");

    /// <summary>A list is declared either by its array type or by its element type.</summary>
    public static bool IsList(IFieldType type) => type.IsVector || type.ClrType.IsArray;

    public static Type Element(IFieldType type)
    {
        var element = type.ClrType.IsArray ? type.ClrType.GetElementType()! : type.ClrType;
        return Nullable.GetUnderlyingType(element) ?? element;
    }

    public static bool IsNumber(Type type)
        => type == typeof(decimal)
            || (!type.IsEnum && Type.GetTypeCode(type) is TypeCode.Boolean or (>= TypeCode.SByte and <= TypeCode.Double));

    public static string Describe(IFieldType type) => Element(type).Name + (IsList(type) ? "[]" : "");

    private static bool IsWordList(IFieldType type) => IsList(type) && Element(type) == typeof(int);

    /// <param name="number">The number of the row from 1, for the errors.</param>
    /// <param name="lines">How many lines the table has in which the network looks these numbers up, if it does.</param>
    public float[] Read(IRow row, long number, int? lines)
    {
        var numbers = Read(row, number);
        if (lines is { } count && Array.FindIndex(numbers, n => !Tensor.IsLine(n, count)) is >= 0 and var wrong)
            throw new InvalidOperationException(
                $"'{Name}' has the number {numbers[wrong]} in row {number}, but the network looks it up in a table of {count} " +
                "lines, numbered from 0. Give the Embedding as many words as there are, or check the numbers.");
        // Most networks would hide it: Relu makes 0 of NaN, and the answer looks like any other.
        if (Array.FindIndex(numbers, n => !float.IsFinite(n)) is >= 0 and var missing)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers[missing]} in row {number}, and a network cannot work with that. " +
                "Replace missing values first, for example with MissingValueReplace, or drop the row.");
        return numbers;
    }

    private float[] Read(IRow row, long number)
    {
        var stored = row.GetValue<object?>(Name);
        if (IsWords)
            return stored is int[] words ? Array.ConvertAll(words, w => (float)w) : throw Unreadable("an int[]");
        if (stored is float[] list)
            return list.Length == _count ? list : throw new InvalidOperationException(
                $"'{Name}' has {list.Length} numbers in row {number}, but the network was made for {_count}. Every row must have as many.");
        return _count == 1 && RowValue.TryConvert<float>(stored, out var single)
            ? [single]
            : throw Unreadable(_count == 1 ? "a number" : $"a float[] of {_count}");

        InvalidOperationException Unreadable(string needed) => new(
            $"'{Name}' holds {(stored is null ? "null" : "a " + stored.GetType().Name)} in row {number}, but the network needs {needed}. " +
            (stored is null ? "Replace missing values first, or drop the row." : "Convert the column first."));
    }

    /// <summary>
    /// How long a list becomes when it is filled up with 0: a power of two, so that there are few shapes to compile.
    /// </summary>
    public static int FilledLength(int length) => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, length));

    /// <summary>The values of some rows, one after another.</summary>
    public Values Batch(IReadOnlyList<float[]> rows)
    {
        int length = IsWords ? FilledLength(rows.Max(r => r.Length)) : _count;
        var data = new float[rows.Count * length];
        for (int i = 0; i < rows.Count; i++)
            rows[i].CopyTo(data, i * length);
        return new(data, [rows.Count, .. IsWords ? [length] : Shape]);
    }
}
