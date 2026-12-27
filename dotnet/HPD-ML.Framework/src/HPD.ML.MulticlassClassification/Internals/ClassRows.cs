namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The rows to learn from, checked. Learners see only the classes that have rows, because nothing can be learned about
/// the others: <see cref="ClassOf"/> counts within <see cref="Seen"/>.
/// </summary>
internal sealed class ClassRows
{
    // One of the two is used. The vectors are those of the data, not copies.
    private float[][]? _vectors;
    private float[]? _numbers;

    public required int Count { get; init; }
    public int FeatureCount { get; private set; }

    /// <summary>How many classes the model has, with those that have no rows.</summary>
    public int ClassCount { get; private set; }

    /// <summary>The classes that have rows, in order. There are at least two.</summary>
    public int[] Seen { get; private set; } = [];

    /// <summary>For each row, the place of its class in <see cref="Seen"/>.</summary>
    public required int[] ClassOf { get; init; }

    /// <summary>The features of a row.</summary>
    public ReadOnlySpan<float> this[int row] => _vectors is not null ? _vectors[row] : _numbers.AsSpan(row, 1);

    /// <param name="classCount">How many classes there are, or null to take the largest label.</param>
    /// <param name="checkCancelled">Throws if the training was cancelled. Several threads call it.</param>
    public static ClassRows Load(IDataHandle data, string featureColumn, string labelColumn, int? classCount, Action checkCancelled)
    {
        var source = Materializer.Read(data, [.. new[] { featureColumn, labelColumn }.Distinct()], checkCancelled);
        int count = checked((int)source.RowCount!.Value);
        if (count == 0)
            throw new InvalidOperationException("The training data has no rows, so there is nothing to learn from.");

        var rows = new ClassRows { Count = count, ClassOf = new int[count] };
        rows.Read(source, featureColumn, labelColumn, classCount, checkCancelled);
        rows.NumberClasses(labelColumn, classCount);
        return rows;
    }

    private void Read(InMemoryDataHandle source, string featureColumn, string labelColumn, int? classCount, Action checkCancelled)
    {
        if (source.Row(0).TryGetValue<float[]>(featureColumn, out var vector))
        {
            _vectors = new float[Count][];
            FeatureCount = vector.Length;
            if (FeatureCount == 0)
                throw new InvalidOperationException($"Row 0 of '{featureColumn}' has no values, so there is nothing to learn from.");
        }
        else
        {
            _numbers = new float[Count];
            FeatureCount = 1;
        }

        const int size = 4096;
        ComputedColumns.InBlocks((Count + size - 1) / size, block =>
        {
            checkCancelled();
            var row = source.Row(0);
            for (int i = block * size; i < Math.Min(Count, (block + 1) * size); i++)
            {
                row.MoveTo(i);
                ClassOf[i] = ReadClass(row, i, labelColumn, classCount);

                if (!row.TryGetValue<float[]>(featureColumn, out var features))
                    features = _vectors is null ? null : [row.GetValue<float>(featureColumn)];
                if (features is null)
                    _numbers![i] = row.GetValue<float>(featureColumn);
                else if (features.Length != FeatureCount)
                    throw new InvalidOperationException(
                        $"Row {i} of '{featureColumn}' has {features.Length} values, but the first row has {FeatureCount}. Every row must have as many.");
                else if (_vectors is null)
                    _numbers![i] = features[0];
                else
                    _vectors[i] = features;

                if (Features.FindUnusable(this[i]) is >= 0 and var place)
                    throw new InvalidOperationException(
                        $"Row {i} of '{featureColumn}' has {Features.Describe(this[i], place)}. {Features.Advice}");
            }
        });
    }

    private static int ReadClass(IRow row, int i, string labelColumn, int? classCount)
    {
        if (!row.TryGetValue<int>(labelColumn, out int label))
            throw new InvalidOperationException(
                $"Row {i} of the label '{labelColumn}' is {Describe(row.GetValue<object?>(labelColumn))}, but a class is a whole number from 0. " +
                "Use ValueToKey to number the classes, or a regression if the label is an amount.");
        if (label < 0)
            throw new InvalidOperationException(
                $"Row {i} of the label '{labelColumn}' is {label}, but classes are numbered from 0. " +
                "ValueToKey gives -1 for a value that it does not know. Add the value there, or drop such rows.");
        if (label >= classCount)
            throw new InvalidOperationException(
                $"Row {i} of the label '{labelColumn}' is {label}, but with NumberOfClasses = {classCount} they go from 0 to {classCount - 1}. " +
                "Set NumberOfClasses to the largest class plus 1, or leave it out.");
        return label;

        static string Describe(object? value) => value switch
        {
            null => "missing",
            string text => $"the text '{text}'",
            IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => $"a {value.GetType().Name}"
        };
    }

    /// <summary>Finds the classes that have rows, and numbers them without gaps.</summary>
    private void NumberClasses(string labelColumn, int? given)
    {
        int largest = ClassOf.Max();
        // If a class number is larger than this, others must be missing. So a huge number does not need a huge array.
        var places = new int[Math.Min(largest, Count) + 1];
        foreach (int c in ClassOf)
            if (c < places.Length)
                places[c] = 1;

        if (given is null && Array.IndexOf(places, 0) is >= 0 and var missing)
            throw new InvalidOperationException(
                $"The label '{labelColumn}' has class {largest}, but no row has class {missing}. Number the classes from 0 without gaps, " +
                $"for example with ValueToKey. If it is right that class {missing} has no rows, set NumberOfClasses.");

        ClassCount = given ?? largest + 1;
        Seen = largest < places.Length
            ? [.. Enumerable.Range(0, places.Length).Where(c => places[c] > 0)]
            : [.. ClassOf.Distinct().Order()];
        if (Seen.Length < 2)
            throw new InvalidOperationException(
                $"Every row of the label '{labelColumn}' has class {Seen[0]}. There must be rows of at least two classes to learn what tells them apart.");

        if (Seen.Length == largest + 1)
            return;
        var placeOf = Seen.Index().ToDictionary(c => c.Item, c => c.Index);
        for (int i = 0; i < ClassOf.Length; i++)
            ClassOf[i] = placeOf[ClassOf[i]];
    }

    /// <summary>
    /// Blocks of rows to work on at the same time. They depend on the data alone, so the result does not depend on the
    /// number of cores.
    /// </summary>
    /// <param name="numbers">How many numbers each block needs for itself.</param>
    public (int Blocks, int Size) InBlocks(int numbers)
    {
        const int leastRows = 1024, mostBlocks = 64, fewestBlocks = 8, mostNumbers = 1 << 25;
        int most = Math.Clamp(mostNumbers / numbers, fewestBlocks, mostBlocks);
        int size = Math.Max(leastRows, (Count + most - 1) / most);
        return ((Count + size - 1) / size, size);
    }
}
