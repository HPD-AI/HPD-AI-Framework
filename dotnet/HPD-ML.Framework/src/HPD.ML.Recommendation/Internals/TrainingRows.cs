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
    /// The columns in memory, to be disposed. An error tells if one is missing or of a wrong type, or if there are no rows.
    /// </summary>
    public static Table Read(
        IDataHandle data, IEnumerable<ColumnRequirement> columns, string kind, CancellationToken ct)
    {
        foreach (var column in columns)
            if (column.FindProblem(data.Schema) is { } problem)
                throw new InvalidOperationException($"The {kind} data cannot be used: {problem}");
        var rows = data.ToTable(new() { Columns = [.. columns.Select(c => c.Name)] }, ct);
        if (rows.RowCount > 0)
            return rows;
        rows.Dispose();
        throw new InvalidOperationException($"The {kind} data has no rows.");
    }

    /// <summary>A column of finite numbers.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="column">The column.</param>
    /// <param name="advice">What to do if a number is missing.</param>
    public static double[] Numbers(Table rows, string column, string advice)
    {
        // A missing number is NaN here, and NaN itself is missing too: neither says anything.
        var numbers = rows.ReadDoubles(column, MissingNumbers.NaN);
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
