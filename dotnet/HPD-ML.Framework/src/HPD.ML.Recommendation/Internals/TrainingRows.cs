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
        foreach (var added in RecommendationScoringTransform.Added.Columns)
            if (user == added.Name || item == added.Name)
                throw new ArgumentException(
                    $"The column '{added.Name}' has the name of a column that the model adds, which would hide it. Rename it before this step, as in " +
                    $"new ColumnRenameTransform(\"{added.Name}\", \"My{added.Name}\").");
    }

    /// <summary>The columns in memory. An error tells if one is missing or of a wrong type, or if there are no rows.</summary>
    public static InMemoryDataHandle Read(
        IDataHandle data, IEnumerable<ColumnRequirement> columns, string kind, CancellationToken ct)
    {
        foreach (var column in columns)
            if (column.FindProblem(data.Schema) is { } problem)
                throw new InvalidOperationException($"The {kind} data cannot be used: {problem}");
        var rows = Materializer.Read(data, [.. columns.Select(c => c.Name)], ct.ThrowIfCancellationRequested);
        return rows.RowCount > 0 ? rows : throw new InvalidOperationException($"The {kind} data has no rows.");
    }

    /// <summary>A column of finite numbers.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="column">The column.</param>
    /// <param name="advice">What to do if a number is missing.</param>
    public static double[] Numbers(InMemoryDataHandle rows, string column, string advice)
    {
        var numbers = new double[checked((int)rows.RowCount!.Value)];
        switch (rows.Column(column))
        {
            case float[] floats:
                for (int i = 0; i < numbers.Length; i++)
                    numbers[i] = floats[i];
                break;
            case double[] doubles:
                doubles.CopyTo(numbers, 0);
                break;
            default:
                var row = rows.Row(0);
                for (int i = 0; i < numbers.Length; i++)
                {
                    row.MoveTo(i);
                    numbers[i] = row.TryGetValue<double>(column, out double number) ? number
                        : row.GetValue<object?>(column) is null ? double.NaN
                        : row.GetValue<double>(column); // which says what is wrong
                }
                break;
        }

        for (int i = 0; i < numbers.Length; i++)
        {
            if (double.IsNaN(numbers[i]))
                throw new InvalidOperationException($"Row {i} of '{column}' is missing. {advice}");
            if (!double.IsFinite(numbers[i]))
                throw new InvalidOperationException($"Row {i} of '{column}' is infinite. Drop such rows first.");
            if (Math.Abs(numbers[i]) > float.MaxValue)
                throw new InvalidOperationException($"Row {i} of '{column}' is {numbers[i]:G3}, which is too large for a score, which is a float. Divide the column first.");
        }
        return numbers;
    }
}
