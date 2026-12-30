namespace HPD.ML.Core;

/// <summary>
/// How rows are split, other than at random. Pass it to <c>Split</c>, <c>Folds</c>, cross-validation or tuning.
/// </summary>
/// <remarks>
/// A random split puts rows of one customer, patient or search on both sides, and the test score is then too good.
/// </remarks>
public sealed class SplitBy
{
    private SplitBy(SplitKind kind, string column)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        (Kind, Column) = (kind, column);
    }

    /// <summary>
    /// All rows with the same value in the column are on the same side. <c>Split</c> comes as close to the test
    /// fraction as whole groups allow, so a group that is much larger than the test data is always trained on.
    /// Folds are as equal in rows as whole groups allow.
    /// </summary>
    public static SplitBy Group(string column) => new(SplitKind.Group, column);

    /// <summary>
    /// Both sides get the same share of each value of the column, within one row. A value with a single row is
    /// trained on by <c>Split</c>.
    /// </summary>
    public static SplitBy Label(string column) => new(SplitKind.Label, column);

    /// <summary>
    /// The latest rows are the test data, so that no test row is earlier than a training row. The column holds a
    /// DateTime, DateTimeOffset, DateOnly or a number. Rows of the same time stay on the same side, and the seed
    /// has no effect.
    /// </summary>
    /// <remarks>
    /// <c>Folds</c> cuts the rows into one more part than there are folds, in the order of time. Fold 1 trains on
    /// the first part and tests on the second, fold 2 trains on the first two and tests on the third, and so on.
    /// So the first part is never tested, and no fold learns from the future.
    /// </remarks>
    public static SplitBy Time(string column) => new(SplitKind.Time, column);

    /// <summary>The column that decides.</summary>
    public string Column { get; }

    internal SplitKind Kind { get; }

    public override string ToString() => $"SplitBy.{Kind}(\"{Column}\")";
}

internal enum SplitKind
{
    Group,
    Label,
    Time
}
