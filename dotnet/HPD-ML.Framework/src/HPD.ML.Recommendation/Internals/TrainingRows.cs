namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Reads and checks the columns of a table for training or validation.</summary>
internal static class TrainingRows
{
    /// <summary>Checks the names that a learner is given.</summary>
    public static void CheckNames(string user, string item, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(user);
        ArgumentException.ThrowIfNullOrEmpty(item);
        if (user == item || user == value || item == value)
            throw new ArgumentException($"The user, the item and the number must be different columns, but '{(item == value ? item : user)}' is named twice.");
        foreach (var added in RecommendationScoringTransform.Added)
            if (user == added.Name || item == added.Name)
                throw new ArgumentException(
                    $"The column '{added.Name}' has the name of a column that the model adds, which would hide it. Rename it before this step, as in " +
                    $"new ColumnRenameTransform(\"{added.Name}\", \"My{added.Name}\").");
    }

    /// <summary>
    /// The batches of the columns, in their order. An error tells at once if one is missing or of a wrong type, and at the
    /// end if there are no rows.
    /// </summary>
    /// <remarks>Each comes with the number of rows before it.</remarks>
    public static IEnumerable<(ColumnBatch Batch, long Before)> Read(
        IDataHandle data, IReadOnlyList<ColumnRequirement> columns, string kind, CancellationToken ct)
    {
        foreach (var column in columns)
            if (column.FindProblem(data.Schema) is { } problem)
                throw new InvalidOperationException($"The {kind} data cannot be used: {problem}");
        return Batches(data, columns, kind, ct);
    }

    private static IEnumerable<(ColumnBatch Batch, long Before)> Batches(
        IDataHandle data, IReadOnlyList<ColumnRequirement> columns, string kind, CancellationToken ct)
    {
        long before = 0;
        foreach (var batch in data.Batches(new() { Columns = [.. columns.Select(c => c.Name)] }, ct))
            using (batch)
            {
                yield return (batch, before);
                before += batch.Rows;
            }
        if (before == 0)
            throw new InvalidOperationException($"The {kind} data has no rows.");
    }

    /// <summary>A column of finite numbers.</summary>
    /// <param name="batch">The rows.</param>
    /// <param name="before">The number of rows before these.</param>
    /// <param name="column">The column.</param>
    /// <param name="advice">What to do if a number is missing.</param>
    public static double[] Numbers(ColumnBatch batch, long before, string column, string advice)
    {
        // A missing number is NaN here, and NaN itself is missing too: neither says anything.
        var numbers = batch.ReadDoubles(column, MissingNumbers.NaN);
        for (int i = 0; i < numbers.Length; i++)
        {
            if (double.IsNaN(numbers[i]))
                throw new InvalidOperationException($"Row {before + i} of '{column}' is missing. {advice}");
            if (!double.IsFinite(numbers[i]))
                throw new InvalidOperationException($"Row {before + i} of '{column}' is infinite. Drop such rows first.");
            if (Math.Abs(numbers[i]) > float.MaxValue)
                throw new InvalidOperationException($"Row {before + i} of '{column}' is {numbers[i]:G3}, which is too large for a score, which is a float. Divide the column first.");
        }
        return numbers;
    }
}
