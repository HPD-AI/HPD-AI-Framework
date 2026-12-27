namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The values of a column in memory. One number per row counts as a vector of length 1.</summary>
internal sealed class FeatureRows
{
    private readonly string _name;
    private readonly float[]?[]? _vectors;
    private readonly float[]? _numbers;

    private FeatureRows(string name, float[]?[]? vectors, float[]? numbers)
        => (_name, _vectors, _numbers) = (name, vectors, numbers);

    public string ColumnName => _name;
    public int Count => _vectors?.Length ?? _numbers!.Length;

    /// <summary>How many values the first row has. The others are not checked before they are read.</summary>
    public int Length => _numbers is not null || Count == 0 ? 1 : _vectors![0]?.Length ?? 0;

    public ReadOnlySpan<float> this[int row] => _vectors is not null ? _vectors[row] : _numbers.AsSpan(row, 1);

    public static FeatureRows Read(IDataHandle data, string name, CancellationToken ct)
    {
        var rows = Materializer.Read(data, [name], ct.ThrowIfCancellationRequested);
        var column = rows.Column(name);
        if (column.GetType() == typeof(float[][]))
            return new(name, (float[][])column, null);
        if (column.GetType() == typeof(float[]))
            return new(name, null, (float[])column);

        int count = checked((int)rows.RowCount!.Value);
        if (count > 0 && rows.Row(0).TryGetValue<float[]>(name, out _))
        {
            var vectors = new float[count][];
            for (int i = 0; i < count; i++)
                vectors[i] = rows.Row(i).GetValue<float[]>(name);
            return new(name, vectors, null);
        }

        var numbers = new float[count];
        for (int i = 0; i < count; i++)
            numbers[i] = rows.Row(i).GetValue<float>(name);
        return new(name, null, numbers);
    }

    /// <summary>What is wrong with the first row that cannot be used. The fast loops only see that there is one.</summary>
    public InvalidOperationException FindProblem()
    {
        for (int row = 0; row < Count; row++)
        {
            var values = this[row];
            if (values.Length != Length)
                return new($"Column '{_name}' has {values.Length} values in row {row + 1} and {Length} in the first, so PCA " +
                    "cannot use it. Give every row the same number of values.");
            for (int i = 0; i < values.Length; i++)
                if (float.IsNaN(values[i]))
                    return new($"Column '{_name}' has a missing number (NaN) in row {row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace missing numbers first, as with ILearner.ReplaceMissing on the column that the value comes from.");
                else if (float.IsInfinity(values[i]))
                    return new($"Column '{_name}' has an infinite number in row {row + 1}, value {i + 1}, and PCA cannot " +
                        "work with it. Replace such numbers or leave out these rows before this step.");
        }
        return new($"Column '{_name}' changed while PCA was reading it.");
    }
}
