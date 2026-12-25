namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A column a network reads. A list of whole numbers (words) has the shape [-1]: its length may differ in each row.
/// </summary>
internal sealed record Feature(string Name, int[] Shape)
{
    private const float MostSize = 1000;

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
        return new(name, [ListOf(first.GetValue<object?>(name))?.Length ?? 1]);
    }

    /// <summary>The type of a column, or an error if it is missing or no network can read it.</summary>
    public static IFieldType CheckType(ISchema schema, string name)
    {
        var type = Find(schema, name).Type;
        var element = Element(type);
        if (IsWordList(type) || element == typeof(object) || (IsList(type) ? element == typeof(float) || element == typeof(double) : IsNumber(element)))
            return type;
        throw new InvalidOperationException(
            $"The network cannot read '{name}', which holds {Describe(type)}. It reads numbers, float[], double[] and, for words, int[]. " +
            (element == typeof(string)
                ? "Use OneHotEncode if the text is one of a few kinds, ILearner.Words if it is sentences, or ITransform.LoadImage if it names a photo."
                : "Convert the column first."));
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

    /// <param name="lines">How many lines the table has in which the network looks these numbers up, if it does.</param>
    /// <param name="stored">What a row holds for this feature.</param>
    public float[] Read(object? stored, RowPlace place, int? lines)
    {
        if (stored is LateValue late)
            stored = Late(late.Read, place);
        var numbers = Read(stored, place);
        if (lines is { } count && FirstOutside(numbers, count) is >= 0 and var wrong)
            throw new InvalidOperationException(
                $"'{Name}' has the number {numbers[wrong]} in {place}, but the network looks it up in a table of {count} " +
                "lines, numbered from 0. Give the Embedding as many words as there are, or check the numbers.");
        if (FirstMissing(numbers) is >= 0 and var missing)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers[missing]} in {place}, and a network cannot work with that. " +
                "Before the columns are joined, use ReplaceMissing on each of them, or drop the row with DropMissing.");
        return numbers;
    }

    // Plain loops, because they go over every number that is predicted.
    /// <summary>Where the first one is that is infinite or not a number, or -1.</summary>
    public static int FirstMissing(ReadOnlySpan<float> numbers)
    {
        for (int i = 0; i < numbers.Length; i++)
            if (!float.IsFinite(numbers[i]))
                return i;
        return -1;
    }

    private static int FirstOutside(ReadOnlySpan<float> numbers, int lines)
    {
        for (int i = 0; i < numbers.Length; i++)
            if (!Tensor.IsLine(numbers[i], lines))
                return i;
        return -1;
    }

    /// <summary>
    /// What to keep of a row: its numbers, or, if they are to be read later, where they come from.
    /// </summary>
    public object Keep(IRow row, RowPlace place, int? lines, bool check)
    {
        var stored = LateValue.Of(row, Name);
        if (IsWords || stored is not LateValue late)
            return Read(stored, place, lines);
        return check ? Checked(late, place) : late;
    }

    // On its own, because a method with a lambda makes something new at every call.
    private LateValue Checked(LateValue late, RowPlace place) => Late(() => { late.Check(); return late; }, place);

    private T Late<T>(Func<T> use, RowPlace place)
    {
        try
        {
            return use();
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"'{Name}' cannot be read in {place}: {error.Message}", error);
        }
    }

    private float[] Read(object? stored, RowPlace place)
    {
        if (IsWords)
            return stored is int[] words ? Array.ConvertAll(words, w => (float)w) : throw Unreadable("an int[]");
        if (ListOf(stored) is { } list)
            return list.Length == _count ? list : throw new InvalidOperationException(
                $"'{Name}' has {list.Length} numbers in {place}, but the network was made for {_count}. Every row must have as many.");
        return _count == 1 && RowValue.TryConvert<float>(stored, out var single)
            ? [single]
            : throw Unreadable(_count == 1 ? "a number" : $"a float[] of {_count}");

        InvalidOperationException Unreadable(string needed) => new(
            $"'{Name}' holds {(stored is null ? "null" : "a " + stored.GetType().Name)} in {place}, but the network needs {needed}. " +
            (stored is null ? "Use ReplaceMissing on the column first, or drop the row with DropMissing." : "Convert the column first."));
    }

    /// <summary>Refuses numbers so large that a network hardly learns from them.</summary>
    public void CheckSize(float[] numbers, RowPlace place)
    {
        if (Array.FindIndex(numbers, n => MathF.Abs(n) > MostSize) is >= 0 and var large)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers[large]} in {place}. A network learns badly from numbers above {MostSize}, because it starts " +
                "with weights near 1. Before the columns are joined, use MinMaxNormalize or MeanVarianceNormalize on the large ones.");
    }

    private static float[]? ListOf(object? stored) => stored switch
    {
        float[] list => list,
        double[] list => Array.ConvertAll(list, n => (float)n),
        _ => null
    };

    /// <summary>
    /// How long a list becomes when it is filled up with 0: a power of two, so that there are few shapes to compile.
    /// </summary>
    public static int FilledLength(int length) => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, length));

    /// <summary>How many numbers a row gets in a batch whose longest one has this many.</summary>
    public int Width(int longest) => IsWords ? FilledLength(longest) : _count;

    public Values Empty(int rows, int width) => new(new float[rows * width], [rows, .. IsWords ? [width] : Shape]);

    /// <summary>Writes one row of a batch. A list of words is filled up with 0.</summary>
    public static void Fill(Values batch, int row, float[] numbers)
    {
        int width = batch.Data.Length / batch.Shape[0];
        var place = batch.Data.AsSpan(row * width, width);
        numbers.CopyTo(place);
        place[numbers.Length..].Clear();
    }
}
