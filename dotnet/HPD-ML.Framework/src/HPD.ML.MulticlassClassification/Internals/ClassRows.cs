namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The rows to learn from, checked. Learners see only the classes that have rows, because nothing can be learned about
/// the others: <see cref="ClassOf"/> counts within <see cref="Seen"/>.
/// </summary>
internal sealed class ClassRows : IDisposable
{
    private ClassRows(TrainingRows<int> data) => Data = data;

    /// <summary>The features of each row, and for each the place of its class in <see cref="Seen"/>.</summary>
    public TrainingRows<int> Data { get; }

    public int Count => Data.Count;
    public int FeatureCount => Data.Width;

    /// <summary>How many classes the model has, with those that have no rows.</summary>
    public int ClassCount { get; private set; }

    /// <summary>The classes that have rows, in order. There are at least two.</summary>
    public int[] Seen { get; private set; } = [];

    /// <param name="classCount">How many classes there are, or null to take the largest label.</param>
    public static ClassRows Load(IDataHandle data, string featureColumn, string labelColumn, int? classCount, CancellationToken ct)
    {
        // Most classes have small numbers, which need no looking up.
        var small = new bool[256];
        var large = new HashSet<int>();
        var rows = TrainingRows<int>.Read(
            data, featureColumn, labelColumn, batch => ReadClasses(batch, labelColumn, classCount),
            (block, batch) =>
            {
                if (block.Width == 0)
                    throw new InvalidOperationException($"Row 0 of '{featureColumn}' has no values, so there is nothing to learn from.");
                const int size = 4096;
                Parallelism.InBlocks((int)((block.Count + (long)size - 1) / size), part =>
                {
                    ct.ThrowIfCancellationRequested();
                    for (int i = part * size; i < Math.Min(block.Count, (part + 1) * size); i++)
                        if (Features.FindUnusable(block[i]) is >= 0 and var place)
                            throw new InvalidOperationException(
                                $"Row {block.First + i} of '{featureColumn}' has {Features.Describe(block[i], place)}. {Features.Advice}");
                });
                for (int i = 0; i < block.Count; i++)
                    if (block.Label(i) is var c && c < small.Length)
                        small[c] = true;
                    else
                        large.Add(c);
            }, ct);
        try
        {
            if (rows.Count == 0)
                throw new InvalidOperationException("The training data has no rows, so there is nothing to learn from.");
            var result = new ClassRows(rows);
            result.NumberClasses(
                labelColumn, classCount, [.. Enumerable.Range(0, small.Length).Where(c => small[c]), .. large.Order()]);
            return result;
        }
        catch
        {
            rows.Dispose();
            throw;
        }
    }

    private static int[] ReadClasses(ColumnBatch batch, string labelColumn, int? classCount)
    {
        var classes = new int[batch.Rows];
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
            classes[i] = label;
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

    /// <summary>Numbers the classes that have rows without gaps.</summary>
    /// <param name="seen">The classes that have rows, in order.</param>
    private void NumberClasses(string labelColumn, int? given, int[] seen)
    {
        int largest = seen[^1];
        if (given is null && seen.Length != largest + 1L)
        {
            int missing = Enumerable.Range(0, seen.Length).First(i => seen[i] != i);
            throw new InvalidOperationException(
                $"The label '{labelColumn}' has class {largest}, but no row has class {missing}. Number the classes from 0 without gaps, " +
                $"for example with ValueToKey. If it is right that class {missing} has no rows, set NumberOfClasses.");
        }

        ClassCount = given ?? largest + 1;
        Seen = seen;
        if (Seen.Length < 2)
            throw new InvalidOperationException(
                $"Every row of the label '{labelColumn}' has class {Seen[0]}. There must be rows of at least two classes to learn what tells them apart.");

        if (Seen.Length == largest + 1L)
            return;
        var placeOf = Seen.Index().ToDictionary(c => c.Item, c => c.Index);
        Data.MapLabels(c => placeOf[c]);
    }

    public void Dispose() => Data.Dispose();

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
