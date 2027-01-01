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
    /// <param name="first">A batch with the column, needed where <see cref="NeedsFirstRow"/> says so.</param>
    public static Feature From(DataSchema schema, string name, ColumnBatch? first)
    {
        var type = Held(CheckType(schema, name));
        if (IsWordList(type))
            return new(name, [-1]);
        return type.Kind switch
        {
            DataKind.Vector => new(name, [.. type.Shape]),
            DataKind.List => new(name, [FirstLength(first![name])]),
            _ => new(name, [1])
        };

        static int FirstLength(ColumnData column)
        {
            if (column.Length == 0 || column.IsMissing(0))
                return 1;
            return column.Type.Kind == DataKind.Large
                ? (column.Large()[0]!.Read() as Array)?.Length ?? 1
                : column.List().Range(0).Count;
        }
    }

    public static bool NeedsFirstRow(DataSchema schema, string name)
        => Held(schema[name].Type) is { Kind: DataKind.List } type && !IsWordList(type);

    /// <summary>The type of a column, or an error if it is missing or no network can read it.</summary>
    public static DataType CheckType(DataSchema schema, string name)
    {
        var type = Find(schema, name).Type;
        var held = Held(type);
        if (held.IsNumber || IsWordList(held) || (IsList(held) && IsFloat(held.Element!)))
            return type;
        throw new InvalidOperationException(
            $"The network cannot read '{name}', which holds {type}. It reads numbers, vectors and lists of floating numbers and, " +
            "for words, of Int32. " +
            (held.Kind is DataKind.Text or DataKind.Categorical
                ? "Use OneHotEncode if the text is one of a few kinds, ILearner.Words if it is sentences, or ITransform.LoadImage if it names a photo."
                : "Convert the column first."));
    }

    public static DataField Find(DataSchema schema, string name)
        => schema.Find(name) ?? throw new InvalidOperationException(
            $"There is no column '{name}'. The columns are: {string.Join(", ", schema.Fields.Select(c => c.Name))}.");

    /// <summary>What a column holds, also where it is read when asked for.</summary>
    public static DataType Held(DataType type) => type.Kind == DataKind.Large ? type.Element! : type;

    public static bool IsList(DataType type) => type.Kind is DataKind.Vector or DataKind.List;

    public static bool IsFloat(DataType type) => type.Kind is DataKind.Float16 or DataKind.Float32 or DataKind.Float64;

    public static bool IsWordList(DataType type) => IsList(type) && type.Element!.Kind == DataKind.Int32;

    /// <summary>Throws if a row's numbers do not fit this feature or cannot be computed with.</summary>
    /// <param name="lines">How many lines the table has in which the network looks these numbers up, if it does.</param>
    public void Check(ReadOnlySpan<float> numbers, RowPlace place, int? lines)
    {
        if (!IsWords && numbers.Length != _count)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers.Length} numbers in {place}, but the network was made for {_count}. Every row must have as many.");
        if (lines is { } count && FirstOutside(numbers, count) is >= 0 and var wrong)
            throw new InvalidOperationException(
                $"'{Name}' has the number {numbers[wrong]} in {place}, but the network looks it up in a table of {count} " +
                "lines, numbered from 0. Give the Embedding as many words as there are, or check the numbers.");
        if (FirstMissing(numbers) is >= 0 and var missing)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers[missing]} in {place}, and a network cannot work with that. " +
                "Before the columns are joined, use ReplaceMissing on each of them, or drop the row with DropMissing.");
    }

    public InvalidOperationException Missing(RowPlace place) => new(
        $"'{Name}' holds null in {place}, but the network needs {Needed}. " +
        "Use ReplaceMissing on the column first, or drop the row with DropMissing.");

    public InvalidOperationException Unreadable(object held, RowPlace place)
        => new($"'{Name}' holds {held} in {place}, but the network needs {Needed}. Convert the column first.");

    private string Needed => IsWords ? "Int32 words" : _count == 1 ? "a number" : $"{_count} floating numbers";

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

    /// <summary>Refuses numbers so large that a network hardly learns from them.</summary>
    public void CheckSize(ReadOnlySpan<float> numbers, RowPlace place)
    {
        if (numbers.IndexOfAnyExceptInRange(-MostSize, MostSize) is >= 0 and var large)
            throw new InvalidOperationException(
                $"'{Name}' has {numbers[large]} in {place}. A network learns badly from numbers above {MostSize}, because it starts " +
                "with weights near 1. Before the columns are joined, use MinMaxNormalize or MeanVarianceNormalize on the large ones.");
    }

    /// <summary>
    /// How long a list becomes when it is filled up with 0: a power of two, so that there are few shapes to compile.
    /// </summary>
    public static int FilledLength(int length) => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, length));

    /// <summary>How many numbers a row gets in a batch whose longest one has this many.</summary>
    public int Width(int longest) => IsWords ? FilledLength(longest) : _count;

    public Values Empty(int rows, int width) => new(new float[rows * width], [rows, .. IsWords ? [width] : Shape]);

    /// <summary>Writes one row of a batch. A list of words is filled up with 0.</summary>
    public static void Fill(Values batch, int row, ReadOnlySpan<float> numbers)
    {
        int width = batch.Data.Length / batch.Shape[0];
        var place = batch.Data.AsSpan(row * width, width);
        numbers.CopyTo(place);
        place[numbers.Length..].Clear();
    }
}
