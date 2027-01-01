namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The values of a column in memory. One number per row counts as a vector of length 1.</summary>
internal sealed class FeatureRows(string name, FeatureMatrix values)
{
    public string ColumnName => name;
    public int Count => values.Rows;

    /// <summary>How many values each row has.</summary>
    public int Length => Count == 0 ? 1 : values.Width;

    public ReadOnlySpan<float> this[int row] => values[row];

    /// <summary>A missing number is read as NaN, which <see cref="FindProblem"/> then names.</summary>
    public static FeatureRows Read(IDataHandle data, string name, CancellationToken ct)
        => new(name, data.ReadFeatures(name, MissingNumbers.NaN, ct: ct));

    /// <summary>What is wrong with the first row that cannot be used. The fast loops only see that there is one.</summary>
    public InvalidOperationException FindProblem()
    {
        for (int row = 0; row < Count; row++)
        {
            var values = this[row];
            for (int i = 0; i < values.Length; i++)
                if (float.IsNaN(values[i]))
                    return new($"Column '{name}' has a missing number (NaN) in row {row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace missing numbers first, as with ILearner.ReplaceMissing on the column that the value comes from.");
                else if (float.IsInfinity(values[i]))
                    return new($"Column '{name}' has an infinite number in row {row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace such numbers or leave out these rows before this step.");
        }
        return new($"Column '{name}' changed while PCA was reading it.");
    }
}
