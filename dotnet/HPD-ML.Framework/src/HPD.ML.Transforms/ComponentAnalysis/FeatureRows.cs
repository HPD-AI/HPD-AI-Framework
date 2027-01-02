namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The values of a column. One number per row counts as a vector of length 1. They are in memory, or, for a learner that
/// only needs them one after another, read again from its training data.
/// </summary>
internal sealed class FeatureRows
{
    private readonly FeatureMatrix? _values;
    private readonly TrainingRows<byte>? _training;

    public FeatureRows(string name, FeatureMatrix values) => (ColumnName, _values) = (name, values);

    public FeatureRows(string name, TrainingRows<byte> training)
        => (ColumnName, _training, _values) = (name, training, training.Features);

    public string ColumnName { get; }
    public int Count => _training?.Count ?? _values!.Rows;

    /// <summary>How many values each row has.</summary>
    public int Length => Count == 0 ? 1 : _training?.Width ?? _values!.Width;

    public bool IsHeld => _values is not null;

    /// <summary>Only where they are held.</summary>
    public ReadOnlySpan<float> this[int row] => _values![row];

    /// <summary>All values, for a way of solving that needs every row at once.</summary>
    /// <exception cref="MemoryBudgetException">They do not fit the memory budget.</exception>
    public void NeedAll() => _training?.All("PCA of rows that are not held");

    /// <summary>
    /// The rows from <paramref name="from"/> on, one chunk after another. Where they are read again, they are asked for
    /// in order, and a chunk lasts until the next one.
    /// </summary>
    public IEnumerable<(float[] Values, int At, int Count)> Chunks(Func<int, int> sizeAt)
    {
        var buffer = Array.Empty<float>();
        int width = Length, first = 0, filled = 0, wanted = Count > 0 ? sizeAt(0) : 0;
        foreach (var block in _training!.InOrder())
            for (int row = 0; row < block.Count; row++)
            {
                if (buffer.Length < wanted * width)
                    buffer = new float[wanted * width];
                block[row].CopyTo(buffer.AsSpan(filled * width));
                if (++filled < wanted)
                    continue;
                yield return (buffer, first, filled);
                first += filled;
                filled = 0;
                wanted = first < Count ? sizeAt(first) : 0;
            }
    }

    /// <summary>The values that hold all rows, one after another.</summary>
    public float[] Values => _values!.Values;

    /// <summary>A missing number is read as NaN, which <see cref="FindProblem"/> then names.</summary>
    public static FeatureRows Read(IDataHandle data, string name, CancellationToken ct)
        => new(name, data.ReadFeatures(name, MissingNumbers.NaN, ct: ct));

    /// <summary>What is wrong with the first row that cannot be used. The fast loops only see that there is one.</summary>
    public InvalidOperationException FindProblem()
        => FindProblem(Values, 0, Count, 0) ?? new($"Column '{ColumnName}' changed while PCA was reading it.");

    /// <summary>The same among some rows, of which the first is row <paramref name="first"/> of all.</summary>
    public InvalidOperationException? FindProblem(float[] numbers, int at, int count, int first)
    {
        var name = ColumnName;
        for (int row = 0; row < count; row++)
        {
            var values = numbers.AsSpan((at + row) * Length, Length);
            for (int i = 0; i < values.Length; i++)
                if (float.IsNaN(values[i]))
                    return new($"Column '{name}' has a missing number (NaN) in row {first + row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace missing numbers first, as with ILearner.ReplaceMissing on the column that the value comes from.");
                else if (float.IsInfinity(values[i]))
                    return new($"Column '{name}' has an infinite number in row {first + row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace such numbers or leave out these rows before this step.");
        }
        return null;
    }
}
