namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The rows to learn from, checked. Learners see only the classes that have rows, because nothing can be learned about
/// the others: <see cref="ClassOf"/> counts within <see cref="Seen"/>.
/// </summary>
internal sealed class ClassRows
{
    private readonly FeatureMatrix _features;

    private ClassRows(FeatureMatrix features) => _features = features;

    public required int Count { get; init; }
    public int FeatureCount => _features.Width;

    /// <summary>How many classes the model has, with those that have no rows.</summary>
    public int ClassCount { get; private set; }

    /// <summary>The classes that have rows, in order. There are at least two.</summary>
    public int[] Seen { get; private set; } = [];

    /// <summary>For each row, the place of its class in <see cref="Seen"/>.</summary>
    public required int[] ClassOf { get; init; }

    /// <summary>The features of a row.</summary>
    public ReadOnlySpan<float> this[int row] => _features[row];

    /// <param name="classCount">How many classes there are, or null to take the largest label.</param>
    public static ClassRows Load(IDataHandle data, string featureColumn, string labelColumn, int? classCount, CancellationToken ct)
    {
        using var table = data.ToTable(new() { Columns = [.. new[] { featureColumn, labelColumn }.Distinct()] }, ct);
        int count = checked((int)table.RowCount!.Value);
        if (count == 0)
            throw new InvalidOperationException("The training data has no rows, so there is nothing to learn from.");

        var classes = ReadClasses(table, labelColumn, classCount);
        var features = table.ReadFeatures(featureColumn, ct: ct);
        if (features.Width == 0)
            throw new InvalidOperationException($"Row 0 of '{featureColumn}' has no values, so there is nothing to learn from.");

        const int size = 4096;
        Parallelism.InBlocks((count + size - 1) / size, block =>
        {
            ct.ThrowIfCancellationRequested();
            for (int i = block * size; i < Math.Min(count, (block + 1) * size); i++)
                if (Features.FindUnusable(features[i]) is >= 0 and var place)
                    throw new InvalidOperationException(
                        $"Row {i} of '{featureColumn}' has {Features.Describe(features[i], place)}. {Features.Advice}");
        });

        var rows = new ClassRows(features) { Count = count, ClassOf = classes };
        rows.NumberClasses(labelColumn, classCount);
        return rows;
    }

    private static int[] ReadClasses(Table table, string labelColumn, int? classCount)
    {
        var classes = new int[checked((int)table.RowCount!.Value)];
        int at = 0;
        foreach (var batch in table.Batches)
        {
            var data = batch[labelColumn];
            var numbers = data.Type.IsNumber ? batch.ReadDoubles(labelColumn, MissingNumbers.NaN) : null;
            for (int i = 0; i < batch.Rows; i++)
            {
                long row = batch.Sources[i].Row;
                if (numbers is null || data.IsMissing(i) || !double.IsInteger(numbers[i]) || Math.Abs(numbers[i]) > int.MaxValue)
                    throw new InvalidOperationException(
                        $"Row {row} of the label '{labelColumn}' is {Describe(data.GetValue(i))}, but a class is a whole number from 0. " +
                        "Use ValueToKey to number the classes, or a regression if the label is an amount.");
                int label = (int)numbers[i];
                if (label < 0)
                    throw new InvalidOperationException(
                        $"Row {row} of the label '{labelColumn}' is {label}, but classes are numbered from 0. " +
                        "ValueToKey gives -1 for a value that it does not know. Add the value there, or drop such rows.");
                if (label >= classCount)
                    throw new InvalidOperationException(
                        $"Row {row} of the label '{labelColumn}' is {label}, but with NumberOfClasses = {classCount} they go from 0 to {classCount - 1}. " +
                        "Set NumberOfClasses to the largest class plus 1, or leave it out.");
                classes[at++] = label;
            }
        }
        return classes;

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
